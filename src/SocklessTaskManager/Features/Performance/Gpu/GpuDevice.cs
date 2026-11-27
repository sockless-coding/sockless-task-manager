using System.Text;
using Avalonia.Controls;
using Sockless.TaskManager.Core;

namespace Sockless.TaskManager.Features.Performance.Gpu;

public sealed class GpuDevice : PerformanceDevice
{
    private const int EngineGraphs = 4;

    // Task Manager's default engine picks, in its order. Other types fill any remaining slots.
    private static readonly string[] PreferredEngines = ["3D", "Copy", "VideoEncode", "VideoDecode"];

    private readonly GpuAdapter _adapter;
    private readonly GpuSensor _sensor;
    private readonly IReadOnlyList<Detail> _adapterDetails;
    private GpuReading? _reading;

    // Sampling thread: the meter is opened, reopened and read there (see GpuPowerMeter.Open).
    private GpuPowerMeter? _meter;
    private volatile bool _reopen = true;
    private bool _openedWithOptIn;
    private bool _meterChanged;
    private double? _watts;

    private PowerTrace? _powerTrace;
    private IReadOnlyList<Readout> _readouts;
    private bool _offersPowerOptIn;
    private string _powerNote = string.Empty;

    private readonly Readout _utilization = new("Utilization", "SlSeries1");
    private readonly Readout _dedicated = new("Dedicated GPU memory", "SlSeries4");
    private readonly Readout _shared = new("Shared GPU memory");
    private readonly Readout _power = new("Power", "SlSeries3");

    public static IEnumerable<DeviceSlot> Scan() =>
        GpuAdapter.Enumerate().Select(adapter =>
        {
            var id = $"gpu:{adapter.CounterLuid}";
            return new DeviceSlot(id, () => new GpuDevice(adapter) { Id = id });
        });

    private GpuDevice(GpuAdapter adapter)
    {
        _adapter = adapter;
        _sensor = new GpuSensor(adapter.CounterLuid);
        _readouts = [_utilization, _dedicated, _shared];
        if (IsIntel)
            GpuSettings.Changed += OnSettingsChanged;

        Engines =
        [
            .. PreferredEngines.Where(_sensor.EngineTypes.Contains)
                .Concat(_sensor.EngineTypes.Except(PreferredEngines).Order(StringComparer.Ordinal))
                .Take(EngineGraphs)
                .Select(type => new GpuEngine(type, Humanize(type))),
        ];

        Title = $"GPU {adapter.Index}";
        Subtitle = adapter.Name;
        Model = adapter.Name;
        DedicatedScale = Format.Bytes(adapter.DedicatedBytes);

        var details = new List<Detail>
        {
            new("Dedicated memory", Format.Bytes(adapter.DedicatedBytes)),
            new("Shared memory", Format.Bytes(adapter.SharedBytes)),
        };
        if (adapter.DriverVersion.Length > 0)
            details.Add(new("Driver version", adapter.DriverVersion));
        _adapterDetails = details;
        Details = details;
    }

    private bool IsIntel => _adapter.VendorId == GpuPowerMeter.IntelVendorId;

    protected override string AccentKey => "SlSeries1";

    public History Utilization { get; } = new();

    public History DedicatedMemory { get; } = new();

    public double DedicatedMaximum => Math.Max(_adapter.DedicatedBytes, 1);

    public string DedicatedScale { get; }

    public IReadOnlyList<GpuEngine> Engines { get; }

    /// <summary>Board power, or null where the vendor's library doesn't report it.</summary>
    public PowerTrace? Power
    {
        get => _powerTrace;
        private set
        {
            if (Set(ref _powerTrace, value))
                OnPropertyChanged(nameof(HasPower));
        }
    }

    public bool HasPower => Power is not null;

    /// <summary>An Intel GPU whose power needs the Level Zero opt-in.</summary>
    public bool OffersPowerOptIn
    {
        get => _offersPowerOptIn;
        private set => Set(ref _offersPowerOptIn, value);
    }

    /// <summary>The opt-in, shared by every Intel GPU.</summary>
    public bool ReadIntelPower
    {
        get => GpuSettings.IntelPower;
        set => GpuSettings.IntelPower = value;
    }

