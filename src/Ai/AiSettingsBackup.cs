using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

// Only this explicit projection is eligible for comparison. Neither the original trees nor
// the projected values are part of the tool result sent to the provider.
internal sealed class AiSettingsBackup
{
    internal string Scope { get; }
    internal JsonObject Changes { get; } = new();
    private readonly JsonObject _before = new();

    internal AiSettingsBackup(string scope, JsonObject live, JsonObject backup)
    {
        Scope = scope;
        if (scope == "settings")
        {
            if (live["params"] is not JsonObject current || backup["params"] is not JsonObject saved)
                throw new InvalidDataException();
            live = current;
            backup = saved;
        }
        void Compare(string key, params string[] allowed)
        {
            if (backup[key] is not JsonValue previous || live[key] is not JsonValue now || JsonNode.DeepEquals(previous, now)) return;
            bool valid = key switch
            {
                "fps" => previous.TryGetValue<int>(out int fps) && fps is >= 30 and <= 1000,
                "automaticSource" => previous.TryGetValue<bool>(out _),
                _ => previous.TryGetValue<string>(out var value) && allowed.Contains(value, StringComparer.Ordinal)
            };
            if (!valid) return;
            _before[key] = now.DeepClone();
            Changes[key] = previous.DeepClone();
        }
        switch (scope)
        {
            case "settings":
                Compare("res", LauncherOptionSets.ResValues);
                Compare("dlss", LauncherOptionSets.DlssValues);
                Compare("fps");
                Compare("rayTracing", LauncherOptionSets.RayTracingValues);
                Compare("textureQuality", LauncherOptionSets.TextureQualityValues);
                Compare("vSync", LauncherOptionSets.VSyncValues);
                break;
            case "appearance":
                // Older 1.x files did not carry a background mode. Treat them as
                // the built-in city so material transitions remain restorable.
                // Work on copies because the caller may use the original trees as
                // the undo fingerprint. Adding the compatibility field in-place
                // would make an otherwise reversible appearance edit look changed.
                live = (JsonObject)live.DeepClone();
                backup = (JsonObject)backup.DeepClone();
                live["wallpaperMode"] ??= "none";
                backup["wallpaperMode"] ??= "none";
                Compare("theme", "Light", "Dark", "System");
                Compare("windowStyle", "Windows10", "Windows11");
                // Only the two built-in background modes can be restored. Never clear
                // an external wallpaper or accept media paths from a backup.
                if (live["wallpaperMode"] is JsonValue mode && mode.TryGetValue<string>(out var currentMode) &&
                    currentMode is "none" or "material" &&
                    backup["wallpaperMode"] is JsonValue old && old.TryGetValue<string>(out var priorMode) &&
                    priorMode is "none" or "material" &&
                    backup["material"] is JsonValue material && material.TryGetValue<string>(out var priorMaterial) &&
                    priorMaterial is "Solid" or "Mica" or "MicaAlt" or "AcrylicThin" or "AcrylicBase")
                {
                    Compare("material", "Solid", "Mica", "MicaAlt", "AcrylicThin", "AcrylicBase");
                    Compare("wallpaperMode", "none", "material");
                }
                Compare("motionEffects", "Full", "Speed");
                break;
            case "connection":
                Compare("automaticSource");
                Compare("manualSource", "R2", "CC");
                break;
            default: throw new InvalidDataException();
        }
    }

    internal JsonObject Describe() => new()
    {
        ["available"] = true,
        ["changedFields"] = new JsonArray(Changes.Select(pair => (JsonNode?)JsonValue.Create(pair.Key)).ToArray()),
        ["canRestore"] = Scope != "connection" && Changes.Count > 0
    };

    internal bool SameSelection(AiSettingsBackup other) => Scope == other.Scope &&
        JsonNode.DeepEquals(_before, other._before) && JsonNode.DeepEquals(Changes, other.Changes);

    internal static string Label(string key) => key switch
    {
        "res" => "launchParamsResolution", "dlss" => "launchParamsDlss", "fps" => "launchParamsFpsLimit",
        "rayTracing" => "launchParamsRayTracing", "textureQuality" => "launchParamsTextureQuality", "vSync" => "launchParamsVSync",
        "theme" => "appearanceTheme", "windowStyle" => "appearanceWindowStyle", "material" => "appearanceMaterial",
        "wallpaperMode" => "skinSourceLauncher", "motionEffects" => "appearanceMotionEffects", _ => key
    };
}
