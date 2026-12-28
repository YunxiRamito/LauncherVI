using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal enum GraphicsEstimateSource
{
    StarScout,
    LocalGpu,
    Generic,
}

internal enum GraphicsVramPressure
{
    Low,
    Medium,
    High,
    Critical,
}

internal sealed record PrimaryGpuInfo(
    string DisplayName,
    string Vendor,
    string Architecture,
    long DedicatedMemoryMiB,
    bool IsLaptop,
    bool IsBlackwell);

internal sealed record GraphicsTierEstimate(
    int Tier,
    int EstimatedFps,
    int? StarScoutSamples,
    GraphicsEstimateSource Source,
    GraphicsVramPressure VramPressure,
    double EstimatedVramGiB,
    int RecommendedTier,
    string GpuLabel,
    bool FrameGenBoosted);

internal sealed record GraphicsTierPlan(
    int Tier,
    IReadOnlyDictionary<string, string> ProfileValues,
    IReadOnlyList<string> SummaryItems,
    int ChangedCount,
    int PinnedSkippedCount,
    bool ClassicMode);

/// <summary>
/// Five-tier Performance to Quality preset engine with hardware-aware option mapping
/// and real-time FPS / VRAM pressure estimation (anchored on local Star Scout cache
/// when available, falling back cleanly to local GPU baseline estimation).
/// </summary>
internal static class LauncherGraphicsTier
{
    internal const int TierCount = 5;
    private static readonly double[] TierFpsMultipliers = [1.56, 1.28, 1.00, 0.80, 0.58];
    private static readonly double[] TierVramGiB = [5.2, 6.8, 8.6, 10.8, 13.8];

    private static readonly object ScoutCacheGate = new();
    private static DateTime _scoutCacheLoadedAtUtc;
    private static Dictionary<string, (double MedianFps, int Samples)>? _scoutByRepo;
    private static string _scoutNormalizedGpu = string.Empty;

