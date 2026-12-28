using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private static JsonObject ListManagedBackups()
    {
        var result = new JsonObject();
        foreach (string scope in new[] { "settings", "appearance", "connection" })
            result[scope] = ReadManagedBackup(scope)?.Describe() ?? new JsonObject { ["available"] = false };
        return result;
    }

    private static JsonObject ReadManagedJson(string path, bool settings)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, path)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length > (settings ? 4 * 1024 * 1024 : 4096)) throw new InvalidDataException();
        return JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
            ?? throw new InvalidDataException();
    }

    private static AiSettingsBackup? ReadManagedBackup(string scope)
    {
        try
        {
            var (file, variable) = scope switch
            {
                "settings" => ("settings.json", (string?)null),
                "appearance" => ("appearance.json", "LAUNCHER_APPEARANCE_DIR"),
                "connection" => ("connection.json", "LAUNCHER_CONNECTION_DIR"),
                _ => throw new InvalidDataException()
            };
            if (McpToolHelpers.ExistingBackup(file, variable) is not { } path) return null;
            var live = ReadManagedJson(LauncherSettingsPaths.Current(file), scope == "settings");
            var backup = ReadManagedJson(path, scope == "settings");
            if (scope == "appearance") LauncherAppearanceFile.NormalizeBackupBackground(backup);
            return new AiSettingsBackup(scope, live, backup);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or ArgumentException or InvalidOperationException) { return null; }
    }

    private static bool RestoreManagedBackup(AiSettingsBackup plan)
    {
        // Reject any live file that the normal loader would migrate, replace with defaults, or
        // silently discard fields from. The backup is never deserialized into a settings object.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { MaxDepth = 32 };
        var patch = plan.Changes;
        if (plan.Scope == "settings")
        {
            var live = LauncherSettingsStore.Load(persistMigration: false);
            if (!JsonNode.DeepEquals(ReadManagedJson(LauncherPaths.SettingsFile, true), JsonSerializer.SerializeToNode(live, options))) return false;
            var p = live.Params;
            p.Res = patch["res"]?.GetValue<string>() ?? p.Res;
            p.Dlss = patch["dlss"]?.GetValue<string>() ?? p.Dlss;
            p.Fps = patch["fps"]?.GetValue<int>() ?? p.Fps;
            p.RayTracing = patch["rayTracing"]?.GetValue<string>() ?? p.RayTracing;
            p.TextureQuality = patch["textureQuality"]?.GetValue<string>() ?? p.TextureQuality;
            p.VSync = patch["vSync"]?.GetValue<string>() ?? p.VSync;
            return McpToolHelpers.SaveSettingsWithBackup(live);
        }
        if (plan.Scope != "appearance") return false;
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false, namingPolicy: null));
        var current = LauncherAppearanceFile.Load();
        if (!JsonNode.DeepEquals(ReadManagedJson(LauncherSettingsPaths.Current("appearance.json"), false),
            JsonSerializer.SerializeToNode(current, options))) return false;
        TEnum Read<TEnum>(string key, TEnum fallback) where TEnum : struct, Enum =>
            patch[key] is { } node ? Enum.Parse<TEnum>(node.GetValue<string>()) : fallback;
        if (patch["wallpaperMode"] is { } mode)
        {
            if (current.HasWallpaper) return false;
            current = current.WithLauncherBackground(mode.GetValue<string>() == "material"
                ? Read("material", current.Material) : null);
        }
        return McpToolHelpers.SaveAppearanceVerified(current with
        {
            Theme = Read("theme", current.Theme), WindowStyle = Read("windowStyle", current.WindowStyle),
            Material = Read("material", current.Material), MotionEffects = Read("motionEffects", current.MotionEffects)
        });
    }
}
