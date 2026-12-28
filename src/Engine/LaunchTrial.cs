using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>Build a single-use input for the normal launch planner. It is never passed to the settings store.</summary>
internal sealed record LaunchTrial(string Repo, string Version, string Profile, IReadOnlyDictionary<string, string> Values)
{
    internal const string Classic = "$classic";
    internal string? ExpectedDirectory { get; init; }

    // Restrict replay to explicit picture controls. In particular, a local snapshot is
    // not a source of arbitrary launch options, file names or environment variables.
    private static readonly HashSet<string> PictureKeys = new(StringComparer.Ordinal)
    {
        "resolution", "console", "upscaler", "upscaler_mode", "fsr", "dlss", "frame_generator",
        "frame_generation", "frame_rate", "reflex", "anti_lag", "fsr_version", "dlssFg", "framegen",
        "fsrFramegen", "graphics_quality_preset", "texture_quality", "rayTracing", "ov_victory_rt_preset",
        "directional_shadow_quality", "local_shadow_quality", "rt_directional_shadows", "rt_local_shadows",
        "rt_dynamic_shadows", "n54_up", "n54_quality", "n54_generator", "n54_fg", "n54_reflex"
    };

    private static bool Listed(PortProfileOption option, string value) =>
        PictureKeys.Contains(option.Key) && KnownGoodRun.ValidText(value, 80) &&
        (option.Choices.Any(c => c.Value == value) || value == option.DefaultValue ||
            LauncherPortProfiles.IsBooleanKind(option.Kind) && value is "true" or "false" or "on" or "off" or "0" or "1");

    internal static bool CanApply(PortLaunchProfile profile, PortProfileOption option, string value) =>
        Listed(option, value) && (option.Target is "env" or "cli" || GameSettingPins.CanPinValue(profile, option, value));

    internal bool Matches(string? repo, string? version) =>
        string.Equals(repo, Repo, StringComparison.OrdinalIgnoreCase) && version == Version;

    internal bool Matches(InstalledPort? installed) =>
        installed is not null && Matches(installed.Repo, installed.Version)
        && string.Equals(ExpectedDirectory, installed.PortDir, StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, string> ReadPicture(PortLaunchProfile profile,
        IReadOnlyDictionary<string, string> stored, string directory)
    {
        var result = new Dictionary<string, string>();
        PortIniDocument? ini = null;
        if (profile.Storage.SettingsIni is { } spec)
        {
            // LoadSettings is deliberately forgiving for editors. A locked or
            // unreadable file must not turn an existing recovery point into defaults.
            string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: directory);
            try { ini = PortIniDocument.Parse(File.ReadAllText(path), spec.Delimiter); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
        foreach (var opt in profile.AllOptions().Where(o => PictureKeys.Contains(o.Key)))
        {
            string value = LauncherPortProfiles.ResolveEffectiveValue(profile, opt, stored, ini);
            if (Listed(opt, value)) result.TryAdd(opt.Key, value);
        }
        return result;
    }

    internal static Dictionary<string, string> ReadClassic(LaunchParamsSettings p) =>
        !p.OverrideGameSettings ? [] : new()
        {
            ["res"] = p.Res,
            ["dlss"] = p.Dlss,
            ["fps"] = p.Fps.ToString(CultureInfo.InvariantCulture),
            ["framegen"] = p.Framegen.ToString(CultureInfo.InvariantCulture),
            ["fgType"] = p.FgType,
            ["seriesS"] = p.SeriesS ? "1" : "0",
            ["texture_quality"] = p.TextureQuality,
            ["rayTracing"] = p.RayTracing,
            ["vsync"] = p.VSync
        };

    internal static bool ValidClassic(string key, string value) => key switch
    {
        "res" => LauncherOptionSets.ResValues.Contains(value, StringComparer.Ordinal),
        "fps" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int fps)
            && fps is >= 30 and <= 1000,
        "dlss" => LauncherOptionSets.DlssValues.Contains(value, StringComparer.Ordinal),
        "framegen" => value.Length == 1 && value[0] is >= '0' and <= '6',
        "fgType" => LauncherOptionSets.FgTypeValues.Contains(value, StringComparer.Ordinal),
        "seriesS" => value is "0" or "1",
        "texture_quality" => LauncherOptionSets.TextureQualityValues.Contains(value, StringComparer.Ordinal),
        "rayTracing" => LauncherOptionSets.RayTracingValues.Contains(value, StringComparer.Ordinal),
        "vsync" => LauncherOptionSets.VSyncValues.Contains(value, StringComparer.Ordinal),
        _ => false
    };

    // Validate using the same CLI/environment precedence that prevents a pin
    // from replacing an explicit --set, contract value or driver workaround.
    internal string? Conflict(PortLaunchProfile? profile, LaunchParamsSettings graphics, LaunchPlan plan)
    {
        if (profile is null)
        {
            var effective = ReadClassic(graphics);
            foreach (var (key, wanted) in Values)
                if (effective.GetValueOrDefault(key) != wanted) return key;
            return null;
        }
        foreach (var (key, wanted) in Values)
        {
            var option = profile.AllOptions().FirstOrDefault(o => o.Key == key);
            if (option is null) return key;
            if (!option.IsIniBacked)
            {
                if (!LauncherPortProfiles.MatchesEmittedOption(option, wanted, plan)) return key;
                continue;
            }
            string variable = GameSettingPins.EnvKey(profile, option);
            if (variable.Length == 0 || !string.Equals(wanted,
                GameSettingPins.ExplicitValue(variable, plan.Env, plan.Args), StringComparison.OrdinalIgnoreCase))
                return key;
        }
        return null;
    }

    internal LauncherSettings? Project(LauncherSettings original, PortLaunchProfile? profile)
    {
        if (Values.Count == 0 || Profile != (profile?.Id ?? Classic)) return null;
        var graphics = original.EffectiveParamsFor(Repo).Clone();
        var input = new LauncherSettings
        {
            GameDir = original.GameDir, GameExe = original.GameExe,
            DeployRoot = original.DeployRoot, ShaderRoot = original.ShaderRoot,
            Ui = original.Ui, Launch = original.Launch, Precompile = original.Precompile,
            Params = graphics
        };
        // PortCacheDir derives its version component from the installation ledger.
        if (original.Installed.TryGetValue(Repo, out var port)) input.Installed[Repo] = port;
        if (profile is null)
        {
            graphics.OverrideGameSettings = true;
            foreach (var (key, value) in Values)
            {
                if (!ValidClassic(key, value)) return null;
                switch (key)
                {
                    case "res": graphics.Res = value; break;
                    case "dlss": graphics.Dlss = value; break;
                    case "fps": graphics.Fps = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "framegen": graphics.Framegen = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "fgType": graphics.FgType = value; break;
                    case "seriesS": graphics.SeriesS = value == "1"; break;
                    case "texture_quality": graphics.TextureQuality = value; break;
                    case "rayTracing": graphics.RayTracing = value; break;
                    case "vsync": graphics.VSync = value; break;
                }
            }
            return input;
        }

        input.PortProfileValues[Repo] = new(original.PortProfileValuesFor(Repo), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Values)
        {
            var option = profile.AllOptions().FirstOrDefault(o => o.Key == key);
            if (option is null || !CanApply(profile, option, value)) return null;
            if (option.IsIniBacked)
                GameSettingPins.SetPin(input.SetPortProfileValue, Repo, profile, option, value);
            else
                input.SetPortProfileValue(Repo, key, value);
        }
        return input;
    }
}
