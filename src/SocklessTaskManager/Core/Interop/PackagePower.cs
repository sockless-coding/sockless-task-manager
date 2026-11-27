namespace Sockless.TaskManager.Core.Interop;

/// <summary>
/// The CPU package's power draw from PDH's Energy Meter counters, which Windows fills from the
/// CPU's own energy registers (RAPL on Intel and AMD) where the platform exposes them; no driver
/// needed. Only the package meters ("RAPL_Package0_PKG", one per socket) count: the core meters
/// are part of them, and "_Total" isn't filled on every machine. Shared by Performance (the CPU's
/// power) and Processes (each process's estimated share of it).
/// </summary>
public sealed class PackagePower : IDisposable
{
    private readonly PdhQuery _query = new();
    private readonly PdhCounter? _power;
    private readonly Dictionary<string, double> _instances = [];

    public PackagePower()
    {
        _power = _query.TryAdd(@"\Energy Meter(*)\Power");
        _query.Collect();

        // Power is a rate with no formatted value until a second collect; raw values name the
        // instances straight away.
        var raw = new Dictionary<string, long>();
        _power?.ReadRawInstances(raw);
        IsAvailable = raw.Keys.Any(IsPackage);
    }

    /// <summary>This machine reports the CPU package's power.</summary>
    public bool IsAvailable { get; }

    /// <summary>Watts since the last read, or null when unavailable or not ready yet.</summary>
    public double? Read()
    {
        if (!IsAvailable || _power is null || !_query.Collect())
            return null;

        _power.ReadInstances(_instances);
        var milliwatts = 0d;
        var any = false;
        foreach (var (name, value) in _instances)
        {
            if (!IsPackage(name))
                continue;

            milliwatts += value;
            any = true;
        }

        return any ? milliwatts / 1000 : null;
    }

    private static bool IsPackage(string instance) => instance.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => _query.Dispose();
}
