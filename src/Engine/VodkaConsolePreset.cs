using System.IO;

namespace LauncherVI.Engine;

// VODKA 0.8.x / 0.9.0-rc.4, launcher/src/graphics-presets.ts. PS5 Pro is a UI
// preset, never a CLI token. Keep the shared cloud profile and persisted
// console value usable by older launchers and by the other VODKA builds.
internal sealed class VodkaConsolePreset
{
    internal const string Pro = "ps5-pro";

    internal static bool Supports(string repo, PortLaunchProfile profile, PortProfileOption option) =>
        string.Equals(repo, "skuza-oss/vodka", StringComparison.OrdinalIgnoreCase)
        && profile.Id is "vodka-08" or "vodka-09" && profile.Storage.SettingsIni is not null
        && option is { Key: "console", Target: "cli", CliFlag: "--console", Kind: "select" }
        && option.Choices.Any(c => c.Value == "series-x") && option.Choices.Any(c => c.Value == "series-s");

    internal static IReadOnlyList<PortProfileChoice> Choices(PortProfileOption option) =>
        option.Choices.Any(c => c.Value == Pro) ? option.Choices :
        [.. option.Choices, new PortProfileChoice {
            Value = Pro, Labels = new Dictionary<string, string>
            {
                ["zh-CN"] = "PS5 Pro", ["zh-Hant"] = "PS5 Pro", ["en"] = "PS5 Pro", ["ja"] = "PS5 Pro",
            },
        }];

    internal static string Hint(string locale) => LauncherPortProfiles.Localize(Hints, locale);

    private static readonly Dictionary<string, string> Hints = new()
    {
        ["zh-CN"] = "Series S 更省显存，Series X 提升画质。PS5 Pro 在 Series X 基础上调整光照、阴影和纹理等高级设置，建议使用 12 GB 以上显存。",
        ["zh-Hant"] = "Series S 較省顯示記憶體，Series X 提升畫質。PS5 Pro 在 Series X 基礎上調整光照、陰影和材質等進階設定，建議使用 12 GB 以上顯示記憶體。",
        ["en"] = "Series S uses less VRAM. Series X adds detail. PS5 Pro adjusts lighting, shadows, textures and other advanced settings on top of Series X. At least 12 GB of VRAM is recommended.",
        ["ja"] = "Series S は VRAM の使用量を抑え、Series X は画質を高めます。PS5 Pro は Series X を基に照明、影、テクスチャなどの詳細設定を変更します。VRAM は 12 GB 以上を推奨します。",
    };

    private static readonly (string Key, string Value)[] Details =
    [
        ("bvh_quality", "ultra"),
        ("rt_directional_shadows", "low"),
        ("rt_lod_light_shadows", "on"),
        ("rt_dynamic_shadows", "on"),
        ("global_illumination_quality", "high"),
        ("reflection_quality", "high"),
        ("mirror_quality", "high"),
        ("directional_shadow_quality", "high"),
        ("local_shadow_quality", "high"),
        ("shadow_soft_shadows", "high"),
        ("directional_screen_space_shadow_quality", "2"),
        ("lighting_quality", "high"),
        ("particle_quality", "high"),
        ("subsurface_scatter_quality", "high"),
        ("tessellation", "high"),
        ("texture_quality", "high"),
        ("volumetrics_quality", "medium"),
        ("water_quality", "high"),
        ("async_compute_enabled", "on"),
        ("damage_models_enabled", "on"),
        ("decal_quality", "high"),
        ("decoration_resolution_shift", "0"),
        ("deepsurface_quality", "high"),
        ("fur_display_quality", "high"),
        ("hair_gpu_memory_budget", "high"),
        ("hair_simulation_quality", "high"),
        ("texture_streaming_quality", "medium"),
        ("ped_max_texture_quality", "high"),
        ("ped_prop_max_texture_quality", "high"),
        ("pom_quality", "high"),
        ("shadow_alpha_shadow_quality", "high"),
        ("shadow_alpha_tinted_shadows", "on"),
        ("shadow_grass_shadows", "high"),
        ("shadow_long_shadows", "on"),
        ("shadow_particle_shadows", "on"),
        ("tree_tessellation_enabled", "off"),
        ("vehicle_max_texture_quality", "ultra"),
        ("vehicle_hd_count", "2"),
        ("volumetrics_lighting_quality", "medium"),
        ("volumetrics_raymarch_resolution_unclamped", "on"),
        ("water_lighting_quality", "high"),
        ("water_simulation_quality", "high"),
        ("water_surface_wave_sim_quality", "high"),
        ("weapon_max_texture_quality", "medium"),
        ("map_msaa", "on"),
        ("vrs_enabled", "on"),
        ("timecycle_quality", "medium"),
    ];

