using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

/// <summary>
/// F10 reads [picture] as an editable preference. A recognised environment value
/// overrides that preference and locks its row for the lifetime of the process.
/// Only persist an override when the player explicitly pins that row.
/// </summary>
internal static partial class GameSettingPins
{
    private const string Prefix = "gamePin.";
    private const string NerrId = "nerr-54";

    // The published Nerr 5.4 and 6.0.x contracts share one set of legacy keys.
    private static string NerrKey(string key) => key switch
    {
        "n54_up" => "upscaler",
        "n54_quality" => "upscaler_mode",
        "n54_generator" => "frame_generator",
        "n54_fg" => "frame_generation",
        "n54_reflex" => "reflex",
        _ => string.Empty,
    };

    // larp-game/src/settings.rs, not a generic INI-to-environment convention.
    private static string Variable(string key) => key switch
    {
        "upscaler" => "LARP_UPSCALER",
        "upscaler_mode" => "LARP_UPSCALER_SCALE",
        "upscaler_sharpening" => "LARP_SHARPENING",
        "fsr_version" => "LARP_FSR_VERSION",
        "anti_lag" => "LARP_ANTI_LAG",
        "frame_generator" => "LARP_FRAME_GENERATOR",
        "frame_generation" => "LARP_FRAME_GENERATION",
        "reflex" => "LARP_REFLEX",
        "frame_rate" => "LARP_FRAME_RATE",
        _ => string.Empty,
    };

    private static string SuspectVariable(string key) => key switch
    {
        "upscaler" => "SUSPECT_UPSCALER",
        "upscaler_mode" => "SUSPECT_UPSCALER_SCALE",
        "upscaler_sharpening" => "SUSPECT_SHARPENING",
        "frame_generator" => "SUSPECT_FRAME_GENERATOR",
        "frame_generation" => "SUSPECT_FRAME_GENERATION",
        "reflex" => "SUSPECT_REFLEX",
        "frame_rate" => "SUSPECT_FRAME_RATE",
        "texture_detail" => "SUSPECT_TEXTURE_DETAIL",
        "vram_limit" => "SUSPECT_CARD_BUDGET_PERCENT",
        "language" => "SUSPECT_LANGUAGE",
        _ => string.Empty,
    };

    private static string PrefixedVariable(string prefix, string key, bool supportsFsrVersion = false,
        bool supportsAntiLag = false, bool supportsExtended = false) => key switch
    {
        "upscaler" => $"{prefix}_UPSCALER",
        "upscaler_mode" => $"{prefix}_UPSCALER_SCALE",
        "upscaler_sharpening" => $"{prefix}_SHARPENING",
        "fsr_version" when supportsFsrVersion => $"{prefix}_FSR_VERSION",
        "anti_lag" when supportsAntiLag => $"{prefix}_ANTI_LAG",
        "frame_generator" => $"{prefix}_FRAME_GENERATOR",
        "frame_generation" => $"{prefix}_FRAME_GENERATION",
        "reflex" => $"{prefix}_REFLEX",
        "frame_rate" => $"{prefix}_FRAME_RATE",
        "texture_detail" when supportsExtended => $"{prefix}_TEXTURE_DETAIL",
        "vram_limit" when supportsExtended => $"{prefix}_CARD_BUDGET_PERCENT",
        "language" when supportsExtended => $"{prefix}_LANGUAGE",
        _ => string.Empty,
    };

    private static string ClancyVariable(string key) => key switch
    {
        "upscaler" => "CLANCY_UPSCALER",
        "upscaler_mode" => "CLANCY_UPSCALER_SCALE",
        "upscaler_sharpening" => "CLANCY_SHARPENING",
        "fsr_version" => "CLANCY_FSR_VERSION",
        "frame_generator" => "CLANCY_FRAME_GENERATOR",
        "frame_generation" => "CLANCY_FRAME_GENERATION",
        "reflex" => "CLANCY_REFLEX",
        "frame_rate" => "CLANCY_FRAME_RATE",
        "texture_detail" => "CLANCY_TEXTURE_DETAIL",
        "language" => "CLANCY_LANGUAGE",
        _ => string.Empty,
    };

