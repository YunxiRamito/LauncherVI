using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class WidgetCardPosition
{
    public bool Custom { get; set; }
    public double XRatio { get; set; }
    public double YRatio { get; set; }
}

internal sealed class LauncherWidgetSettings
{
    public bool LockLayout { get; set; } = false;
    public bool EnablePlayability { get; set; } = true;
    public bool EnableFps { get; set; } = true;
    public string GpuOverride { get; set; } = string.Empty;
    public int RefreshMinutes { get; set; } = 10;
    public Dictionary<string, bool> PluginWidgets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, WidgetCardPosition> Positions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPluginWidgetEnabled(string key) =>
        string.IsNullOrWhiteSpace(key) || !PluginWidgets.TryGetValue(key, out bool enabled) || enabled;

    public void SetPluginWidgetEnabled(string key, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        PluginWidgets[key] = enabled;
    }
}

internal static class LauncherWidgetSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "widgets.json");

    private static readonly object WriteGate = new();

    private static LauncherWidgetSettings Read()
    {
        try
        {
            using var stream = File.OpenRead(FilePath);
            return Normalize(JsonSerializer.Deserialize<LauncherWidgetSettings>(stream, Json)
                ?? throw new JsonException());
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
    }

    internal static LauncherWidgetSettings Load()
    {
        try { return Read(); }
        catch (Exception error) when (IsPathError(error) || error is JsonException) { return new(); }
    }

    internal static bool ResetPositions(out LauncherWidgetSettings saved) =>
        Update(settings => settings.Positions.Clear(), out saved);

    internal static bool Update(Action<LauncherWidgetSettings> change, out LauncherWidgetSettings saved)
    {
        saved = null!;
        lock (WriteGate)
        {
            LauncherWidgetSettings current;
            try { current = Read(); }
            catch (Exception error) when (IsPathError(error) || error is JsonException) { return false; }
            change(current);
            var normalized = Normalize(current);
            if (!Save(normalized)) return false;
            saved = normalized;
            return true;
        }
    }

    private static bool Save(LauncherWidgetSettings normalized)
    {
        string? temporaryPath = null;
        try
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, normalized, Json);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    internal static bool IsPluginWidgetEnabled(LauncherWidgetSettings settings, string key) =>
        settings.IsPluginWidgetEnabled(key);

    internal static void SetPluginWidgetEnabled(LauncherWidgetSettings settings, string key, bool enabled) =>
        settings.SetPluginWidgetEnabled(key, enabled);

    private static LauncherWidgetSettings Normalize(LauncherWidgetSettings source)
    {
        var pluginWidgets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (source.PluginWidgets is not null)
        {
            foreach (var (key, value) in source.PluginWidgets)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    pluginWidgets[key.Trim()] = value;
            }
        }

        var positions = new Dictionary<string, WidgetCardPosition>(StringComparer.OrdinalIgnoreCase);
        if (source.Positions is not null)
        {
            foreach (var (key, value) in source.Positions)
            {
                if (string.IsNullOrWhiteSpace(key) || value is null)
                    continue;
                positions[key.Trim()] = new WidgetCardPosition
                {
                    Custom = value.Custom,
                    XRatio = Math.Clamp(value.XRatio, 0, 1),
                    YRatio = Math.Clamp(value.YRatio, 0, 1),
                };
            }
        }

        return new LauncherWidgetSettings
        {
            LockLayout = source.LockLayout,
            EnablePlayability = source.EnablePlayability,
            EnableFps = source.EnableFps,
            GpuOverride = (source.GpuOverride ?? string.Empty).Trim(),
            RefreshMinutes = source.RefreshMinutes <= 0 ? 10 : Math.Clamp(source.RefreshMinutes, 2, 60),
            PluginWidgets = pluginWidgets,
            Positions = positions,
        };
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}

internal sealed class WidgetPreferences(Func<LauncherWidgetSettings> load, Func<bool> reset,
    Action<Exception> report)
{
    internal LauncherWidgetSettings Read()
    {
        try { return load(); }
        catch (Exception error) { report(error); return new(); }
    }

    internal TimeSpan Interval() => TimeSpan.FromMinutes(Math.Clamp(Read().RefreshMinutes, 2, 60));
    internal bool ResetLayout() => reset();
}
