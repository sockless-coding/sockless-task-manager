using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Media;
using Sockless.TaskManager.Controls;
using Sockless.TaskManager.Core;

namespace Sockless.TaskManager.Features.Performance.Power;

/// <summary>
/// What the computer draws: the parts that report their own power (<see cref="PerformanceDevice.Watts"/>:
/// CPU package, GPUs) added up, and the whole computer where something measures it (a power
/// meter, or the battery while it alone powers the computer). Windows measures nothing else, so
/// without one of those the total is labelled as measured parts, never as the computer's.
/// </summary>
public sealed class PowerDevice : PerformanceDevice, ICombinedDevice
{
    private const double MinimumScaleWatts = 10;

    // A battery or meter doesn't come and go; look once, not on every rescan.
    private static readonly Lazy<bool> HasSystemSource = new(PowerSensor.HasSystemSource);

    private static readonly string[] PartSeries = ["SlSeries1", "SlSeries4", "SlSeries2", "SlSeries3"];

    private readonly PowerSensor _sensor = new();
    private readonly Dictionary<string, PowerPart> _parts = [];
    private PowerPart? _unmeasured; // Brushes resolve on the UI thread; devices are created off it.
    private PowerReading? _reading;
    private History? _whole;
    private double _maximum = MinimumScaleWatts;
    private string _scale = Format.Watts(MinimumScaleWatts);
    private string _note = string.Empty;
    private IReadOnlyList<CompositionSegment> _composition = [];

    private readonly Readout _measuredReadout = new("Measured parts", "SlSeries3");
    private readonly Readout _wholeReadout = new("Whole computer", "SlSeries2", dashed: true);
    private readonly Readout _unmeasuredReadout = new("Not measured");
    private readonly Readout _batteryReadout = new("Battery");

    public static IEnumerable<DeviceSlot> Scan()
    {
        if (PowerReported || HasSystemSource.Value)
            yield return new DeviceSlot("power", () => new PowerDevice { Id = "power" });
    }

    private PowerDevice()
    {
        var first = _sensor.Read();
        var hasBattery = first.Battery != BatteryState.None;
        CanMeasureWhole = hasBattery || _sensor.HasMeter;

        Readouts = (CanMeasureWhole, hasBattery) switch
        {
            (false, _) => [_measuredReadout],
            (true, false) => [_measuredReadout, _wholeReadout, _unmeasuredReadout],
            (true, true) => [_measuredReadout, _wholeReadout, _unmeasuredReadout, _batteryReadout],
        };

        Title = "Power";
        Model = "Power draw";
        Details =
        [
            new("Whole computer from", _sensor.HasMeter ? "Power meter" : hasBattery ? "Battery, while unplugged" : "Nothing on this computer"),
            new("Parts from", "CPU energy meter, GPU drivers"),
        ];
    }

    protected override string AccentKey => "SlSeries3";

    /// <summary>The parts that report their power, added up.</summary>
    public History Measured { get; } = new();

    /// <summary>The whole computer, while something measures it; null otherwise (no line drawn).</summary>
    public History? WholeSeries
    {
        get => _whole;
        private set => Set(ref _whole, value);
    }

    /// <summary>A battery or power meter is there.</summary>
    public bool CanMeasureWhole { get; }

    public ObservableCollection<PowerPart> Parts { get; } = [];

    public IReadOnlyList<CompositionSegment> Composition
    {
        get => _composition;
        private set => Set(ref _composition, value);
    }

    public double Maximum
    {
        get => _maximum;
        private set => Set(ref _maximum, value);
    }

    public string Scale
    {
        get => _scale;
        private set => Set(ref _scale, value);
    }

    /// <summary>What the numbers leave out, in words.</summary>
    public string Note
    {
        get => _note;
        private set => Set(ref _note, value);
    }

    public override History Sparkline => Measured;

    public override IReadOnlyList<Readout> Readouts { get; }

    public override void Sample() => _reading = _sensor.Read();

    // Everything happens in Combine, once the other devices have applied this tick's watts.
    public override void Apply()
    {
    }