    /// <summary>Why the opt-in shows nothing, when it's on and still can't read power.</summary>
    public string PowerNote
    {
        get => _powerNote;
        private set
        {
            if (Set(ref _powerNote, value))
                OnPropertyChanged(nameof(HasPowerNote));
        }
    }

    public bool HasPowerNote => PowerNote.Length > 0;

    public override History Sparkline => Utilization;

    public override IReadOnlyList<Readout> Readouts => _readouts;

    public override void Sample()
    {
        _reading = _sensor.Read();

        if (_reopen || _meter?.IsStale == true)
        {
            _reopen = false;
            _openedWithOptIn = GpuSettings.IntelPower;
            _meter = GpuPowerMeter.Open(_adapter, _openedWithOptIn);
            _meterChanged = true;
        }

        _watts = _meter?.Read();
    }

    /// <summary>UI thread: a new meter means a new trace, readouts and details.</summary>
    private void ApplyMeter()
    {
        _meterChanged = false;
        var meter = _meter;

        Power = meter is null ? null : new PowerTrace(meter.LimitWatts);
        _readouts = meter is null ? [_utilization, _dedicated, _shared] : [_utilization, _power, _dedicated, _shared];
        _power.Value = "—";
        OnPropertyChanged(nameof(Readouts));

        Details = meter?.LimitWatts is { } limit
            ? [.. _adapterDetails, new("Power limit", Format.Watts(limit))]
            : _adapterDetails;

        // Offered unless the driver reports power without Level Zero.
        OffersPowerOptIn = IsIntel && (_openedWithOptIn || meter is null);
        PowerNote = IsIntel && _openedWithOptIn && meter is null ? "This GPU's driver doesn't report power" : string.Empty;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        _reopen = true;
        OnPropertyChanged(nameof(ReadIntelPower));
    }

    public override void Apply()
    {
        if (_meterChanged)
            ApplyMeter();

        if (_reading is not { } r)
            return;

        Utilization.Push(r.Utilization);
        DedicatedMemory.Push(r.DedicatedUsedBytes);
        foreach (var engine in Engines)
            engine.Push(r.EngineTypes.GetValueOrDefault(engine.Type));

        _utilization.Value = Format.Percent(r.Utilization);
        _dedicated.Value = $"{Format.Bytes(r.DedicatedUsedBytes)} / {Format.Bytes(_adapter.DedicatedBytes)}";
        _shared.Value = $"{Format.Bytes(r.SharedUsedBytes)} / {Format.Bytes(_adapter.SharedBytes)}";
        Watts = Power is null ? null : _watts;
        if (Power is not null && _watts is { } watts)
        {
            Power.Push(watts);
            _power.Value = Power.Describe(watts);
        }

        Summary = Format.Percent(r.Utilization);
    }

    /// <summary>"VideoDecode" → "Video Decode", "Compute_0" → "Compute 0".</summary>
    private static string Humanize(string type)
    {
        var text = new StringBuilder(type.Length + 4);
        for (var i = 0; i < type.Length; i++)
        {
            var c = type[i];
            if (c == '_')
            {
                text.Append(' ');
                continue;
            }

            if (i > 0 && char.IsUpper(c) && char.IsLower(type[i - 1]))
                text.Append(' ');
            text.Append(c);
        }

        return text.ToString();
    }

    protected override Control CreateView() => new GpuView { DataContext = this };

    public override void Dispose()
    {
        GpuSettings.Changed -= OnSettingsChanged;
        _sensor.Dispose();
    }
}

/// <summary>One engine-type graph ("3D", "Copy"…) on the GPU page.</summary>
public sealed class GpuEngine(string type, string name) : ObservableObject
{
    private string _percent = "0%";

    public string Type { get; } = type;

    public string Name { get; } = name;

    public History History { get; } = new();

    public string Percent
    {
        get => _percent;
        private set => Set(ref _percent, value);
    }

    public void Push(double value)
    {
        History.Push(value);
        Percent = Format.Percent(value);
    }
}
