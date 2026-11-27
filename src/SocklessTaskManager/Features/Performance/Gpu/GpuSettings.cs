namespace Sockless.TaskManager.Features.Performance.Gpu;

/// <summary>
/// GPU preferences that outlive a session, as <c>key=value</c> lines in
/// %LOCALAPPDATA%\Sockless Task Manager\gpu.ini. A missing or unreadable file means the defaults.
/// </summary>
internal static class GpuSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sockless Task Manager", "gpu.ini");

    private static bool _intelPower = Load();

    /// <summary>Raised on the UI thread when <see cref="IntelPower"/> changes, so every Intel GPU follows.</summary>
    public static event EventHandler? Changed;

    /// <summary>
    /// Read Intel GPUs' power through Level Zero, which Arc drivers need for it. Off by default:
    /// it costs about 115 MB of memory, kept until the app closes.
    /// </summary>
    public static bool IntelPower
    {
        get => _intelPower;
        set
        {
            if (_intelPower == value)
                return;

            _intelPower = value;
            Save();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static bool Load()
    {
        try
        {
            return File.Exists(FilePath)
                   && File.ReadLines(FilePath).Any(line => line.Replace(" ", "", StringComparison.Ordinal) == "intelpower=on");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, $"intelpower={(_intelPower ? "on" : "off")}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
