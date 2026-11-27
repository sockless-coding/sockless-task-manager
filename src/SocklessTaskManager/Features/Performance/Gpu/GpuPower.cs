using System.Runtime.InteropServices;

namespace Sockless.TaskManager.Features.Performance.Gpu;

/// <summary>
/// A GPU's power draw, read through its vendor's library. Windows itself only reports power as
/// a share of the maximum, so watts need NVML (NVIDIA) or the Intel Graphics Control Library,
/// both installed with the driver. AMD's ADLX isn't wired up yet.
/// </summary>
internal abstract class GpuPowerMeter
{
    private const uint NvidiaVendorId = 0x10DE;
    public const uint IntelVendorId = 0x8086;

    /// <summary>Board power limit, when the driver says.</summary>
    public double? LimitWatts { get; protected init; }

    /// <summary>Watts now, or null when there's no reading yet. Sampling thread.</summary>
    public abstract double? Read();

    /// <summary>The library was reopened since this meter was found: open a new one.</summary>
    public virtual bool IsStale => false;

    /// <summary>
    /// The adapter's meter, or null. Sampling thread: libraries are only ever called from there,
    /// one device after another. <paramref name="intelLevelZero"/> is the user's opt-in
    /// (<see cref="GpuSettings.IntelPower"/>).
    /// </summary>
    public static GpuPowerMeter? Open(GpuAdapter adapter, bool intelLevelZero)
    {
        try
        {
            return adapter.VendorId switch
            {
                NvidiaVendorId => NvidiaPowerMeter.Find(adapter),
                IntelVendorId => IntelPowerMeter.Find(adapter, intelLevelZero),
                _ => null,
            };
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}

/// <summary>NVML's board power (a one-second average on recent GPUs), matched by PCI bus.</summary>
internal sealed unsafe partial class NvidiaPowerMeter : GpuPowerMeter
{
    private static readonly Lazy<bool> Initialized = new(() => NvmlInit() == 0);

    private readonly nint _device;

    private NvidiaPowerMeter(nint device, double? limitWatts)
    {
        _device = device;
        LimitWatts = limitWatts;
    }

    public static NvidiaPowerMeter? Find(GpuAdapter adapter)
    {
        if (!Initialized.Value)
            return null;

        uint count;
        if (NvmlDeviceGetCount(&count) != 0)
            return null;

        var address = adapter.PciAddress();
        for (uint i = 0; i < count; i++)
        {
            nint device;
            if (NvmlDeviceGetHandleByIndex(i, &device) != 0)
                continue;

            PciInfo pci;
            if (NvmlDeviceGetPciInfo(device, &pci) != 0)
                continue;

            // Without the kernel's address, a single NVIDIA GPU is still unambiguous.
            var matches = address is { } a ? pci.Bus == a.Bus && pci.Device == a.Device : count == 1;
            if (!matches)
                continue;

            uint milliwatts;
            if (NvmlDeviceGetPowerUsage(device, &milliwatts) != 0)
                return null;

            uint limit;
            return new NvidiaPowerMeter(device, NvmlDeviceGetEnforcedPowerLimit(device, &limit) == 0 ? limit / 1000.0 : null);
        }

        return null;
    }

    public override double? Read()
    {
        uint milliwatts;
        return NvmlDeviceGetPowerUsage(_device, &milliwatts) == 0 ? milliwatts / 1000.0 : null;
    }

    // nvmlPciInfo_t (v3).
    [StructLayout(LayoutKind.Sequential)]
    private struct PciInfo
    {
        public fixed byte BusIdLegacy[16];
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        public fixed byte BusId[32];
    }

    [LibraryImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlInit();

    [LibraryImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlDeviceGetCount(uint* count);

    [LibraryImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlDeviceGetHandleByIndex(uint index, nint* device);

    [LibraryImport("nvml.dll", EntryPoint = "nvmlDeviceGetPciInfo_v3")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlDeviceGetPciInfo(nint device, PciInfo* pci);

    [LibraryImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlDeviceGetPowerUsage(nint device, uint* milliwatts);

    [LibraryImport("nvml.dll", EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NvmlDeviceGetEnforcedPowerLimit(nint device, uint* milliwatts);
}

/// <summary>
/// The Intel Graphics Control Library's energy counter, matched by LUID. Power is the energy
/// used between two readings over the time between them, so the first reading has none.
/// Structures are laid out by offset from igcl_api.h (x64).
/// Arc (Battlemage) drivers only report power when the library is opened with
/// CTL_INIT_FLAG_USE_LEVEL_ZERO, which loads Level Zero for about 115 MB of private memory, far
/// more than this app uses in total. So it's opt-in, and opened once: closing the library hands
/// back only part of that, and every reopen leaks the rest. Turning the option off stops reading;
/// the memory comes back when the app restarts. Without it, drivers that report power anyway get
/// a meter and the rest get none.
/// </summary>
internal sealed unsafe partial class IntelPowerMeter : GpuPowerMeter
{
    private const uint ApiVersion = (1 << 16) | 1; // CTL_MAKE_VERSION(1, 1)
    private const int InitArgsSize = 36;           // ctl_init_args_t
    private const int PropertiesSize = 320;        // ctl_device_adapter_properties_t, CTL_MAX_RESERVED_SIZE 108
    private const int PropertiesDeviceId = 8;
    private const int PropertiesDeviceIdSize = 16;

    private const uint InitUseLevelZero = 1; // CTL_INIT_FLAG_USE_LEVEL_ZERO

    private static nint _api;
    private static bool _opened;
    private static bool _levelZero;
    private static int _session;

    private readonly nint _domain;
    private readonly int _foundIn;
    private ulong _lastEnergy;
    private ulong _lastTimestamp;

    private IntelPowerMeter(nint domain)
    {
        _domain = domain;
        _foundIn = _session;
    }

    public override bool IsStale => _foundIn != _session;

    public static IntelPowerMeter? Find(GpuAdapter adapter, bool levelZero)
    {
        // Opened with Level Zero once, it stays that way (see above); without the opt-in, its
        // meters aren't handed out.
        if (_levelZero && !levelZero)
            return null;

        if (!_opened || (levelZero && !_levelZero))
        {
            if (_api != 0)
                CtlClose(_api); // Only ever the plain library, which is cheap to close.

            _api = Initialize(levelZero);
            _opened = true;
            _levelZero = levelZero && _api != 0;
            _session++;
        }

        var api = _api;
        if (api == 0)
            return null;

        uint count = 0;
        if (CtlEnumerateDevices(api, &count, null) != 0 || count == 0)
            return null;

        var devices = stackalloc nint[(int)count];
        if (CtlEnumerateDevices(api, &count, devices) != 0)
            return null;

        for (var i = 0; i < count; i++)
        {
            if (!HasLuid(devices[i], adapter))
                continue;

            uint domains = 0;
            if (CtlEnumPowerDomains(devices[i], &domains, null) != 0 || domains == 0)
                return null;

            var handles = stackalloc nint[(int)domains];
            if (CtlEnumPowerDomains(devices[i], &domains, handles) != 0)
                return null;

            // Discrete cards report one domain, the card; its first reading sets the baseline.
            var meter = new IntelPowerMeter(handles[0]);
            meter.Read();
            return meter._lastTimestamp != 0 ? meter : null;
        }

        return null;
    }

    public override double? Read()
    {
        if (IsStale)
            return null;

        EnergyCounter counter = default;
        counter.Size = (uint)sizeof(EnergyCounter);
        if (CtlPowerGetEnergyCounter(_domain, &counter) != 0)
            return null;

        double? watts = null;
        if (_lastTimestamp != 0 && counter.Timestamp > _lastTimestamp && counter.Energy >= _lastEnergy)
            watts = (double)(counter.Energy - _lastEnergy) / (counter.Timestamp - _lastTimestamp);

        _lastEnergy = counter.Energy;
        _lastTimestamp = counter.Timestamp;
        return watts;
    }

    private static nint Initialize(bool levelZero)
    {
        var args = stackalloc byte[InitArgsSize];
        new Span<byte>(args, InitArgsSize).Clear();
        *(uint*)args = InitArgsSize;
        *(uint*)(args + 8) = ApiVersion;
        *(uint*)(args + 12) = levelZero ? InitUseLevelZero : 0;

        nint api;
        return CtlInit(args, &api) == 0 ? api : 0;
    }

    private static bool HasLuid(nint device, GpuAdapter adapter)
    {
        var properties = stackalloc byte[PropertiesSize];
        new Span<byte>(properties, PropertiesSize).Clear();
        long luid = 0;
        *(uint*)properties = PropertiesSize;
        properties[4] = 2;
        *(long**)(properties + PropertiesDeviceId) = &luid;
        *(uint*)(properties + PropertiesDeviceIdSize) = sizeof(long);

        return CtlGetDeviceProperties(device, properties) == 0
               && luid == (((long)adapter.LuidHigh << 32) | adapter.LuidLow);
    }

    // ctl_power_energy_counter_t: energy in microjoules, timestamp in microseconds.
    [StructLayout(LayoutKind.Sequential)]
    private struct EnergyCounter
    {
        public uint Size;
        public byte Version;
        public ulong Energy;
        public ulong Timestamp;
    }

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlInit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlInit(byte* args, nint* api);

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlClose")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlClose(nint api);

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlEnumerateDevices")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlEnumerateDevices(nint api, uint* count, nint* devices);

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlGetDeviceProperties")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlGetDeviceProperties(nint device, byte* properties);

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlEnumPowerDomains")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlEnumPowerDomains(nint device, uint* count, nint* domains);

    [LibraryImport("ControlLib.dll", EntryPoint = "ctlPowerGetEnergyCounter")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CtlPowerGetEnergyCounter(nint domain, EnergyCounter* counter);
}
