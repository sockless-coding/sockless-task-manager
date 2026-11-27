using System.Collections.ObjectModel;
using Avalonia.Threading;
using Sockless.TaskManager.Core;

namespace Sockless.TaskManager.Features.Processes.Guests;

/// <summary>A container or a Linux process, as the VM section lists it.</summary>
public sealed class GuestRow
{
    internal GuestRow(string name, string detail, string cpuText, string memoryText)
    {
        Name = name;
        Detail = detail;
        CpuText = cpuText;
        MemoryText = memoryText;
    }

    public string Name { get; }

    /// <summary>A container's image, or a process's id.</summary>
    public string Detail { get; }

    public string CpuText { get; }

    public string MemoryText { get; }

    public string AccessibleName => $"{Name}, {Detail}, CPU {CpuText}, memory {MemoryText}";
}

/// <summary>Docker's containers, or one WSL distribution's processes.</summary>
public sealed class GuestGroup
{
    internal GuestGroup(string title, string kind, string summary, IReadOnlyList<GuestRow> rows, int more)
    {
        Title = title;
        Kind = kind;
        Summary = summary;
        Rows = rows;
        MoreText = more > 0 ? $"and {Format.Number(more)} more" : null;
    }

    public string Title { get; }

    /// <summary>"WSL distribution", "Docker Desktop".</summary>
    public string Kind { get; }

    /// <summary>"12 processes · 4.1% · 820 MB".</summary>
    public string Summary { get; }

    /// <summary>The busiest first.</summary>
    public IReadOnlyList<GuestRow> Rows { get; }

    public string? MoreText { get; }

    public bool HasMore => MoreText is not null;
}

/// <summary>
/// What runs inside a Hyper-V VM's vmmem process: Docker Desktop's containers, and for WSL 2's
/// VM (vmmemWSL) each running distribution's processes. Windows sees all of it as the one VM
/// process, so this asks Docker's engine and the distributions themselves, every couple of
/// seconds while the details pane shows the VM, and not at all otherwise. CPU is a share of
/// this computer, as in the process table; memory is what each uses inside the VM.
/// </summary>
public sealed class GuestActivity : ObservableObject
{
    private const int RowsPerGroup = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly bool _isWsl;
    private CancellationTokenSource? _run;
    private string? _status = "Looking inside…";
    private bool _statusIsError;

    private GuestActivity(bool isWsl) => _isWsl = isWsl;