    internal static string EnvKey(PortLaunchProfile profile, PortProfileOption option)
    {
        // Bogdy reads this F10 option on restart and accepts the matching process override.
        // Keep other restart-only options out of the pin editor.
        if (profile.Storage.SettingsIni is null || option.Target != "ini" || option.Section != "picture"
            || option.Kind != "select" || (option.AtLaunch && !(profile.Id == "victory-bogdy" && option.Key == "upscaler")))
            return string.Empty;
        if (profile.Id == "suspect")
            return option.Key == option.TargetKey ? SuspectVariable(option.Key) : string.Empty;
        if (profile.Id == "beer")
            return option.Key == option.TargetKey ? PrefixedVariable("BEER", option.Key, supportsExtended: true) : string.Empty;
        if (profile.Id == "clancy")
            return option.Key == option.TargetKey ? ClancyVariable(option.Key) : string.Empty;
        if (profile.Id == "darner")
            return option.Key == option.TargetKey ? PrefixedVariable("DARNER", option.Key, supportsExtended: true) : string.Empty;
        if (profile.Id == "vividia")
            return option.Key == option.TargetKey ? PrefixedVariable("VICTORY", option.Key, supportsExtended: true) : string.Empty;
        if (profile.Id == "victory-bogdy")
            return option.Key == option.TargetKey ? PrefixedVariable("BOGDY", option.Key, supportsExtended: true) : string.Empty;
        if (profile.Id == "yukibare")
            return option.Key == option.TargetKey ? PrefixedVariable("YUKIBARE", option.Key, supportsExtended: true) : string.Empty;
        if (profile.Id is "larp-more-better" or "larp-sandwich" or "gimzzy-larp" or "nerr-6")
            return option.Key == option.TargetKey ? PrefixedVariable("LARP", option.Key, supportsExtended: true) : string.Empty;
        string key = profile.Id switch
        {
            "larp-upstream" or "larp-d" or "vodka" or "vodka-08" or "vodka-09" or "vodka-rdna"
                or "vodka-continued" or "tequila" => option.Key,
            NerrId => NerrKey(option.Key),
            _ => string.Empty,
        };
        return key == option.TargetKey ? Variable(key) : string.Empty;
    }

    internal static bool CanPin(PortLaunchProfile profile, PortProfileOption option) =>
        EnvKey(profile, option).Length > 0;

    internal static IEnumerable<string> RuntimeKeys(PortLaunchProfile profile) =>
        profile.AllOptions().Select(option => EnvKey(profile, option)).Where(name => name.Length > 0);

    // Only these LARP-family profiles have a verified off switch. A similar name or
    // a shared pipeline layout (Beer, Suspect) does not imply the same crash recovery.
    internal static string? Rdna4UpscalerKey(PortLaunchProfile? profile)
    {
        if (profile is null) return "LARP_UPSCALER";
        foreach (var option in profile.AllOptions())
        {
            if (option.TargetKey != "upscaler" || !option.Choices.Any(choice => choice.Value == "off")) continue;
            string name = EnvKey(profile, option);
            if (name is "LARP_UPSCALER" or "CLANCY_UPSCALER" or "BOGDY_UPSCALER") return name;
        }
        return null;
    }

    internal static bool CanPinValue(PortLaunchProfile profile, PortProfileOption option, string value) =>
        !string.IsNullOrWhiteSpace(value)
        && !value.Equals("default", StringComparison.OrdinalIgnoreCase)
        && !value.Equals(option.DefaultValue, StringComparison.OrdinalIgnoreCase)
        && !value.Equals(option.DefaultAlias, StringComparison.OrdinalIgnoreCase)
        && CanPin(profile, option)
        && option.Choices.Any(c => value.Equals(c.Value, StringComparison.OrdinalIgnoreCase));

    internal static string? PinnedValue(PortLaunchProfile profile, PortProfileOption option,
        IReadOnlyDictionary<string, string> stored)
    {
        if (stored.Count == 0 || !CanPin(profile, option))
            return null;
        if (!stored.TryGetValue(Prefix + option.Key, out string? value) &&
            !(profile.Id == NerrId && stored.TryGetValue(option.Key, out value)))
            return null;
        return value is not null && CanPinValue(profile, option, value) ? value : null;
    }

    internal static void SetPin(Action<string, string, string?> write, string repo,
        PortLaunchProfile profile, PortProfileOption option, string? value)
    {
        if (!CanPin(profile, option) || (value is not null && !CanPinValue(profile, option, value)))
            return;
        write(repo, Prefix + option.Key, value);
        if (profile.Id == NerrId)
            write(repo, option.Key, null);
    }

