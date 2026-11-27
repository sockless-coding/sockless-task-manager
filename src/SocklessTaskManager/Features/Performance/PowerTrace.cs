using Sockless.TaskManager.Core;

namespace Sockless.TaskManager.Features.Performance;

/// <summary>
/// A device's power draw over time, for a graph of its own: the history in watts and a scale
/// that is the device's power limit when it has one, else a clean step above the recent peak.
/// </summary>
public sealed class PowerTrace : ObservableObject
{
    private const double MinimumScaleWatts = 10;

    private readonly double? _limitWatts;
    private double _maximum;
    private string _scale;

    public PowerTrace(double? limitWatts)
    {
        _limitWatts = limitWatts is > 0 ? limitWatts : null;
        _maximum = _limitWatts ?? MinimumScaleWatts;
        _scale = Format.Watts(_maximum);
    }

    public History History { get; } = new();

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

    /// <summary>"35 W", or "35 W / 250 W" when the limit is known.</summary>
    public string Describe(double watts) =>
        _limitWatts is { } limit ? $"{Format.Watts(watts)} / {Format.Watts(limit)}" : Format.Watts(watts);

    public void Push(double watts)
    {
        History.Push(watts);

        // A limit can be exceeded briefly; the scale grows rather than clipping the line.
        var peak = History.Max();
        Maximum = _limitWatts is { } limit && peak <= limit ? limit : Format.NiceCeiling(peak, MinimumScaleWatts);
        Scale = Format.Watts(Maximum);
    }
}