    // The upstream launcher recognizes customized Pro settings by majority.
    internal static string DisplayValue(string console, PortIniDocument? ini) =>
        console == "series-x" && ini is not null
        && Details.Count(pair => ini.Get("untested", pair.Key) == pair.Value) > Details.Length / 2
            ? Pro : console;

    // 0.9 remembers the values replaced by Pro for one return to Xbox within
    // this session. Both menus share the session, but not across data paths.
    private sealed record Snapshot(string Path, Dictionary<string, string> Values);
    private Snapshot? _beforePro;

    private static bool Edit(PortIniDocument ini, string current, string selected, bool nvidia,
        Snapshot? capture, Snapshot? restore)
    {
        bool enable = selected == Pro;
        if (!enable && DisplayValue(current, ini) != Pro)
            return false;

        bool changed = false;
        void Override(string section, string key, string value, string fallback = "default")
        {
            string prior = ini.Get(section, key) ?? "default";
            if (enable && capture is not null && prior is not ("" or "default"))
                capture.Values[key] = prior;
            // Leave custom changes made after applying the preset untouched.
            if (!enable && prior != value)
                return;
            if (!enable && restore is not null && restore.Values.TryGetValue(key, out string? saved))
                fallback = saved;
            changed |= ini.SetOrElide(section, key, enable ? value : fallback);
        }

        foreach (var (key, value) in Details)
            Override("untested", key, value);
        bool dlss = nvidia && ini.Get("picture", "upscaler") is null or "default" or "dlss";
        Override("picture", "ray_reconstruction", nvidia ? "on" : "default");
        Override("picture", "reflex", nvidia ? "boost" : "default", dlss ? "on" : "default");
        return changed;
    }

    internal bool TrySave(PortLaunchProfile profile, string path, string current, string selected, bool nvidia,
        Func<string, bool> saveConsole, ref PortIniDocument? settings, out string error)
    {
        error = string.Empty;
        try
        {
            // Reload before editing so F10 changes and unrelated keys survive.
            string? text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { text = null; }

            var candidate = PortIniDocument.Parse(text ?? "");
            bool remember = profile.Id == "vodka-09";
            bool samePath = string.Equals(_beforePro?.Path, path, StringComparison.OrdinalIgnoreCase);
            var capture = remember && selected == Pro && DisplayValue(current, candidate) != Pro
                ? new Snapshot(path, new()) : null;
            var restore = remember && samePath && selected != Pro ? _beforePro : null;
            bool changed = Edit(candidate, current, selected, nvidia, capture, restore);
            if (changed && !candidate.TrySaveAtomic(path, out error))
                return false;

            string console = selected == Pro ? "series-x" : selected;
            if (current != console && !saveConsole(console))
            {
                error = Path.GetFileName(LauncherPaths.SettingsFile);
                // Roll back only our own write, never a later edit by the game.
                if (changed && File.ReadAllText(path) == candidate.Serialize())
                {
                    if (text is null) File.Delete(path);
                    else LauncherPaths.WriteAllTextAtomic(path, text);
                }
                settings = PortIniDocument.Load(path);
                return false;
            }
            // Consume only after both writes succeeded, so a failed exit can be retried.
            if (capture is not null || (samePath && (!remember || selected != Pro)))
                _beforePro = capture;
            settings = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }
}