    // Ports accepting --set keep the player's arguments on the command line.
    // Other ports carry these same switches in the plan's environment.
    internal static string? ExplicitValue(string name, Dictionary<string, string> env, IReadOnlyList<string>? args)
    {
        if (LaunchPlan.ArgumentValue(name, args) is { } requested) return requested;
        foreach (var pair in env)
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return null;
    }

    internal static int Apply(PortLaunchProfile profile, IReadOnlyDictionary<string, string> stored,
        Dictionary<string, string> env, IReadOnlySet<string>? protectedKeys, bool disableUpscaler,
        IReadOnlyList<string>? args = null)
    {
        int added = 0;
        bool Available(string name) => protectedKeys?.Contains(name, StringComparer.OrdinalIgnoreCase) != true
            && ExplicitValue(name, env, args) is null;
        // Launch and precompile share this projection. A saved workaround also applies
        // when no pin has been set, and releasing it restores the original pin.
        if (disableUpscaler && Rdna4UpscalerKey(profile) is { } key && Available(key))
        {
            env[key] = "off";
            added++;
        }
        if (stored.Count == 0) return added;
        foreach (var option in profile.AllOptions())
        {
            if (PinnedValue(profile, option, stored) is not { } value) continue;
            string name = EnvKey(profile, option);
            // Explicit --set, contract values and compatibility workarounds win.
            if (!Available(name)) continue;
            env[name] = value;
            added++;
        }
        return added;
    }

    // Work on the freshly parsed version override only. Never rewrite the catalog,
    // cached contract, future variants or the player's settings.ini on profile load.
    internal static void UpgradeNerrProfile(JsonObject profile, string? repo, string? version)
    {
        if (!string.Equals(repo, "kodachromez/nerr-kodachrome", StringComparison.OrdinalIgnoreCase)
            || version is not ("5.4" or "6.0" or "6.0.1") || profile["id"]?.ToString() != NerrId
            || profile["pages"] is not JsonArray pages || profile["storage"] is not JsonObject storage
            || storage["settingsIni"] is not null || storage["dataLayout"]?.ToString() != "direct"
            || storage["titleId"]?.ToString() != LauncherPortIniStore.DefaultTitleId)
            return;

        foreach (var page in pages.OfType<JsonObject>())
        {
            if (page["sections"] is not JsonArray sections) continue;
            foreach (var section in sections.OfType<JsonObject>())
            {
                if (section["options"] is not JsonArray options) continue;
                foreach (var option in options.OfType<JsonObject>())
                {
                    string key = NerrKey(option["key"]?.ToString() ?? "");
                    if (key.Length == 0 || option["target"]?.ToString() != "env"
                        || option["targetKey"]?.ToString() != Variable(key)
                        || option["default"]?.ToString() != "default" || option["choices"] is not JsonArray choices)
                        continue;
                    storage["settingsIni"] ??= new JsonObject { ["relativePath"] = @"{titleId}\settings.ini" };
                    option["atLaunch"] = false;
                    option["target"] = "ini";
                    option["section"] = "picture";
                    option["targetKey"] = key;
                    if (version == "5.4") continue;
                    if (key == "upscaler")
                    {
                        AddChoice(choices, "dittosr", "DittoSR");
                        AddChoice(choices, "xess", "Intel XeSS");
                    }
                    if (key == "frame_generator")
                    {
                        AddChoice(choices, "mvfg", "MVFG");
                        AddChoice(choices, "ditto", "DittoSR");
                        AddChoice(choices, "skodar", "Skodar");
                    }
                }
            }
        }
    }

    private static void AddChoice(JsonArray choices, string value, string name)
    {
        if (choices.OfType<JsonObject>().Any(c => c["value"]?.ToString() == value)) return;
        bool restart = value == "skodar";
        choices.Add(new JsonObject
        {
            ["value"] = value,
            ["label"] = new JsonObject
            {
                ["zh-CN"] = restart ? "Skodar（需重启游戏）" : name,
                ["zh-Hant"] = restart ? "Skodar（需重新啟動遊戲）" : name,
                ["en"] = restart ? "Skodar (restart game)" : name,
                ["ja"] = restart ? "Skodar（ゲームの再起動が必要）" : name,
            },
        });
    }
}
