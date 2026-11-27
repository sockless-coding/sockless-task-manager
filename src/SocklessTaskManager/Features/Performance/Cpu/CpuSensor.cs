using System.Globalization;
using Sockless.TaskManager.Core.Interop;

namespace Sockless.TaskManager.Features.Performance.Cpu;

internal sealed record CpuReading(
    double Utilization,
    double[] PerProcessor,
    double SpeedMhz,
    uint Processes,
    uint Threads,
    uint Handles,
    TimeSpan Uptime,
    double? PackageWatts);

/// <summary>
/// Reads utilisation the way Task Manager does: "% Processor Utility" (frequency-aware,
/// so it matches Task Manager's number) and "% Processor Performance" for the live speed.
/// Falls back to "% Processor Time" on systems without the utility counter.
/// Package power comes from the Energy Meter counters, which Windows fills from the CPU's own
/// energy registers (RAPL on Intel and AMD) where the platform exposes them; no driver needed.
/// </summary>
internal sealed class CpuSensor : IDisposable
{
    private readonly PdhQuery _query = new();
    private readonly PdhCounter? _total;
    private readonly PdhCounter? _perProcessor;
    private readonly PdhCounter? _performance;
    private readonly PdhCounter? _energy;
    private readonly Dictionary<string, double> _instances = [];
    private readonly double _baseMhz;

    public CpuSensor(double baseMhz)
    {
        _baseMhz = baseMhz;
        _total = _query.TryAdd(@"\Processor Information(_Total)\% Processor Utility")
                 ?? _query.TryAdd(@"\Processor Information(_Total)\% Processor Time");
        _perProcessor = _query.TryAdd(@"\Processor Information(*)\% Processor Utility")
                        ?? _query.TryAdd(@"\Processor Information(*)\% Processor Time");
        _performance = _query.TryAdd(@"\Processor Information(_Total)\% Processor Performance");
        _energy = _query.TryAdd(@"\Energy Meter(*)\Power");
        _query.Collect();

        // Only the package meters ("RAPL_Package0_PKG", one per socket) count: the core meters are
        // part of them, and "_Total" isn't filled on every machine.
        // Power is a rate with no formatted value until a second collect; raw values name the
        // instances straight away.
        var raw = new Dictionary<string, long>();
        _energy?.ReadRawInstances(raw);
        HasPackagePower = raw.Keys.Any(IsPackage);
        if (!HasPackagePower)
            _energy = null;
    }

    /// <summary>True when this machine reports the CPU package's power draw.</summary>
    public bool HasPackagePower { get; }

    public CpuReading Read()
    {
        _query.Collect();

        var perProcessor = Array.Empty<double>();
        if (_perProcessor is not null)
        {
            _perProcessor.ReadInstances(_instances);
            // Instances are "group,index" plus "_Total" rows per group; order by group then index.
            perProcessor = _instances
                .Where(i => !i.Key.Contains("_Total", StringComparison.Ordinal))
                .Select(i => (Key: ParseInstance(i.Key), i.Value))
                .OrderBy(i => i.Key)
                .Select(i => Math.Clamp(i.Value, 0, 100))
                .ToArray();
        }

        double? packageWatts = null;
        if (_energy is not null)
        {
            _energy.ReadInstances(_instances);
            var milliwatts = _instances.Where(i => IsPackage(i.Key)).Sum(i => i.Value);
            if (_instances.Keys.Any(IsPackage))
                packageWatts = milliwatts / 1000;
        }

        var performance = _performance?.Value;
        var system = SystemPerformance.Read();

        return new CpuReading(
            Math.Clamp(_total?.Value ?? 0, 0, 100),
            perProcessor,
            performance is { } p ? _baseMhz * p / 100 : _baseMhz,
            system.ProcessCount,
            system.ThreadCount,
            system.HandleCount,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            packageWatts);
    }

    private static bool IsPackage(string instance) => instance.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase);

    private static (int Group, int Index) ParseInstance(string name)
    {
        var comma = name.IndexOf(',');
        return comma > 0
               && int.TryParse(name.AsSpan(0, comma), NumberStyles.Integer, CultureInfo.InvariantCulture, out var group)
               && int.TryParse(name.AsSpan(comma + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
            ? (group, index)
            : (int.MaxValue, int.MaxValue);
    }

    public void Dispose() => _query.Dispose();
}