    public void Combine(IReadOnlyList<PerformanceDevice> devices)
    {
        var reading = _reading;
        var reporting = devices.Where(d => d != this && d.Watts is not null).ToList();
        var measured = reporting.Sum(d => d.Watts!.Value);
        var whole = reading?.WholeWatts;
        var unmeasured = whole is { } w ? Math.Max(w - measured, 0) : (double?)null;

        Measured.Push(measured);
        if (whole is { } wholeWatts)
        {
            WholeSeries ??= new History();
            WholeSeries.Push(wholeWatts);
        }
        else
        {
            WholeSeries = null;
        }

        UpdateParts(reporting, unmeasured, whole ?? measured);

        Maximum = Format.NiceCeiling(Math.Max(Measured.Max(), WholeSeries?.Max() ?? 0), MinimumScaleWatts);
        Scale = Format.Watts(Maximum);
        SparklineMaximum = Maximum;

        _measuredReadout.Value = Format.Watts(measured);
        _wholeReadout.Value = whole is { } shownWhole ? Format.Watts(shownWhole) : "—";
        _unmeasuredReadout.Value = unmeasured is { } shownUnmeasured ? Format.Watts(shownUnmeasured) : "—";
        _batteryReadout.Value = DescribeBattery(reading);

        Subtitle = whole is null ? "Measured parts" : "Whole computer";
        Summary = Format.Watts(whole ?? measured);
        Note = whole is not null
            ? string.Empty
            : CanMeasureWhole
                ? "The whole computer is measured only while it runs on battery. Until then, only the parts that report their own power are counted."
                : "Only the parts that report their own power are counted. Memory, drives, the motherboard, fans and the power supply's losses aren't measured on this computer.";
    }

    private void UpdateParts(List<PerformanceDevice> reporting, double? unmeasured, double total)
    {
        var shown = new List<PowerPart>(reporting.Count + 1);
        foreach (var device in reporting)
        {
            if (!_parts.TryGetValue(device.Id, out var part))
            {
                var series = PartSeries[_parts.Count % PartSeries.Length];
                part = new PowerPart(device.Title, device.Model, ThemeResource.Brush(series));
                _parts[device.Id] = part;
            }

            part.Update(device.Watts!.Value, total);
            shown.Add(part);
        }

        if (unmeasured is { } rest)
        {
            _unmeasured ??= new PowerPart("Not measured", "Memory, drives, motherboard, fans, power supply", ThemeResource.Brush("SlSeriesIdle"));
            _unmeasured.Update(rest, total);
            shown.Add(_unmeasured);
        }

        if (!shown.SequenceEqual(Parts))
        {
            Parts.Clear();
            foreach (var part in shown)
                Parts.Add(part);
        }

        Composition = [.. shown.Select(p => new CompositionSegment(p.Share, p.Series))];
    }

    private static string DescribeBattery(PowerReading? reading) => reading?.Battery switch
    {
        BatteryState.Discharging => "Discharging",
        BatteryState.Charging when reading.BatteryWatts is > 0 and var rate => $"Charging at {Format.Watts(rate)}",
        BatteryState.Charging => "Charging",
        BatteryState.PluggedIn => "Plugged in",
        _ => "—",
    };

    protected override Control CreateView() => new PowerView { DataContext = this };

    public override void Dispose() => _sensor.Dispose();
}

/// <summary>One row of the breakdown: a device and its share of the total.</summary>
public sealed class PowerPart(string name, string note, IBrush series) : ObservableObject
{
    private double _share;
    private string _shareText = "0%";
    private string _wattsText = "—";

    public string Name { get; } = name;

    public string Note { get; } = note;

    public bool HasNote => Note.Length > 0;

    public IBrush Series { get; } = series;

    /// <summary>0–1 of the total.</summary>
    public double Share
    {
        get => _share;
        private set => Set(ref _share, value);
    }

    public string ShareText
    {
        get => _shareText;
        private set => Set(ref _shareText, value);
    }

    public string WattsText
    {
        get => _wattsText;
        private set => Set(ref _wattsText, value);
    }

    public void Update(double watts, double total)
    {
        Share = total > 0 ? Math.Clamp(watts / total, 0, 1) : 0;
        ShareText = Format.Percent(Share * 100);
        WattsText = Format.Watts(watts);
    }
}
