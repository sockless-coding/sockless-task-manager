using System.Runtime.InteropServices;

namespace Sockless.TaskManager.Features.Performance.Gpu;

/// <summary>
/// A GPU's power draw, read through its vendor's library. Windows itself only reports power as
/// a share of the maximum, so watts need NVML (NVIDIA), the Intel Graphics Control Library or
/// AMD's ADLX, all installed with the driver. Integrated graphics get no meter: their power is
/// part of the CPU package's (AMD's reading is the whole processor's), so counting it would
/// count it twice.
/// </summary>
internal abstract class GpuPowerMeter
{
    private const uint NvidiaVendorId = 0x10DE;
    private const uint AmdVendorId = 0x1002;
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
                AmdVendorId => AmdPowerMeter.Find(adapter),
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
    private const int PropertiesAdapterFlags = 188; // graphics_adapter_properties
    private const uint AdapterIntegrated = 1;     // CTL_ADAPTER_PROPERTIES_FLAG_INTEGRATED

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
            if (Properties(devices[i]) is not { } properties || properties.Luid != adapter.Luid)
                continue;

            if (properties.IsIntegrated)
                return null;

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

    /// <summary>The adapter's LUID and whether it's integrated graphics.</summary>
    private static (long Luid, bool IsIntegrated)? Properties(nint device)
    {
        var properties = stackalloc byte[PropertiesSize];
        new Span<byte>(properties, PropertiesSize).Clear();
        long luid = 0;
        *(uint*)properties = PropertiesSize;
        properties[4] = 2;
        *(long**)(properties + PropertiesDeviceId) = &luid;
        *(uint*)(properties + PropertiesDeviceIdSize) = sizeof(long);

        if (CtlGetDeviceProperties(device, properties) != 0)
            return null;

        var flags = *(uint*)(properties + PropertiesAdapterFlags);
        return (luid, (flags & AdapterIntegrated) != 0);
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

/// <summary>
/// AMD's ADLX: total board power where the card reports it, else GPU power. Discrete cards
/// only (see <see cref="GpuPowerMeter"/>), matched by PCI device id, since ADLX doesn't give
/// the LUID; two cards of the same model can't be told apart and get no meter. ADLX is started
/// once and kept (about 6 MB; terminating it doesn't hand that back). Its interfaces are called
/// by vtable slot, from the C declarations in the SDK's ISystem.h and IPerformanceMonitoring.h.
/// </summary>
internal sealed unsafe partial class AmdPowerMeter : GpuPowerMeter
{
    private const int GpuTypeDiscrete = 2; // GPUTYPE_DISCRETE

    // IADLXSystem (no IADLXInterface base).
    private const int SystemGetGpus = 1;
    private const int SystemGetPerformanceMonitoring = 9;

    // IADLXInterface: Acquire 0, Release 1, QueryInterface 2.
    private const int Release = 1;

    // IADLXGPUList.
    private const int ListSize = 3;
    private const int ListAtGpu = 11; // At_GPUList

    // IADLXGPU.
    private const int GpuType = 5;
    private const int GpuDeviceId = 14;

    // IADLXPerformanceMonitoringServices.
    private const int PerfCurrentGpuMetrics = 18;
    private const int PerfSupportedGpuMetrics = 21;

    // IADLXGPUMetricsSupport and IADLXGPUMetrics.
    private const int SupportsGpuPower = 8;
    private const int SupportsBoardPower = 9;
    private const int MetricsGpuPower = 9;
    private const int MetricsBoardPower = 10;

    private static bool _started;
    private static nint _performance;
    private static readonly List<(nint Gpu, uint DeviceId)> Discrete = [];

    private readonly nint _gpu;
    private readonly bool _boardPower;

    private AmdPowerMeter(nint gpu, bool boardPower)
    {
        _gpu = gpu;
        _boardPower = boardPower;
    }

    public static AmdPowerMeter? Find(GpuAdapter adapter)
    {
        if (!Start())
            return null;

        var matches = Discrete.Where(d => d.DeviceId == adapter.DeviceId).ToList();
        if (matches.Count != 1)
            return null;

        var gpu = matches[0].Gpu;
        nint support;
        if (Call(_performance, PerfSupportedGpuMetrics, gpu, &support) != 0)
            return null;

        try
        {
            byte board = 0, power = 0;
            ((delegate* unmanaged<nint, byte*, int>)Slot(support, SupportsBoardPower))(support, &board);
            ((delegate* unmanaged<nint, byte*, int>)Slot(support, SupportsGpuPower))(support, &power);
            return board != 0 || power != 0 ? new AmdPowerMeter(gpu, board != 0) : null;
        }
        finally
        {
            ((delegate* unmanaged<nint, int>)Slot(support, Release))(support);
        }
    }

    public override double? Read()
    {
        nint metrics;
        if (Call(_performance, PerfCurrentGpuMetrics, _gpu, &metrics) != 0)
            return null;

        try
        {
            double watts;
            var slot = _boardPower ? MetricsBoardPower : MetricsGpuPower;
            return ((delegate* unmanaged<nint, double*, int>)Slot(metrics, slot))(metrics, &watts) == 0 && watts >= 0
                ? watts
                : null;
        }
        finally
        {
            ((delegate* unmanaged<nint, int>)Slot(metrics, Release))(metrics);
        }
    }

    /// <summary>Starts ADLX and lists the discrete GPUs, once.</summary>
    private static bool Start()
    {
        if (_started)
            return _performance != 0;

        _started = true;
        ulong version;
        nint system;
        if (ADLXQueryFullVersion(&version) != 0 || ADLXInitialize(version, &system) != 0)
            return false;

        nint list;
        if (((delegate* unmanaged<nint, nint*, int>)Slot(system, SystemGetGpus))(system, &list) != 0)
            return false;

        try
        {
            var count = ((delegate* unmanaged<nint, uint>)Slot(list, ListSize))(list);
            for (uint i = 0; i < count; i++)
            {
                nint gpu;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Slot(list, ListAtGpu))(list, i, &gpu) != 0)
                    continue;

                int type;
                byte* deviceId;
                if (((delegate* unmanaged<nint, int*, int>)Slot(gpu, GpuType))(gpu, &type) == 0 && type == GpuTypeDiscrete
                    && ((delegate* unmanaged<nint, byte**, int>)Slot(gpu, GpuDeviceId))(gpu, &deviceId) == 0
                    && ParseHex(Marshal.PtrToStringUTF8((nint)deviceId)) is { } id)
                {
                    Discrete.Add((gpu, id)); // Kept, with its reference, for the app's life.
                    continue;
                }

                ((delegate* unmanaged<nint, int>)Slot(gpu, Release))(gpu);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, int>)Slot(list, Release))(list);
        }

        if (Discrete.Count == 0)
            return false;

        nint performance;
        if (((delegate* unmanaged<nint, nint*, int>)Slot(system, SystemGetPerformanceMonitoring))(system, &performance) != 0)
            return false;

        _performance = performance;
        return true;
    }

    /// <summary>"13C0" or "0x13C0".</summary>
    private static uint? ParseHex(string? text)
    {
        if (text is null)
            return null;

        var digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return uint.TryParse(digits, System.Globalization.NumberStyles.HexNumber, null, out var value) ? value : null;
    }

    private static nint Slot(nint instance, int slot) => (*(nint**)instance)[slot];

    private static int Call(nint instance, int slot, nint gpu, nint* result) =>
        ((delegate* unmanaged<nint, nint, nint*, int>)Slot(instance, slot))(instance, gpu, result);

    [LibraryImport("amdadlx64.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ADLXQueryFullVersion(ulong* version);

    [LibraryImport("amdadlx64.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ADLXInitialize(ulong version, nint* system);
}