    /// <summary>A section for a VM's process, or null for any other process.</summary>
    internal static GuestActivity? For(string processName) =>
        processName.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase)
            ? new GuestActivity(processName.Equals("vmmemWSL", StringComparison.OrdinalIgnoreCase))
            : null;

    public string Caption => _isWsl
        ? "WSL 2 and Docker Desktop share this virtual machine. Windows sees their work only as this process."
        : "A Hyper-V virtual machine. Windows sees its work only as this process.";

    public ObservableCollection<GuestGroup> Groups { get; } = [];

    /// <summary>Looking, nothing to show, or a source that refused.</summary>
    public string? Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value))
                OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => _status is not null;

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => Set(ref _statusIsError, value);
    }

    /// <summary>UI thread.</summary>
    internal void Start()
    {
        if (_run is not null)
            return;

        _run = new CancellationTokenSource();
        var cancel = _run.Token;
        Task.Run(() => RunAsync(cancel), cancel);
    }

    /// <summary>UI thread.</summary>
    internal void Stop()
    {
        _run?.Cancel();
        _run?.Dispose();
        _run = null;
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        using var docker = new DockerEngine();
        var sampler = new Sampler();
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var reading = await ReadAsync(docker, sampler, cancel);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cancel.IsCancellationRequested)
                        Show(reading);
                });

                await Task.Delay(Interval, cancel);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
    }

    private async Task<Reading> ReadAsync(DockerEngine docker, Sampler sampler, CancellationToken cancel)
    {
        var running = await WslDistributions.RunningAsync(cancel);
        var dockerOnWsl = running.Any(WslDistributions.IsDockerDesktop);

        // Docker Desktop runs its engine in WSL's VM or in a Hyper-V VM of its own: list its
        // containers under whichever VM process holds them.
        var askDocker = _isWsl ? dockerOnWsl : !dockerOnWsl;
        var dockerTask = askDocker ? docker.ReadAsync(cancel) : Task.FromResult(new DockerReading(null, null));
        var distributions = _isWsl
            ? await Task.WhenAll(running.Where(d => !WslDistributions.IsDockerDesktop(d))
                .Select(d => WslDistributions.ReadAsync(d, cancel)))
            : [];
        var dockerReading = await dockerTask;

        var groups = new List<GuestGroup>();
        if (dockerReading.Containers is { } containers)
            groups.Add(sampler.Docker(containers));
        foreach (var distribution in distributions.OfType<DistributionReading>())
            groups.Add(sampler.Distribution(distribution));

        return new Reading(groups, dockerReading.Problem);
    }

    private void Show(Reading reading)
    {
        Groups.Clear();
        foreach (var group in reading.Groups)
            Groups.Add(group);

        StatusIsError = reading.Problem is not null;
        Status = reading.Problem
                 ?? (reading.Groups.Count > 0
                     ? null
                     : _isWsl
                         ? "No WSL distribution is running, and Docker Desktop isn't."
                         : "Only Docker Desktop's containers can be listed from outside a virtual machine, and it isn't running in this one.");
    }

    private sealed record Reading(IReadOnlyList<GuestGroup> Groups, string? Problem);

    /// <summary>Turns successive readings into CPU rates. The run loop's alone.</summary>
    private sealed class Sampler
    {
        private Dictionary<string, (ulong Cpu, ulong System)> _containers = [];
        private readonly Dictionary<string, DistributionState> _distributions = new(StringComparer.OrdinalIgnoreCase);

        public GuestGroup Docker(IReadOnlyList<ContainerReading> containers)
        {
            var current = new Dictionary<string, (ulong, ulong)>(containers.Count);
            var rows = new List<(double? Cpu, ulong Memory, GuestRow Row)>(containers.Count);
            double? totalCpu = null;
            ulong totalMemory = 0;
            foreach (var c in containers)
            {
                current[c.Id] = (c.CpuTime, c.SystemTime);

                // The engine's system time counts every processor of its VM: the ratio is a share
                // of the VM, which may have fewer processors than this computer.
                double? cpu = null;
                if (_containers.TryGetValue(c.Id, out var before) && c.SystemTime > before.System && c.CpuTime >= before.Cpu)
                {
                    var processors = c.Processors > 0 ? c.Processors : Environment.ProcessorCount;
                    cpu = Math.Clamp((double)(c.CpuTime - before.Cpu) / (c.SystemTime - before.System)
                                     * processors / Environment.ProcessorCount * 100, 0, 100);
                    totalCpu = (totalCpu ?? 0) + cpu;
                }

                totalMemory += c.Memory ?? 0;
                rows.Add((cpu, c.Memory ?? 0, new GuestRow(c.Name, c.Image, CpuText(cpu), c.Memory is { } m ? Format.Bytes(m) : "—")));
            }

            _containers = current;
            var count = containers.Count == 1 ? "1 container" : $"{Format.Number(containers.Count)} containers";
            return Group("Docker containers", "Docker Desktop", count, totalCpu, totalMemory, rows);
        }

        public GuestGroup Distribution(DistributionReading reading)
        {
            if (!_distributions.TryGetValue(reading.Name, out var before))
                _distributions[reading.Name] = before = new DistributionState();

            var elapsed = reading.Uptime - before.Uptime;
            var canRate = before.Uptime > 0 && elapsed > 0;
            var current = new Dictionary<(int, long), long>(reading.Processes.Count);
            var rows = new List<(double? Cpu, ulong Memory, GuestRow Row)>(reading.Processes.Count);
            double? totalCpu = canRate ? 0 : null;
            ulong totalMemory = 0;
            foreach (var p in reading.Processes)
            {
                var key = (p.Id, p.StartTime);
                current[key] = p.CpuTime;

                double? cpu = null;
                if (canRate && before.Processes.TryGetValue(key, out var used) && p.CpuTime >= used)
                {
                    cpu = Math.Clamp((p.CpuTime - used) / WslDistributions.ClockTicksPerSecond / elapsed
                                     / Environment.ProcessorCount * 100, 0, 100);
                    totalCpu += cpu;
                }

                totalMemory += p.Memory;
                rows.Add((cpu, p.Memory, new GuestRow(p.Name, $"PID {Format.Number(p.Id)}", CpuText(cpu), Format.Bytes(p.Memory))));
            }

            before.Processes = current;
            before.Uptime = reading.Uptime;
            var count = reading.Processes.Count == 1 ? "1 process" : $"{Format.Number(reading.Processes.Count)} processes";
            return Group(reading.Name, "WSL distribution", count, totalCpu, totalMemory, rows);
        }

        private static GuestGroup Group(
            string title, string kind, string count, double? cpu, ulong memory, List<(double? Cpu, ulong Memory, GuestRow Row)> rows)
        {
            var shown = rows
                .OrderByDescending(r => r.Cpu ?? 0)
                .ThenByDescending(r => r.Memory)
                .Take(RowsPerGroup)
                .Select(r => r.Row)
                .ToList();
            return new GuestGroup(title, kind, $"{count} · {CpuText(cpu)} · {Format.Bytes(memory)}", shown, rows.Count - shown.Count);
        }

        private static string CpuText(double? cpu) => cpu is { } value ? ProcessRow.CpuPercent(value) : "—";

        private sealed class DistributionState
        {
            public double Uptime;
            public Dictionary<(int, long), long> Processes = [];
        }
    }
}
