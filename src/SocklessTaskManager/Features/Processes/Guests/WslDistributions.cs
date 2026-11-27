using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Sockless.TaskManager.Features.Processes.Guests;

/// <param name="StartTime">Clock ticks after the distribution's boot; with the id it names one process.</param>
/// <param name="CpuTime">User plus kernel clock ticks used so far.</param>
/// <param name="Memory">Resident set, in bytes.</param>
internal readonly record struct LinuxProcess(int Id, long StartTime, string Name, long CpuTime, ulong Memory);

/// <param name="Uptime">Seconds since boot, read with the processes, to take CPU rates against.</param>
internal sealed record DistributionReading(string Name, double Uptime, IReadOnlyList<LinuxProcess> Processes);

/// <summary>
/// WSL 2 distributions, through <c>wsl.exe</c>: which are running, and each one's processes from
/// <c>/proc</c>. Only running distributions are read, since running a command in a stopped one
/// would start it. Docker Desktop's own distributions are left to <see cref="DockerEngine"/>.
/// </summary>
internal static class WslDistributions
{
    /// <summary>The kernel's USER_HZ and page size: the same on every WSL 2 kernel.</summary>
    public const double ClockTicksPerSecond = 100;

    private const ulong PageSize = 4096;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>One process for the whole read: cat opens every stat file itself, and skips any that exit meanwhile.</summary>
    private const string ReadProcesses = "cat /proc/uptime /proc/[0-9]*/stat 2>/dev/null";

    /// <summary>The program, or null where WSL isn't installed.</summary>
    private static readonly string? Program = Path.Combine(Environment.SystemDirectory, "wsl.exe") is var path && File.Exists(path)
        ? path
        : null;

    public static bool IsDockerDesktop(string name) => name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase);

    /// <summary>Running distributions by name, Docker Desktop's included. Empty if none, or no WSL.</summary>
    public static async Task<IReadOnlyList<string>> RunningAsync(CancellationToken cancel)
    {
        var output = await RunAsync(["--list", "--running", "--quiet"], cancel);
        if (output is null)
            return [];

        // With nothing running, wsl.exe says so in a sentence rather than an empty list; that
        // comes with a failing exit code, which RunAsync turns into null.
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Trim('\0'))
            .Where(line => line.Length > 0)];
    }

    public static async Task<DistributionReading?> ReadAsync(string name, CancellationToken cancel)
    {
        var output = await RunAsync(["--distribution", name, "--exec", "/bin/sh", "-c", ReadProcesses], cancel, acceptFailure: true);
        if (output is null)
            return null;

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0
            || !double.TryParse(lines[0].Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var uptime))
            return null;

        var processes = new List<LinuxProcess>(lines.Length);
        for (var i = 1; i < lines.Length; i++)
        {
            if (ParseStat(lines[i]) is { } process)
                processes.Add(process);
        }

        return new DistributionReading(name, uptime, processes);
    }

    /// <summary>
    /// <c>pid (comm) state ppid …</c>: the name may hold spaces and brackets, so the fields are
    /// counted from its last closing bracket. Field numbers are proc(5)'s.
    /// </summary>
    private static LinuxProcess? ParseStat(string line)
    {
        var open = line.IndexOf('(');
        var close = line.LastIndexOf(')');
        if (open <= 0 || close < open
            || !int.TryParse(line.AsSpan(0, open).Trim(), CultureInfo.InvariantCulture, out var id))
            return null;

        var fields = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        const int First = 3; // fields[0] is field 3, the state
        if (fields.Length <= 24 - First)
            return null;

        long Field(int number) =>
            long.TryParse(fields[number - First], CultureInfo.InvariantCulture, out var value) ? value : 0;

        var memory = Field(24);
        return new LinuxProcess(
            id,
            Field(22),
            line[(open + 1)..close],
            Field(14) + Field(15),
            memory > 0 ? (ulong)memory * PageSize : 0);
    }

    /// <summary>What wsl.exe printed, or null if it couldn't run, failed or took too long.</summary>
    private static async Task<string?> RunAsync(string[] arguments, CancellationToken cancel, bool acceptFailure = false)
    {
        if (Program is not { } program)
            return null;

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        // Without this, wsl.exe's own output (the list) is UTF-16.
        start.Environment["WSL_UTF8"] = "1";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Timeout);
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null)
                return null;

            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var text = await output;

            // cat exits with 1 when a process ended between the glob and its read; what it read stands.
            return process.ExitCode == 0 || acceptFailure ? text : null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                }
            }

            process?.Dispose();
        }
    }
}
