using System.Runtime.InteropServices;
using Sockless.TaskManager.Core.Interop;

namespace Sockless.TaskManager.Features.Performance.Power;

/// <summary>Charging state of the batteries, all together.</summary>
internal enum BatteryState
{
    None,
    Discharging,
    Charging,
    PluggedIn,
}

/// <param name="BatteryWatts">Charge (positive) or discharge (negative) rate, when the battery says.</param>
/// <param name="MeterWatts">An ACPI power meter's reading (some servers and power supplies).</param>
internal sealed record PowerReading(BatteryState Battery, double? BatteryWatts, double? MeterWatts)
{
    /// <summary>
    /// What the whole computer draws, where something measures it: a power meter, or the battery
    /// while it alone powers the computer. Plugged in, the battery's rate is only its charging.
    /// </summary>
    public double? WholeWatts =>
        MeterWatts ?? (Battery == BatteryState.Discharging && BatteryWatts is < 0 and var rate ? -rate : null);
}

/// <summary>
/// Power the parts don't report themselves: the batteries' rate (CallNtPowerInformation, one
/// call for all of them) and ACPI power meters through PDH. Both are absent on most desktops.
/// </summary>
internal sealed partial class PowerSensor : IDisposable
{
    private const int SystemBatteryState = 5;
    private const int UnknownRate = unchecked((int)0x80000000); // BATTERY_UNKNOWN_RATE

    private readonly PdhQuery _query = new();
    private readonly PdhCounter? _meter;
    private readonly Dictionary<string, double> _instances = [];

    public PowerSensor()
    {
        _meter = _query.TryAdd(@"\Power Meter(*)\Power");
        _query.Collect();

        var raw = new Dictionary<string, long>();
        _meter?.ReadRawInstances(raw);
        if (raw.Count == 0)
            _meter = null;
    }

    public bool HasMeter => _meter is not null;

    /// <summary>A battery or a power meter is there, so the Power device has something of its own.</summary>
    public static bool HasSystemSource()
    {
        if (ReadBattery().Battery != BatteryState.None)
            return true;

        using var sensor = new PowerSensor();
        return sensor.HasMeter;
    }

    public PowerReading Read()
    {
        double? meterWatts = null;
        if (_meter is not null && _query.Collect())
        {
            _meter.ReadInstances(_instances);
            if (_instances.Count > 0)
                meterWatts = _instances.Values.Sum() / 1000; // milliwatts
        }

        var (battery, batteryWatts) = ReadBattery();
        return new PowerReading(battery, batteryWatts, meterWatts);
    }

    private static unsafe (BatteryState Battery, double? Watts) ReadBattery()
    {
        SystemBatteryStateInfo state;
        if (CallNtPowerInformation(SystemBatteryState, null, 0, &state, (uint)sizeof(SystemBatteryStateInfo)) != 0
            || state.BatteryPresent == 0)
        {
            return (BatteryState.None, null);
        }

        var battery = state.Discharging != 0 ? BatteryState.Discharging
            : state.Charging != 0 ? BatteryState.Charging
            : BatteryState.PluggedIn;
        double? watts = state.Rate is UnknownRate or 0 ? null : state.Rate / 1000.0; // milliwatts
        return (battery, watts);
    }

    public void Dispose() => _query.Dispose();

    // SYSTEM_BATTERY_STATE.
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBatteryStateInfo
    {
        public byte AcOnLine;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [LibraryImport("powrprof.dll")]
    private static unsafe partial int CallNtPowerInformation(int level, void* input, uint inputLength, void* output, uint outputLength);
}