    internal static PrimaryGpuInfo DetectPrimaryGpu()
    {
        IReadOnlyList<GpuAdapter> adapters = LauncherGpuInventory.Detect();
        GpuAdapter? best = adapters
            .OrderByDescending(a => a.DedicatedMemoryMiB)
            .ThenBy(a => Array.IndexOf(RepositoryBuildMatcher.VendorOrder, a.Vendor))
            .FirstOrDefault();

        string specGpu = string.Empty;
        try { specGpu = (LauncherBenchmarkCollector.GetHardwareSpec().Gpu ?? string.Empty).Trim(); }
        catch { /* best effort */ }

        string displayName = specGpu.Length > 0 ? specGpu : (best?.Name ?? string.Empty);
        string vendor = best?.Vendor ?? string.Empty;
        if (vendor.Length == 0 && displayName.Length > 0)
            vendor = LauncherGpuInventory.Classify(displayName).Vendor;
        string arch = best?.Architecture ?? string.Empty;
        long vramMiB = best?.DedicatedMemoryMiB ?? 0;
        bool isLaptop = Regex.IsMatch(displayName, @"\b(Laptop|Mobile|Max-Q|Notebook)\b", RegexOptions.IgnoreCase);
        bool isBlackwell = string.Equals(arch, "Blackwell", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(displayName, @"\bRTX\s*5\d{3}\b", RegexOptions.IgnoreCase);

        return new PrimaryGpuInfo(displayName, vendor, arch, vramMiB, isLaptop, isBlackwell);
    }

    internal static GraphicsTierEstimate Estimate(string repo, int tier, PrimaryGpuInfo gpu, bool frameGenActive)
    {
        tier = Math.Clamp(tier, 0, TierCount - 1);
        double baseFps;
        int? samples = null;
        GraphicsEstimateSource source;

        if (TryGetStarScoutAnchor(repo, gpu.DisplayName, out double scoutMedian, out int scoutCount))
        {
            baseFps = scoutMedian;
            samples = scoutCount;
            source = GraphicsEstimateSource.StarScout;
        }
        else if (TryEstimateLocalGpuBaseline(gpu, out double localBase))
        {
            baseFps = localBase;
            source = GraphicsEstimateSource.LocalGpu;
        }
        else
        {
            baseFps = 48.0;
            source = GraphicsEstimateSource.Generic;
        }

        double tierFps = baseFps * TierFpsMultipliers[tier];
        if (frameGenActive)
            tierFps *= 1.48;
        int estimatedFps = Math.Clamp((int)Math.Round(tierFps), 15, 240);

        double vramNeed = TierVramGiB[tier];
        GraphicsVramPressure pressure = ComputeVramPressure(vramNeed, gpu.DedicatedMemoryMiB);
        int recommended = ComputeRecommendedTier(baseFps, gpu.DedicatedMemoryMiB);

        return new GraphicsTierEstimate(
            Tier: tier,
            EstimatedFps: estimatedFps,
            StarScoutSamples: samples,
            Source: source,
            VramPressure: pressure,
            EstimatedVramGiB: vramNeed,
            RecommendedTier: recommended,
            GpuLabel: gpu.DisplayName,
            FrameGenBoosted: frameGenActive);
    }

    internal static int InferInitialTier(PortLaunchProfile? profile, string repo, LauncherSettings settings,
        PortIniDocument? ini, ControlsIniDocument? controls, PrimaryGpuInfo gpu)
    {
        if (profile is null)
        {
            var p = settings.EffectiveParamsFor(repo);
            if (!p.OverrideGameSettings)
                return ComputeRecommendedTier(TryEstimateLocalGpuBaseline(gpu, out double b) ? b : 48, gpu.DedicatedMemoryMiB);
            if (p.SeriesS && p.Dlss is "performance") return 0;
            if (p.Res == "4k" && p.RayTracing is "high" or "ultra") return 4;
            if (p.Res == "1440" && p.RayTracing is "medium" or "high" or "ultra") return 3;
            if (p.Res == "1080to1440" || p.SeriesS) return 1;
            return 2;
        }

        var stored = settings.PortProfileValuesFor(repo);
        string Read(string key)
        {
            var opt = profile.FindOption(key);
            return opt is null ? string.Empty
                : LauncherPortProfiles.ResolveEffectiveValue(profile, opt, stored, ini, controls).Trim().ToLowerInvariant();
        }

        string res = Read("resolution");
        string console = Read("console");
        string upMode = Read("upscaler_mode");
        string tex = Read("texture_quality");
        if (res.StartsWith("3840x", StringComparison.Ordinal) || tex == "ultra") return 4;
        if (res.StartsWith("1280x", StringComparison.Ordinal) || upMode == "ultra performance") return 0;
        if (console == "series-s" || upMode == "performance") return 1;
        if (res.StartsWith("2560x", StringComparison.Ordinal) && upMode is "quality" or "native") return 3;
        return ComputeRecommendedTier(TryEstimateLocalGpuBaseline(gpu, out double baseVal) ? baseVal : 48, gpu.DedicatedMemoryMiB);
    }

    internal static GraphicsTierPlan BuildPortProfilePlan(
        PortLaunchProfile profile,
        string repo,
        int tier,
        PrimaryGpuInfo gpu,
        IReadOnlyDictionary<string, string> storedValues,
        PortIniDocument? settingsIni,
        ControlsIniDocument? controlsIni,
        string locale)
    {
        tier = Math.Clamp(tier, 0, TierCount - 1);
        var allOptions = profile.AllOptions()
            .Where(o => !string.Equals(o.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int pinnedSkipped = 0;

        bool IsPinned(PortProfileOption opt) => GameSettingPins.PinnedValue(profile, opt, storedValues) is not null;

        bool TrySelect(string key, params string[] candidates)
        {
            if (!allOptions.TryGetValue(key, out var opt))
                return false;
            if (IsPinned(opt))
            {
                pinnedSkipped++;
                return false;
            }
            foreach (string candidate in candidates)
            {
                if (opt.Choices.Any(c => string.Equals(c.Value, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    string exact = opt.Choices.First(c => string.Equals(c.Value, candidate, StringComparison.OrdinalIgnoreCase)).Value;
                    values[opt.Key] = exact;
                    return true;
                }
            }
            return false;
        }

        bool TryToggle(string key, bool on)
        {
            if (!allOptions.TryGetValue(key, out var opt))
                return false;
            if (IsPinned(opt))
            {
                pinnedSkipped++;
                return false;
            }
            if (LauncherPortProfiles.IsBooleanKind(opt.Kind))
            {
                values[opt.Key] = opt.DefaultValue.ToLowerInvariant() switch
                {
                    "1" or "0" => on ? "1" : "0",
                    "on" or "off" => on ? "on" : "off",
                    _ => on ? "true" : "false",
                };
                return true;
            }
            return TrySelect(key, on ? "on" : "off");
        }

        bool isNvidia = string.Equals(gpu.Vendor, "Nvidia", StringComparison.OrdinalIgnoreCase);
        bool isIntel = string.Equals(gpu.Vendor, "Intel", StringComparison.OrdinalIgnoreCase);
        bool lowVram = gpu.DedicatedMemoryMiB is > 0 and <= 8500;

        // 1. Resolution
        string[] resTargets = tier switch
        {
            0 => lowVram ? ["1280x720", "1664x936", "1920x1080"] : ["1664x936", "1920x1080"],
            1 => ["1920x1080", "1664x936"],
            2 => lowVram ? ["1920x1080", "2560x1440"] : ["2560x1440", "1920x1080"],
            3 => ["2560x1440", "1920x1080"],
            _ => ["3840x2160", "2560x1440"],
        };
        TrySelect("resolution", resTargets);

        // 2. Console profile
        string consoleTarget = tier <= 1 || (tier == 2 && lowVram && gpu.DedicatedMemoryMiB <= 6500)
            ? "series-s" : "series-x";
        TrySelect("console", consoleTarget);

        // 3. Upscaler + mode
        string[] preferredUpscalers = isNvidia
            ? ["dlss", "fsr", "xess"]
            : isIntel
                ? ["xess", "fsr"]
                : ["fsr", "xess"];
        string[] upModes = tier switch
        {
            0 => ["ultra performance", "performance"],
            1 => ["performance", "balanced"],
            2 => ["balanced", "quality"],
            3 => ["quality", "ultra quality", "native"],
            _ => ["quality", "native", "ultra quality"],
        };

        if (allOptions.ContainsKey("upscaler"))
        {
            if (tier == 4 && TrySelect("upscaler", preferredUpscalers))
                TrySelect("upscaler_mode", upModes);
            else if (TrySelect("upscaler", preferredUpscalers))
                TrySelect("upscaler_mode", upModes);
        }
        else if (allOptions.ContainsKey("fsr"))
        {
            if (isNvidia && allOptions.ContainsKey("dlss"))
            {
                TryToggle("dlss", true);
                TrySelect("fsr", "off");
            }
            else
            {
                TryToggle("dlss", false);
                TrySelect("fsr", tier switch
                {
                    0 => ["ultra-performance", "performance"],
                    1 => ["performance", "balanced"],
                    2 => ["balanced", "quality"],
                    3 => ["quality"],
                    _ => ["native", "quality"],
                });
            }
        }

        // 4. Frame Generation (enable 2x on lower tiers when supported for smooth feel)
        bool wantFg = tier <= 1 || (tier == 2 && lowVram);
        if (allOptions.ContainsKey("frame_generation"))
        {
            TrySelect("frame_generation", wantFg ? ["2x", "default"] : ["off", "default"]);
            if (wantFg)
                TrySelect("frame_generator", isNvidia ? ["dlss", "fsr", "xess"] : isIntel ? ["xess", "fsr"] : ["fsr", "xess"]);
        }
        else if (allOptions.ContainsKey("dlssFg"))
        {
            TrySelect("dlssFg", wantFg && isNvidia ? ["2", "0"] : ["0"]);
            TryToggle("framegen", wantFg);
            TryToggle("fsrFramegen", wantFg && !isNvidia);
        }

        // 5. Graphics preset / textures / shadows / ray tracing
        string presetDigit = tier switch { 0 => "0", 1 => "1", 2 => "1", 3 => "2", _ => "3" };
        TrySelect("graphics_quality_preset", presetDigit, "default");

        string qualityWord = tier switch { 0 => "low", 1 => "medium", 2 => "high", 3 => "high", _ => "ultra" };
        string shadowWord = tier switch { 0 => "low", 1 => "low", 2 => "medium", 3 => "high", _ => "ultra" };
        TrySelect("texture_quality", qualityWord);
        TrySelect("directional_shadow_quality", shadowWord);
        TrySelect("local_shadow_quality", shadowWord);

        bool wantRt = tier >= 3;
        TryToggle("rayTracing", wantRt);
        TrySelect("rt_directional_shadows", tier switch { 0 => "low", 1 => "low", 2 => "medium", 3 => "high", _ => "ultra" });
        TrySelect("rt_local_shadows", tier switch { 0 => "low", 1 => "low", 2 => "medium", 3 => "high", _ => "ultra" });
        TrySelect("rt_dynamic_shadows", wantRt ? "on" : "off");
        TrySelect("ov_victory_rt_preset", wantRt ? "default" : "nort");

        // Count real changes vs current effective values and compose crisp summary chips
        int changedCount = 0;
        foreach (var (key, proposed) in values)
        {
            if (!allOptions.TryGetValue(key, out var opt))
                continue;
            string current = LauncherPortProfiles.ResolveEffectiveValue(profile, opt, storedValues, settingsIni, controlsIni);
            if (!string.Equals(current.Trim(), proposed.Trim(), StringComparison.OrdinalIgnoreCase))
                changedCount++;
        }

        List<string> summary = BuildSummaryChips(profile, allOptions, values, locale);
        return new GraphicsTierPlan(tier, values, summary, changedCount, pinnedSkipped, ClassicMode: false);
    }

    internal static (int SavedCount, string? Error) ApplyPortProfilePlan(
        PortLaunchProfile profile,
        string repo,
        GraphicsTierPlan plan,
        LauncherSettings settings,
        string? installDir)
    {
        if (plan.ProfileValues.Count == 0)
            return (0, null);

        // Stage file edits separately. Never mutate the live profile before the settings
        // transaction succeeds, and never treat an unreadable INI as an empty document.
        var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var stored = settings.PortProfileValuesFor(repo);
        bool sidecarDirty = false;
        int savedCount = 0;
        string? path = null, original = null;
        PortIniDocument? candidate = null;
        try
        {
            foreach (var (key, newValue) in plan.ProfileValues)
            {
                var option = profile.FindOption(key);
                if (option is null || GameSettingPins.PinnedValue(profile, option, stored) is not null)
                    continue;

                string target = option.Target.ToLowerInvariant();
                if (target == "controls-ini") continue;
                if (target == "ini")
                {
                    var spec = profile.Storage.SettingsIni;
                    if (candidate is null)
                    {
                        path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: installDir);
                        try { original = File.ReadAllText(path); }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                        candidate = PortIniDocument.Parse(original ?? "", spec?.Delimiter is { Length: > 0 } d ? d : " = ");
                    }
                    string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
                    string keyword = spec?.DefaultKeyword is { Length: > 0 } kw ? kw : option.DefaultValue;
                    if ((spec?.ElideDefault ?? true) && (newValue.Length == 0 ||
                        string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(newValue, keyword, StringComparison.OrdinalIgnoreCase)))
                        candidate.Remove(option.Section, targetKey);
                    else
                        candidate.Set(option.Section, targetKey, newValue);
                }
                else
                {
                    bool isDefault = LauncherPortProfiles.IsBooleanKind(option.Kind)
                        ? LauncherPortProfiles.IsTruthy(newValue) == LauncherPortProfiles.IsTruthy(option.DefaultValue)
                        : string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase)
                          || (option.Nullable && string.IsNullOrWhiteSpace(newValue));
                    changes[option.Key] = isDefault ? null : newValue;
                    if (target == "sidecar-ini") sidecarDirty = true;
                }
                savedCount++;
            }

            if (candidate is not null && !candidate.TrySaveAtomic(path!, out string error))
                return (0, error);

            if (changes.Count > 0 && !LauncherSettingsChanges.EditProfile(repo, draft =>
            {
                foreach (var (key, value) in changes) draft.SetPortProfileValue(repo, key, value);
            }))
            {
                // Same compensation rule as VodkaConsolePreset: do not undo a subsequent edit.
                if (candidate is not null && File.ReadAllText(path!) == candidate.Serialize())
                {
                    if (original is null) File.Delete(path!);
                    else LauncherPaths.WriteAllTextAtomic(path!, original);
                }
                return (0, Path.GetFileName(LauncherPaths.SettingsFile));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (0, ex.Message);
        }

        if (sidecarDirty && !string.IsNullOrWhiteSpace(installDir))
        {
            var current = LauncherRuntime.Settings;
            LauncherPortProfiles.SyncSidecars(profile, current.PortProfileValuesFor(repo),
                installDir, LauncherPaths.DataDir, current.GameDir);
        }
        return (savedCount, null);
    }

    internal static GraphicsTierPlan BuildClassicPlan(LaunchParamsSettings current, int tier, PrimaryGpuInfo gpu, Func<string, string> text)
    {
        tier = Math.Clamp(tier, 0, TierCount - 1);
        var next = ClassicValuesForTier(tier, gpu);
        int changed = 0;
        if (!current.OverrideGameSettings) changed++;
        if (!string.Equals(current.Res, next.Res, StringComparison.OrdinalIgnoreCase)) changed++;
        if (!string.Equals(current.Dlss, next.Dlss, StringComparison.OrdinalIgnoreCase)) changed++;
        if (!string.Equals(current.RayTracing, next.RayTracing, StringComparison.OrdinalIgnoreCase)) changed++;
        if (!string.Equals(current.TextureQuality, next.TextureQuality, StringComparison.OrdinalIgnoreCase)) changed++;
        if (!string.Equals(current.FgType, next.FgType, StringComparison.OrdinalIgnoreCase)) changed++;
        if (current.Framegen != next.Framegen || current.FramegenReady != (next.Framegen > 0)) changed++;
        if (current.SeriesS != next.SeriesS) changed++;

        var chips = new List<string>
        {
            next.Res switch { "4k" => "4K", "1080to1440" => "1080p→1440p", _ => "1440p" },
            "DLSS " + text(next.Dlss switch { "quality" => "launchParamsDlssQuality", "balanced" => "launchParamsDlssBalanced", "performance" => "launchParamsDlssPerformance", _ => "launchParamsDlssOff" }),
            text("launchParamsRayTracing") + " " + text(next.RayTracing switch { "low" => "launchParamsRtLow", "medium" => "launchParamsRtMedium", "high" => "launchParamsRtHigh", "ultra" => "launchParamsRtUltra", _ => "launchParamsRtOff" }),
        };
        if (next.Framegen > 0)
            chips.Add($"{text("launchParamsFramegen")} {next.Framegen}x");
        if (next.SeriesS)
            chips.Add("Series S");

        return new GraphicsTierPlan(tier, new Dictionary<string, string>(), chips, changed, 0, ClassicMode: true);
    }

    internal static bool ApplyClassicPlan(LaunchParameterTarget target, int tier, PrimaryGpuInfo gpu)
    {
        var next = ClassicValuesForTier(tier, gpu);
        return LauncherSettingsChanges.EditParameters(target, p =>
        {
            p.OverrideGameSettings = true;
            p.Res = next.Res;
            p.Dlss = next.Dlss;
            p.RayTracing = next.RayTracing;
            p.TextureQuality = next.TextureQuality;
            p.FgType = next.FgType;
            p.Framegen = next.Framegen;
            p.FramegenReady = next.Framegen > 0;
            p.SeriesS = next.SeriesS;
            return true;
        });
    }

    internal static bool PlanUsesFrameGen(GraphicsTierPlan plan, int tier, PrimaryGpuInfo gpu)
    {
        if (plan.ClassicMode)
            return ClassicValuesForTier(tier, gpu).Framegen > 0;
        if (plan.ProfileValues.TryGetValue("frame_generation", out string? fg))
            return fg is "2x" or "3x" or "4x" or "5x" or "6x";
        if (plan.ProfileValues.TryGetValue("dlssFg", out string? dfg))
            return dfg is "2" or "3" or "4" or "5" or "6";
        if (plan.ProfileValues.TryGetValue("framegen", out string? bfg))
            return LauncherPortProfiles.IsTruthy(bfg);
        return false;
    }

    private static (string Res, string Dlss, string RayTracing, string TextureQuality, string FgType, int Framegen, bool SeriesS)
        ClassicValuesForTier(int tier, PrimaryGpuInfo gpu)
    {
        bool isNvidia = string.Equals(gpu.Vendor, "Nvidia", StringComparison.OrdinalIgnoreCase);
        string fgType = isNvidia ? "dlss" : "fsr";
        return tier switch
        {
            0 => ("1080to1440", "performance", "off", "low", fgType, 2, true),
            1 => ("1080to1440", "balanced", "off", "medium", fgType, 2, gpu.DedicatedMemoryMiB is > 0 and <= 8500),
            2 => ("1440", "balanced", "low", "high", fgType, 0, false),
            3 => ("1440", "quality", "high", "high", fgType, 0, false),
            _ => ("4k", "quality", "ultra", "ultra", fgType, 0, false),
        };
    }

    private static List<string> BuildSummaryChips(
        PortLaunchProfile profile,
        Dictionary<string, PortProfileOption> options,
        Dictionary<string, string> values,
        string locale)
    {
        var chips = new List<string>();
        string LabelFor(string key, string val)
        {
            if (!options.TryGetValue(key, out var opt))
                return val;
            if (LauncherPortProfiles.IsBooleanKind(opt.Kind))
                return LauncherPortProfiles.IsTruthy(val)
                    ? (locale == "en" ? "On" : locale == "ja" ? "オン" : locale == "zh-Hant" ? "開" : "开")
                    : (locale == "en" ? "Off" : locale == "ja" ? "オフ" : locale == "zh-Hant" ? "關" : "关");
            return opt.Choices.FirstOrDefault(c => string.Equals(c.Value, val, StringComparison.OrdinalIgnoreCase))?.Label(locale) ?? val;
        }

        if (values.TryGetValue("resolution", out string? res))
            chips.Add(res switch { "3840x2160" => "4K", "2560x1440" => "1440p", "1920x1080" => "1080p", "1280x720" => "720p", _ => res });
        if (values.TryGetValue("console", out string? console))
            chips.Add(console == "series-s" ? "Series S" : "Series X");
        if (values.TryGetValue("upscaler", out string? up))
        {
            string upName = up.ToUpperInvariant();
            if (values.TryGetValue("upscaler_mode", out string? um))
                chips.Add($"{upName} {LabelFor("upscaler_mode", um)}");
            else
                chips.Add(upName);
        }
        else if (values.TryGetValue("dlss", out string? dlss) && LauncherPortProfiles.IsTruthy(dlss))
        {
            chips.Add("DLSS");
        }
        else if (values.TryGetValue("fsr", out string? fsr) && !string.Equals(fsr, "off", StringComparison.OrdinalIgnoreCase))
        {
            chips.Add("FSR " + LabelFor("fsr", fsr));
        }

        if (values.TryGetValue("frame_generation", out string? fg) && fg is "2x" or "3x" or "4x")
            chips.Add($"FG {fg}");
        else if (values.TryGetValue("dlssFg", out string? dfg) && dfg is "2" or "3" or "4")
            chips.Add($"FG {dfg}x");

        if (values.TryGetValue("texture_quality", out string? tex))
            chips.Add(LabelFor("texture_quality", tex));
        else if (values.TryGetValue("rayTracing", out string? rt))
            chips.Add("RT " + LabelFor("rayTracing", rt));

        return chips;
    }

    private static bool TryGetStarScoutAnchor(string repo, string gpuModel, out double medianFps, out int samples)
    {
        medianFps = 0;
        samples = 0;
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(gpuModel))
            return false;

        string normalized = McpStarScoutSamples.Normalize(gpuModel);
        if (normalized.Length == 0)
            return false;

        lock (ScoutCacheGate)
        {
            if (_scoutByRepo is null || !string.Equals(_scoutNormalizedGpu, normalized, StringComparison.Ordinal) ||
                DateTime.UtcNow - _scoutCacheLoadedAtUtc > TimeSpan.FromMinutes(2))
            {
                _scoutByRepo = LoadStarScoutCache(normalized);
                _scoutNormalizedGpu = normalized;
                _scoutCacheLoadedAtUtc = DateTime.UtcNow;
            }
            if (_scoutByRepo.TryGetValue(repo, out var hit) && hit.Samples >= 3 && hit.MedianFps is > 5 and <= 300)
            {
                medianFps = hit.MedianFps;
                samples = hit.Samples;
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, (double MedianFps, int Samples)> LoadStarScoutCache(string normalizedGpu)
    {
        var map = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
        string[] candidates =
        [
            Path.Combine(LauncherPaths.DataDir, "portwatch-cache", "site-stats.json"),
            Path.Combine(LauncherPaths.CacheDir, "site-stats.json"),
        ];
        foreach (string path in candidates)
        {
            if (!File.Exists(path))
                continue;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 4 * 1024 * 1024)
                    continue;
                using var doc = JsonDocument.Parse(stream);
                if (!doc.RootElement.TryGetProperty("repos", out var repos) || repos.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var repoObj in repos.EnumerateArray())
                {
                    if (!repoObj.TryGetProperty("repo", out var idProp) || idProp.ValueKind != JsonValueKind.String)
                        continue;
                    string? repoId = idProp.GetString();
                    if (string.IsNullOrWhiteSpace(repoId) || !repoObj.TryGetProperty("topGpus", out var topGpus) ||
                        topGpus.ValueKind != JsonValueKind.Array)
                        continue;
                    int bestCount = 0;
                    double bestFps = 0;
                    foreach (var row in topGpus.EnumerateArray())
                    {
                        if (!row.TryGetProperty("gpu", out var g) || g.ValueKind != JsonValueKind.String)
                            continue;
                        if (!string.Equals(McpStarScoutSamples.Normalize(g.GetString() ?? string.Empty), normalizedGpu, StringComparison.Ordinal))
                            continue;
                        if (row.TryGetProperty("fpsSamples", out var cnt) && cnt.TryGetInt32(out int n) && n > bestCount &&
                            row.TryGetProperty("avgFps", out var fps) && fps.TryGetDouble(out double f) && f is > 5 and <= 300)
                        {
                            bestCount = n;
                            bestFps = f;
                        }
                    }
                    if (bestCount >= 3)
                        map[repoId] = (bestFps, bestCount);
                }
                if (map.Count > 0)
                    break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
        return map;
    }

    private static bool TryEstimateLocalGpuBaseline(PrimaryGpuInfo gpu, out double balancedFps)
    {
        balancedFps = 0;
        string name = gpu.DisplayName;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        double? score = null;
        // NVIDIA RTX 50 / 40 / 30 / 20 series
        Match nv = Regex.Match(name, @"\bRTX\s*(?<num>[2345]\d{3})\s*(?<suf>Ti\s*SUPER|SUPER|Ti)?\b", RegexOptions.IgnoreCase);
        if (nv.Success && int.TryParse(nv.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nvNum))
        {
            string suf = nv.Groups["suf"].Value.Trim().ToUpperInvariant();
            score = nvNum switch
            {
                >= 5090 => 118, >= 5080 => 98, >= 5070 => 80, >= 5060 => 64,
                >= 4090 => 102, >= 4080 => 84, >= 4070 => 66, >= 4060 => 50, >= 4050 => 38,
                >= 3090 => 74, >= 3080 => 66, >= 3070 => 54, >= 3060 => 42, >= 3050 => 30,
                >= 2080 => 48, >= 2070 => 40, >= 2060 => 33,
                _ => 36,
            };
            if (suf.Contains("TI")) score += 6;
            else if (suf.Contains("SUPER")) score += 4;
        }
        else if (Regex.IsMatch(name, @"\bGTX\s*16\d{2}\b", RegexOptions.IgnoreCase))
        {
            score = 26;
        }
        else
        {
            Match amd = Regex.Match(name, @"\bRX\s*(?<num>[679]\d{3})\s*(?<suf>XTX|XT|GRE)?\b", RegexOptions.IgnoreCase);
            if (amd.Success && int.TryParse(amd.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int amdNum))
            {
                string suf = amd.Groups["suf"].Value.Trim().ToUpperInvariant();
                score = amdNum switch
                {
                    >= 9070 => 82,
                    >= 7900 => 82, >= 7800 => 66, >= 7700 => 56, >= 7600 => 44,
                    >= 6900 => 64, >= 6800 => 58, >= 6700 => 46, >= 6600 => 36,
                    _ => 34,
                };
                if (suf == "XTX") score += 10;
                else if (suf == "XT") score += 5;
            }
            else if (Regex.IsMatch(name, @"\bArc\s*B5\d{2}\b", RegexOptions.IgnoreCase))
            {
                score = 48;
            }
            else if (Regex.IsMatch(name, @"\bArc\s*A7\d{2}\b", RegexOptions.IgnoreCase))
            {
                score = 42;
            }
        }

        if (score is null)
        {
            if (gpu.DedicatedMemoryMiB >= 15000) score = 74;
            else if (gpu.DedicatedMemoryMiB >= 11000) score = 58;
            else if (gpu.DedicatedMemoryMiB >= 7500) score = 46;
            else if (gpu.DedicatedMemoryMiB >= 4000) score = 32;
            else return false;
        }

        if (gpu.IsLaptop)
            score *= 0.80;

        balancedFps = Math.Clamp(score.Value, 20, 140);
        return true;
    }

    private static GraphicsVramPressure ComputeVramPressure(double neededGiB, long dedicatedMiB)
    {
        if (dedicatedMiB <= 0)
            return neededGiB >= 11 ? GraphicsVramPressure.High : neededGiB >= 8 ? GraphicsVramPressure.Medium : GraphicsVramPressure.Low;
        double availableGiB = dedicatedMiB / 1024d;
        double ratio = neededGiB / availableGiB;
        return ratio switch
        {
            >= 1.05 => GraphicsVramPressure.Critical,
            >= 0.85 => GraphicsVramPressure.High,
            >= 0.65 => GraphicsVramPressure.Medium,
            _ => GraphicsVramPressure.Low,
        };
    }

    private static int ComputeRecommendedTier(double balancedFps, long dedicatedMiB)
    {
        for (int tier = TierCount - 1; tier >= 0; tier--)
        {
            double fps = balancedFps * TierFpsMultipliers[tier];
            var pressure = ComputeVramPressure(TierVramGiB[tier], dedicatedMiB);
            if (fps >= 46 && pressure <= GraphicsVramPressure.Medium)
                return tier;
        }
        return balancedFps * TierFpsMultipliers[1] >= 35 ? 1 : 0;
    }
}
