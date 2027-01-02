using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal static partial class GameSettingPins
{
    internal static void SetPin(LauncherSettings settings, string repo, PortLaunchProfile profile,
        PortProfileOption option, string? value) =>
        SetPin(settings.SetPortProfileValue, repo, profile, option, value);
}

internal sealed class ExitDiagnosis
{
    internal uint Code { get; init; }
    internal string Title { get; init; } = string.Empty;
    internal string Hint { get; init; } = string.Empty;
    internal bool IsCrash => Code >= 0xc0000000;
}

internal sealed class VictoryLogEvidence
{
    internal string File { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal int RefusedMb { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal int TotalMb { get; init; }
    internal int AvailableMb { get; init; }
}

/// <summary>
/// 端口自己写下的崩溃证据（larp：<c>&lt;数据目录&gt;\&lt;titleId&gt;\crashes.log</c> 与
/// <c>...\temp\game_*.crash.log</c>）。和 victory 家族的日志不在一处，所以单独扫。
/// </summary>
internal sealed class GameCrashEvidence
{
    internal string File { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    /// <summary>例如 <c>0x80000003 at larp-image-*.dll+0x2237178</c>。</summary>
    internal string Exception { get; init; } = string.Empty;
    /// <summary>栈顶帧，例如 <c>larp-image-*.dll+0x2237178</c>。</summary>
    internal string Frame { get; init; } = string.Empty;
}

/// <summary>
/// Launch engine.
/// Builds argv + environment for one deployed port from the launcher settings and
/// the adapter's launch template, then starts it and mirrors its console.
/// Arguments are always a real argv array — never a shell string.
/// </summary>
internal static class LauncherLaunch
{
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex GuardPattern =
        new(@"^([a-zA-Z0-9_]+)\s*(>=|<=|!=|==|>|<)?\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private static readonly string[] PreferredGameExes =
    [
        "game_scarlett_master.exe", "GTA6.exe", "gtavi.exe", "Game.exe", "gta6.exe",
    ];

    /// <summary>Fill {name} in a template; unknown keys become an empty string.</summary>
    internal static string Fill(string template, IReadOnlyDictionary<string, string> context) =>
        Placeholder.Replace(template, match => context.TryGetValue(match.Groups[1].Value, out var value) ? value : string.Empty);

    internal static List<LaunchSetEntry> EnabledSets(IEnumerable<LaunchSetEntry>? sets) =>
        (sets ?? []).Where(entry => entry is not null && entry.Enabled && !string.IsNullOrWhiteSpace(entry.Name))
            .Select(entry => new LaunchSetEntry
            {
                Name = entry.Name.Trim(),
                Value = string.IsNullOrWhiteSpace(entry.Value) ? "1" : entry.Value,
                Enabled = true,
            }).ToList();

    // Preview and execution must agree on protocol restrictions and adapter fallback.
    internal static LaunchPlan? PlanFor(RepositoryVersion? version, LauncherSettings settings,
        InstalledPort installed, LauncherAdapter? adapter, RepositoryCatalog? catalog,
        bool applySidecars, out string error)
    {
        if (LauncherVersionContract.RequiredPrecompileError(version, installed.Repo, installed.Version,
                PrecompileText.FromSettings(settings.Ui.Language)) is { } blocked)
        {
            error = blocked;
            return null;
        }
        error = string.Empty;
        if (version != null)
        {
            var plan = BuildContractLaunchPlan(version, settings, installed, adapter, catalog,
                out error, applySidecars);
            if (plan != null || !version.Requirement.AllowsLegacyFallback)
                return LauncherDarnerLaunch.Finish(installed.Repo, installed.Version, plan);
        }

        if (adapter?.Launch == null || LauncherPortRegistry.IsNerrNative(installed.Repo, installed.Version)
            || LauncherPortRegistry.IsEngineHook(installed.Repo))
            return null;
        var fallback = BuildLaunch(adapter, settings, installed, GameExePath(settings),
            LauncherPrecompile.PortCacheDir(settings, installed.Repo), catalog, applySidecars);
        return LauncherDarnerLaunch.Finish(installed.Repo, installed.Version, fallback);
    }

    internal static string GameExePath(LauncherSettings settings)
    {
        if (settings.GameDir.Length == 0)
            return string.Empty;
        if (settings.GameExe.Length > 0)
        {
            string explicitPath = Path.Combine(settings.GameDir, settings.GameExe.Replace('/', '\\'));
            if (File.Exists(explicitPath))
                return explicitPath;
        }
        string conventional = Path.Combine(settings.GameDir, LauncherScan.GameExeName);
        return File.Exists(conventional) ? conventional : string.Empty;
    }

    /// <summary>展开契约用的路径与设置上下文（复用在主启动、extras 检查与预编译）。</summary>
    internal static VersionContractContext BuildContractContext(InstalledPort installed, LauncherSettings settings,
        RepositoryVersion? version = null)
    {
        var activeParams = settings.EffectiveParamsFor(installed.Repo);
        var globalParams = activeParams.OverrideGameSettings
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["res"] = activeParams.Res,
                ["dlss"] = activeParams.Dlss,
                ["fgType"] = activeParams.FgType,
                ["framegen"] = activeParams.Framegen.ToString(CultureInfo.InvariantCulture),
                ["fps"] = activeParams.Fps.ToString(CultureInfo.InvariantCulture),
                ["raytracing"] = activeParams.RayTracing,
                ["textureQuality"] = activeParams.TextureQuality,
                ["vsync"] = activeParams.VSync,
                ["seriesS"] = activeParams.SeriesS ? "true" : "false",
            }
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string cacheDir = LauncherPrecompile.PortCacheDir(settings, installed.Repo);
        return new VersionContractContext
        {
            Text = PrecompileText.FromSettings(settings.Ui.Language),
            InstallDir = installed.PortDir,
            GameDir = settings.GameDir,
            GameExe = GameExePath(settings),
            CacheDir = cacheDir,
            // 缓存根的选择决定了端口读不读得到索引；启动和预编译必须用同一个，
            // 否则预编译写一处、play 读另一处，等于又分了一次流。
            CacheNote = LauncherPrecompile.DescribeCacheChoice(settings, cacheDir, installed.Repo),
            DataDir = LauncherPaths.DataDir,
            UserCacheDir = LauncherPaths.CacheDir,
            RepoSlug = LauncherPaths.RepoSegment(installed.Repo),
            // 预编译并行数：契约里可以写 {jobs}，0 表示让端口自己决定（展开为空并摘掉 --jobs）。
            Jobs = settings.Precompile.Jobs,
            Mode = settings.Precompile.Mode,
            Overrides = LauncherVersionContract.BuildLaunchOverrides(
                version, settings.LaunchProfileFor(installed.Repo), globalParams),
        };
    }

    /// <summary>按版本契约生成完整的 <see cref="LaunchPlan"/>，同时把当前仓库生效的「启动参数」或专项配置档合并进去。</summary>
    private static LaunchPlan? BuildContractLaunchPlan(RepositoryVersion version, LauncherSettings settings,
        InstalledPort installed, LauncherAdapter? adapter, RepositoryCatalog? catalog, out string error, bool applySidecars = true)
    {
        if (!version.IsLauncherCompatible)
        {
            error = version.LauncherRequirementLabel(settings.Ui.Language);
            return null;
        }
        if (LauncherPortRegistry.IsNerrNative(installed.Repo, installed.Version))
            return LauncherNerrNative.Launch(version, BuildContractContext(installed, settings, version),
                applySidecars, out error);
        if (LauncherEngineHook.IsContract(version) || LauncherPortRegistry.IsEngineHook(installed.Repo))
            return LauncherEngineHook.Launch(version, BuildContractContext(installed, settings, version),
                applySidecars, out error);

        var activeParams = settings.EffectiveParamsFor(installed.Repo);
        var record = catalog?.Find(installed.Repo);
        var portProfile = LauncherPortProfiles.ResolveForRepo(installed.Repo, version, record, installed.PortDir);
        var context = BuildContractContext(installed, settings, version);
        bool isLeonida = IsLeonidaContract(version, installed);
        // 优先级只有一份说明：src/Engine/LauncherLaunchMerge.cs。
        // 有配置档时不再叠加契约预设，否则同一个设置会被推两次，谁最后写谁也不看策略。
        bool applyPresets = LauncherLaunchMerge.AppliesContractPresets(
            portProfile is not null, activeParams.OverrideGameSettings);
        var enabledSets = EnabledSets(activeParams.ExtraSets);
        var extras = new LauncherVersionContract.ContractLaunchExtras
        {
            ApplyPresetSettings = applyPresets,
            Framegen = applyPresets ? activeParams.Framegen : 0,
            SupportsSet = !LauncherDarnerLaunch.NativeOnly(installed.Repo, installed.Version)
                && (adapter?.Launch?.SupportsSet ?? !isLeonida),
            GuiOnly = adapter?.Launch?.GuiOnly ?? false,
            Sets = enabledSets
                .Select(entry => new KeyValuePair<string, string>(entry.Name, entry.Value))
                .ToList(),
            Args = activeParams.ExtraArgs,
            Env = applyPresets && isLeonida ? BuildLeonidaParamEnv(activeParams) : null,
            Note = portProfile is not null
                ? null
                : applyPresets && isLeonida
                    ? "画面参数已通过 LEONIDA_* 环境变量传入（该运行时不使用 --res / --dlss / --set 命令行开关）"
                    : !applyPresets
                        ? "未注入画面与 S/X 模式预设环境变量，由游戏内菜单自由设置（可在「启动参数」中开启覆盖）"
                        : null,
        };
        LaunchPlan? plan = LauncherVersionContract.BuildLaunchPlan(version, context, out error, extras);
        if (plan is null || portProfile is null)
            return plan;

        // 反向保护：契约预设替玩家显式开的 --set 发出去的环境变量，配置档不许覆盖。
        var protectedEnv = LauncherLaunchMerge.ProtectedEnvKeysFor(
            extras.SupportsSet, enabledSets.Select(e => e.Name));
        return LauncherPortProfiles.ApplyToLaunchPlan(
            portProfile,
            plan,
            settings.PortProfileValuesFor(installed.Repo),
            installed.PortDir,
            LauncherPaths.DataDir,
            settings.GameDir,
            CurrentThemeContext(),
            applySidecars,
            protectedEnv,
            LauncherLarpLaunch.Rdna4Enabled(installed.Repo, settings.Launch.Rdna4DisableUpscalerRepos, plan.Exe));
    }

    /// <summary>
    /// 按版本契约生成与正式启动环境对齐的 <see cref="PrecompilePlan"/>：
    /// 自动启动前预编译与设置页手动预编译共用此入口，统一合并端口专项配置档中的环境变量、
    /// 用户附加预编译参数以及 larp 预编译补全，避免预编译与运行期环境变量失配。
    /// </summary>
    internal static PrecompilePlan? BuildContractPrecompilePlan(RepositoryVersion version, LauncherSettings settings,
        InstalledPort installed, LauncherAdapter? adapter, RepositoryCatalog? catalog, out string error,
        IReadOnlyList<GpuAdapter>? detectedGpus = null)
    {
        if (!version.IsLauncherCompatible)
        {
            error = version.LauncherRequirementLabel(settings.Ui.Language);
            return null;
        }
        if (LauncherPortRegistry.IsNerrNative(installed.Repo, installed.Version))
            return LauncherNerrNative.Precompile(version, BuildContractContext(installed, settings, version), out error);
        if (LauncherEngineHook.IsContract(version) || LauncherPortRegistry.IsEngineHook(installed.Repo))
            return LauncherEngineHook.Precompile(version, BuildContractContext(installed, settings, version), out error);

        var activeParams = settings.EffectiveParamsFor(installed.Repo);
        var record = catalog?.Find(installed.Repo);
        var portProfile = LauncherPortProfiles.ResolveForRepo(installed.Repo, version, record, installed.PortDir);
        var context = BuildContractContext(installed, settings, version);
        bool applyPresets = LauncherLaunchMerge.AppliesContractPresets(
            portProfile is not null, activeParams.OverrideGameSettings);

        PrecompilePlan? plan = LauncherVersionContract.BuildPrecompilePlan(version, context, out error, applyPresets);
        if (plan is null)
            return null;

        var protectedEnv = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (version.ShaderCache.Precompile is { } precompileSpec)
        {
            foreach (string key in precompileSpec.Environment.Keys)
            {
                if (key.Length > 0)
                    protectedEnv.Add(key);
            }
        }
        if (version.ShaderCache.EnvironmentVariable.Length > 0)
            protectedEnv.Add(version.ShaderCache.EnvironmentVariable);
        foreach (string key in new[]
        {
            "LARP_CACHE_DIR", "LARP_PIPELINE_CACHE_DIR", "LARP_DATA_DIR", "LARP_GAME_DIR",
            "LARP_PRELOAD", "LARP_PRELOAD_THREADS",
            "SUSPECT_CACHE_DIR", "SUSPECT_PIPELINE_CACHE_DIR", "SUSPECT_DATA_DIR", "SUSPECT_GAME_DIR",
            "SUSPECT_PRELOAD", "SUSPECT_PRELOAD_THREADS", "SUSPECT_NO_MODS",
            "DARNER_CACHE_DIR", "DARNER_HOME", "DARNER_WINDOW_OFFSCREEN",
            "YUKIBARE_CACHE_DIR", "YUKIBARE_HOME", "YUKIBARE_WINDOW_OFFSCREEN",
            "VICTORY_CACHE_DIR", "VICTORY_HOME", "BOGDY_CACHE_DIR", "BOGDY_DATA_DIR",
        })
        {
            protectedEnv.Add(key);
        }

        var enabledSets = EnabledSets(activeParams.ExtraSets);
        bool supportsSet = adapter?.Launch?.SupportsSet ?? !IsLeonidaContract(version, installed);
        var env = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal);
        if (!supportsSet && enabledSets.Count > 0)
        {
            foreach (var entry in enabledSets)
            {
                if (!EnvName.IsMatch(entry.Name) || protectedEnv.Contains(entry.Name))
                    continue;
                env[entry.Name] = entry.Value;
                protectedEnv.Add(entry.Name);
            }
        }

        if (portProfile is not null)
        {
            env = LauncherPortProfiles.ApplyEnvToPrecompile(
                portProfile,
                env,
                settings.PortProfileValuesFor(installed.Repo),
                installed.PortDir,
                LauncherPaths.DataDir,
                settings.GameDir,
                protectedEnv,
                LauncherLarpLaunch.Rdna4Enabled(installed.Repo, settings.Launch.Rdna4DisableUpscalerRepos, plan.Exe));
        }

        if (env.ContainsKey("SUSPECT_PRELOAD"))
        {
            env.Remove("SUSPECT_PIPELINE_DEMAND_ONLY");
            if (settings.Precompile.Jobs > 0 && !env.ContainsKey("SUSPECT_PRELOAD_THREADS"))
                env["SUSPECT_PRELOAD_THREADS"] = settings.Precompile.Jobs.ToString(CultureInfo.InvariantCulture);
        }

        var args = new List<string>(plan.Args);
        foreach (string extra in settings.Precompile.ExtraArgs)
        {
            string filled = LauncherVersionContract.Expand(extra, context);
            if (filled.Length > 0)
                args.Add(filled);
        }

        plan = new PrecompilePlan
        {
            Exe = plan.Exe,
            Args = args,
            Env = env,
            Workdir = plan.Workdir,
            CacheDir = plan.CacheDir,
            Notes = plan.Notes,
            RequireBeforeLaunch = plan.RequireBeforeLaunch,
        };

        if (LauncherLarpLaunch.IsPackage(plan.Exe) || LauncherLarpLaunch.IsVodkaPackage(plan.Exe))
        {
            var gpus = detectedGpus ?? LauncherGpuInventory.Detect();
            var larpGpu = LauncherLarpLaunch.SelectGpu(gpus);
            plan = LauncherLarpLaunch.PreparePrecompile(plan, larpGpu, context.GameExe,
                LauncherPaths.DataDir, settings.Precompile.Jobs);
        }

        return plan;
    }

    private static PortThemeContext CurrentThemeContext()
    {
        try
        {
            var appearance = LauncherAppearanceFile.Load();
            bool dark = appearance.Theme switch
            {
                AppearanceTheme.Light => false,
                AppearanceTheme.Dark => true,
                _ => ReadSystemUsesDarkTheme(),
            };
            string accentId = appearance.EffectiveLauncherAccentId ?? string.Empty;
            string accentHex = LauncherPalette.TryGetLauncherAccentColor(accentId, out var color)
                ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : string.Empty;
            return new PortThemeContext(dark, accentId, accentHex);
        }
        catch
        {
            return new PortThemeContext(true, string.Empty, string.Empty);
        }
    }

    private static bool ReadSystemUsesDarkTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int appsLight)
                return appsLight == 0;
        }
        catch
        {
        }
        return true;
    }

    /// <summary>将画面参数与附加参数打包为本地自定义仓库可消费的透传结构。</summary>
    internal static LauncherLocalRepository.LocalLaunchPassThrough BuildLocalPassThrough(LaunchParamsSettings parameters) => new()
    {
        Res = parameters.Res,
        Dlss = parameters.Dlss,
        FgType = parameters.FgType,
        Framegen = parameters.Framegen,
        Fps = parameters.Fps,
        RayTracing = parameters.RayTracing,
        TextureQuality = parameters.TextureQuality,
        VSync = parameters.VSync,
        SeriesS = parameters.SeriesS,
        ExtraSets = EnabledSets(parameters.ExtraSets)
            .Select(entry => new KeyValuePair<string, string>(entry.Name, entry.Value))
            .ToList(),
        ExtraArgs = [.. parameters.ExtraArgs],
    };

    private static bool IsLeonidaContract(RepositoryVersion version, InstalledPort installed)
    {
        string target = version.Launch.Executable.Length > 0
            ? version.Launch.Executable
            : version.Executable?.EntryPoint ?? installed.Exe;
        int slash = target.LastIndexOfAny(['/', '\\']);
        string fileName = slash >= 0 ? target[(slash + 1)..] : target;
        return string.Equals(fileName, "leonida.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把设置里的通用画面参数映射到 <c>leonida.exe</c>（ProjectLeonida/mandy）实际读取的 <c>LEONIDA_*</c> 环境变量。
    /// 不覆盖 <c>version.json</c> 已声明的键（如 <c>LEONIDA_HOME</c>），用户自定义的额外参数仍可在之后覆盖。
    /// </summary>
    internal static Dictionary<string, string> BuildLeonidaParamEnv(LaunchParamsSettings parameters)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        string res = (parameters.Res ?? string.Empty).Trim().ToLowerInvariant();
        string output = LauncherLaunchMerge.LeonidaOutput(res);
        if (output.Length > 0)
            env["LEONIDA_OUTPUT"] = output;

        string dlss = (parameters.Dlss ?? string.Empty).Trim().ToLowerInvariant();
        string renderScale = LauncherLaunchMerge.LeonidaRenderScale(dlss, res);
        if (renderScale.Length > 0)
        {
            if (!string.Equals(dlss, "off", StringComparison.OrdinalIgnoreCase))
                env["LEONIDA_UPSCALE"] = "dlss";
            env["LEONIDA_RENDER_SCALE"] = renderScale;
        }

        if (parameters.Framegen > 0)
        {
            bool wantsFsr = parameters.FgType is "fsr" or "fsr4";
            if (wantsFsr)
                env["LEONIDA_FSR_FRAMEGEN"] = "1";
            else
                env["LEONIDA_FRAME_GEN"] = Math.Clamp(parameters.Framegen, 2, 6).ToString(CultureInfo.InvariantCulture);
        }

        env["LEONIDA_FPS_CAP"] = LauncherLaunchMerge.LeonidaFpsCap(parameters.Fps);

        if (LauncherLaunchMerge.LeonidaRayTracingEnabled(parameters.RayTracing))
            env["LEONIDA_HW_RT"] = "1";

        if (LauncherLaunchMerge.LeonidaTearing(parameters.VSync) is { } tearing)
            env["LEONIDA_TEARING"] = tearing;

        return env;
    }

    /// <summary>
    /// 同步 <c>darner-settings.txt</c> / <c>victory-settings.txt</c> / <c>leonida-settings.txt</c> 中
    /// 与「设置 → 启动参数」对应的键（仅当文件存在且包含该键时覆写），避免游戏内 F1 旧配置覆盖本次启动参。
    /// </summary>
    internal static IReadOnlyList<string> SyncRuntimeMenuSettings(LaunchPlan plan, LaunchParamsSettings parameters,
        string defaultDataDir)
    {
        string exeName = Path.GetFileName(plan.Exe);
        string stem = exeName.ToLowerInvariant() switch
        {
            "darner.exe" => "darner",
            "victory.exe" => "victory",
            "leonida.exe" => "leonida",
            _ => string.Empty,
        };
        if (stem.Length == 0)
            return [];

        string prefix = stem.ToUpperInvariant();
        string menuFile = plan.Env.TryGetValue($"{prefix}_MENU_FILE", out string? customPath) && customPath.Length > 0
            ? customPath
            : Path.Combine(
                plan.Env.TryGetValue($"{prefix}_HOME", out string? homeDir) && homeDir.Length > 0 ? homeDir : defaultDataDir,
                $"{stem}-settings.txt");

        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        if (stem == "leonida")
        {
            foreach ((string key, string value) in plan.Env)
            {
                if (key.StartsWith("LEONIDA_", StringComparison.Ordinal)
                    && key is not ("LEONIDA_HOME" or "LEONIDA_DATA_DIR" or "LEONIDA_CACHE_DIR" or "LEONIDA_GAME_DIR" or "LEONIDA_MENU_FILE"))
                {
                    updates[key] = value;
                }
            }
            updates["LEONIDA_MENU_CONSOLE"] = parameters.SeriesS ? "series-s" : "series-x";
        }
        else
        {
            updates[$"{prefix}_MENU_RES"] = parameters.Res;
            updates[$"{prefix}_MENU_DLSS"] = parameters.Dlss;
            updates[$"{prefix}_MENU_FG_TYPE"] = parameters.FgType;
            updates[$"{prefix}_MENU_FRAMEGEN"] = parameters.Framegen > 0
                ? parameters.Framegen.ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            updates[$"{prefix}_MENU_FPS"] = parameters.Fps.ToString(CultureInfo.InvariantCulture);
            updates[$"{prefix}_MENU_CONSOLE"] = parameters.SeriesS ? "series-s" : "series-x";
            if (parameters.SeriesS)
            {
                // Darner 在 Series S 模式下会按 {PREFIX}_MENU_S_RES（720/626/540/360）反推覆盖 DLSS 档位，必须同步。
                updates[$"{prefix}_MENU_S_RES"] = parameters.Dlss.ToLowerInvariant() switch
                {
                    "ultraperformance" => "360",
                    "performance" => "540",
                    "balanced" => "626",
                    _ => "720",
                };
            }
            updates[$"{prefix}_MENU_RT"] = parameters.RayTracing.ToLowerInvariant() switch
            {
                "high" or "ultra" => "hardware",
                "low" or "medium" => "software",
                _ => "off",
            };
        }

        return LauncherVersionContract.SyncMenuSettingsFile(menuFile, updates);
    }

    /// <summary>Evaluate a conditional guard such as "framegen&gt;0" or "seriesS".</summary>
    internal static bool GuardHolds(string? expression, IReadOnlyDictionary<string, string> context)
    {
        string text = (expression ?? string.Empty).Trim();
        if (text.Length == 0)
            return true;

        var match = GuardPattern.Match(text);
        if (!match.Success)
            return false;

        string key = match.Groups[1].Value;
        string op = match.Groups[2].Value;
        string right = match.Groups[3].Value.Trim();
        context.TryGetValue(key, out var left);
        left ??= string.Empty;

        if (op.Length == 0)
            return left.Length > 0 && left != "0" && !string.Equals(left, "false", StringComparison.OrdinalIgnoreCase);

        static double? Number(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;

        double? leftNumber = Number(left);
        double? rightNumber = Number(right);
        return op switch
        {
            ">" => leftNumber is not null && rightNumber is not null && leftNumber > rightNumber,
            "<" => leftNumber is not null && rightNumber is not null && leftNumber < rightNumber,
            ">=" => leftNumber is not null && rightNumber is not null && leftNumber >= rightNumber,
            "<=" => leftNumber is not null && rightNumber is not null && leftNumber <= rightNumber,
            "==" => string.Equals(left, right, StringComparison.Ordinal),
            "!=" => !string.Equals(left, right, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>
    /// Flatten a template into argv strings.
    /// Items may be a literal, <c>{when, args}</c>, or <c>{arg, value}</c>.
    /// </summary>
    internal static List<string> ExpandTemplate(IEnumerable<LaunchTemplateItem>? template,
        IReadOnlyDictionary<string, string> context)
    {
        var output = new List<string>();
        void Push(LaunchTemplateItem item)
        {
            if (item.Literal is not null)
            {
                string filled = Fill(item.Literal, context);
                if (filled.Length > 0)
                    output.Add(filled);
                return;
            }
            if (item.When is not null && !GuardHolds(item.When, context))
                return;
            if (item.Args is not null)
            {
                foreach (var nested in item.Args)
                    Push(nested);
                return;
            }
            if (item.Arg is not null)
            {
                string flag = Fill(item.Arg, context);
                if (flag.Length == 0)
                    return;
                output.Add(flag);
                if (item.Value is not null)
                {
                    string value = Fill(item.Value, context);
                    if (value.Length > 0)
                        output.Add(value);
                }
            }
        }

        foreach (var item in template ?? [])
            Push(item);
        return output;
    }

    /// <summary>Parameter map for one port; adapter params sit on top of the global settings.</summary>
    internal static Dictionary<string, string> BuildContext(LauncherAdapter adapter, LauncherSettings settings,
        InstalledPort? installed, string gameExe, string cacheDir)
    {
        var parameters = settings.EffectiveParamsFor(installed?.Repo ?? adapter.Repo);
        var precompile = settings.Precompile;
        string dlss = parameters.Dlss;
        int framegen = parameters.Framegen;
        string fgType = parameters.FgType;
        int fps = parameters.Fps;

        // leonida has no ultra-performance tier, so fold the shared value onto its set.
        string dlssLeonida = dlss == "ultraperformance" ? "performance" : dlss;
        bool wantsFsr = fgType is "fsr" or "fsr4";
        // leonida reports one output size to the title; both presets land on the same swap-chain size.
        string resLeonida = parameters.Res == "4k" ? "3840x2160" : "2560x1440";

        string gameDir = settings.GameDir.Length > 0
            ? settings.GameDir
            : gameExe.Length > 0 ? Path.GetDirectoryName(gameExe) ?? string.Empty : string.Empty;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gameExe"] = gameExe,
            ["gameDir"] = gameDir,
            ["portDir"] = installed?.PortDir ?? string.Empty,
            ["portExe"] = installed is null ? string.Empty : Path.Combine(installed.PortDir, installed.Exe),
            ["cacheDir"] = cacheDir,
            ["dataDir"] = LauncherPaths.DataDir,
            ["repo"] = adapter.Repo,
            ["res"] = parameters.Res,
            ["resLeonida"] = resLeonida,
            ["dlss"] = dlss,
            ["dlssLeonida"] = dlssLeonida,
            ["framegen"] = framegen.ToString(CultureInfo.InvariantCulture),
            ["framegenOn"] = framegen > 0 && !wantsFsr ? "1" : "0",
            ["fsrFramegenOn"] = framegen > 0 && wantsFsr ? "1" : "0",
            ["fgType"] = fgType,
            ["fps"] = fps.ToString(CultureInfo.InvariantCulture),
            ["fpsIntervalUs"] = fps > 0 ? ((int)Math.Round(1_000_000.0 / fps)).ToString(CultureInfo.InvariantCulture) : "0",
            ["raytracing"] = parameters.RayTracing,
            ["raytracingOn"] = parameters.RayTracing == "off" ? "0" : "1",
            ["textureQuality"] = parameters.TextureQuality,
            ["vsync"] = parameters.VSync,
            ["vsyncOn"] = parameters.VSync == "off" ? "0" : "1",
            ["seriesS"] = parameters.SeriesS ? "1" : "0",
            ["jobs"] = precompile.Jobs.ToString(CultureInfo.InvariantCulture),
            ["mode"] = precompile.Mode,
        };
    }

    /// <summary>Build the final argv (without the program itself), environment and notes.</summary>
    /// <summary>
    /// Bring the stored launch parameters in line with what the selected port actually
    /// accepts. Settings are shared across every port, so a value that is valid for one
    /// adapter (for example res "1080" for a port with a plain 1080p preset) can be
    /// rejected outright by another (victory.exe only takes 1440, 1080to1440 or 4k and
    /// exits with code 2 on anything else, which looks like "the game will not start").
    /// Returns the values that had to be replaced, so the caller can say so.
    /// </summary>
    internal static List<string> ReconcileParams(LauncherAdapter adapter, LaunchParamsSettings parameters)
    {
        var replaced = new List<string>();
        foreach (var spec in adapter.Params)
        {
            if (spec.Key.Length == 0)
                continue;
            string current = ParamValue(parameters, spec.Key);
            if (current.Length == 0)
                continue;

            string? corrected = null;
            if (spec.Type == "select" && spec.Options.Count > 0)
            {
                if (!spec.Options.Contains(current, StringComparer.Ordinal))
                {
                    string fallback = ReadDefault(spec);
                    corrected = spec.Options.Contains(fallback, StringComparer.Ordinal) ? fallback : spec.Options[0];
                }
            }
            else if (spec.Type is "number" or "bool")
            {
                // Numeric range declarations live in min/max; clamp rather than reject
                // so the port always starts.
                if (double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                {
                    double clamped = number;
                    if (spec.Min is { } lo && clamped < lo) clamped = lo;
                    if (spec.Max is { } hi && clamped > hi) clamped = hi;
                    if (Math.Abs(clamped - number) > double.Epsilon)
                        corrected = clamped.ToString("0.###", CultureInfo.InvariantCulture);
                }
            }

            if (corrected is null || corrected == current)
                continue;
            if (SetParamValue(parameters, spec.Key, corrected))
            {
                string label = spec.Label.Length > 0 ? spec.Label : spec.Key;
                replaced.Add($"{label}: {current} → {corrected}");
            }
        }
        return replaced;
    }

    private static string ParamValue(LaunchParamsSettings p, string key) => key switch
    {
        "res" => p.Res,
        "dlss" => p.Dlss,
        "fgType" => p.FgType,
        "framegen" => p.Framegen.ToString(CultureInfo.InvariantCulture),
        "fps" => p.Fps.ToString(CultureInfo.InvariantCulture),
        "raytracing" => p.RayTracing,
        "textureQuality" => p.TextureQuality,
        "vsync" => p.VSync,
        "seriesS" => p.SeriesS ? "true" : "false",
        _ => string.Empty,
    };

    private static bool SetParamValue(LaunchParamsSettings p, string key, string value)
    {
        switch (key)
        {
            case "res": p.Res = value; return true;
            case "dlss": p.Dlss = value; return true;
            case "fgType": p.FgType = value; return true;
            case "framegen":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fg)) return false;
                p.Framegen = fg; return true;
            case "fps":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps)) return false;
                p.Fps = fps; return true;
            case "raytracing": p.RayTracing = value; return true;
            case "textureQuality": p.TextureQuality = value; return true;
            case "vsync": p.VSync = value; return true;
            case "seriesS":
                p.SeriesS = value == "true"; return true;
            default:
                return false;
        }
    }

    private static string ReadDefault(AdapterParam spec)
    {
        if (spec.Default is JsonValue value && value.TryGetValue(out string? text) && text is not null)
            return text;
        return string.Empty;
    }

    private static LaunchPlan? BuildLaunch(LauncherAdapter adapter, LauncherSettings settings, InstalledPort installed,
        string gameExe, string cacheDir, RepositoryCatalog? catalog, bool applySidecars = true)
    {
        var launch = adapter.Launch ?? throw new InvalidOperationException("该仓库没有启动配置");
        var context = BuildContext(adapter, settings, installed, gameExe, cacheDir);

        // 适配清单那条路同样会踩 P0-3：模板里写了 {gameExe}、游戏程序却没登记时，命令行上会少一整项
        // （victory 就变成光秃秃的 `play`），端口只能以 exit 2 收场。和契约那条路一样，不发启动。
        // 契约那条路已经把同一句话交给调用方显示；这里没有 out 参数可回，所以直接落日志。
        string missing = DescribeMissingGamePath(launch, context);
        if (missing.Length > 0)
        {
            // 设置页的预览每次刷新都会走到这里，同一句话只记一次，别把日志刷满。
            if (!string.Equals(Volatile.Read(ref _missingGamePathNote), missing, StringComparison.Ordinal))
            {
                Volatile.Write(ref _missingGamePathNote, missing);
                LauncherLog.Write("launch", "没有启动：" + missing);
            }
            return null;
        }

        var args = new List<string>();
        args.AddRange(ExpandTemplate(launch.ArgsTemplate, context));
        args.AddRange(ExpandTemplate(launch.AlwaysArgs, context));

        var activeParams = settings.EffectiveParamsFor(installed.Repo);
        var sets = EnabledSets(activeParams.ExtraSets);
        bool supportsSet = launch.SupportsSet && !LauncherDarnerLaunch.NativeOnly(installed.Repo, installed.Version);
        if (!launch.GuiOnly)
        {
            if (supportsSet && sets.Count > 0)
            {
                foreach (var entry in sets)
                {
                    args.Add("--set");
                    args.Add($"{entry.Name}={entry.Value}");
                }
            }
            foreach (string extra in activeParams.ExtraArgs)
            {
                string filled = Fill(extra, context);
                if (filled.Length > 0)
                    args.Add(filled);
            }
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in adapter.Env)
            env[key] = Fill(value, context);
        foreach (var (key, value) in launch.Env)
            env[key] = Fill(value, context);
        if (activeParams.OverrideGameSettings)
        {
            foreach (var (key, template) in launch.EnvParams)
            {
                string value = Fill(template, context);
                if (value.Length > 0)
                    env[key] = value;
            }
        }
        if (cacheDir.Length > 0)
        {
            foreach (string key in launch.CacheEnvKeys)
                env[key] = cacheDir;
        }

        var notes = new List<string>();
        if (!supportsSet && sets.Count > 0)
        {
            // A port without --set still reads plain environment variables; hand
            // the switches over there instead of dropping them silently.
            var applied = new List<string>();
            foreach (var entry in sets)
            {
                string name = entry.Name.Trim();
                if (!EnvName.IsMatch(name))
                    continue;
                env[name] = entry.Value;
                applied.Add(name);
            }
            notes.Add(applied.Count > 0
                ? $"该仓库不支持 --set 开关，已改为环境变量传入：{string.Join("、", applied)}"
                : "该仓库不支持 --set 开关，额外的参数已忽略");
        }

        string exe = ResolvePortExe(adapter, installed);
        var plan = new LaunchPlan
        {
            Exe = exe,
            Args = args,
            Env = env,
            Context = context,
            Notes = notes,
            Workdir = exe.Length > 0 ? Path.GetDirectoryName(exe) ?? installed.PortDir : installed.PortDir,
        };

        var portProfile = LauncherPortProfiles.ResolveForRepo(
            installed.Repo,
            record: catalog?.Find(installed.Repo),
            portDir: installed.PortDir);
        if (portProfile is null)
            return plan;

        var protectedEnv = !supportsSet && sets.Count > 0
            ? new HashSet<string>(sets.Select(e => e.Name), StringComparer.OrdinalIgnoreCase)
            : null;
        return LauncherPortProfiles.ApplyToLaunchPlan(
            portProfile,
            plan,
            settings.PortProfileValuesFor(installed.Repo),
            installed.PortDir,
            LauncherPaths.DataDir,
            settings.GameDir,
            CurrentThemeContext(),
            applySidecars,
            protectedEnv,
            LauncherLarpLaunch.Rdna4Enabled(installed.Repo, settings.Launch.Rdna4DisableUpscalerRepos, plan.Exe));
    }

    /// <summary>上一次因为"游戏路径占位符展开为空"落过的那句日志（同一条只写一次，预览刷新不会刷屏）。</summary>
    private static string? _missingGamePathNote;

    /// <summary>
    /// 适配清单的参数模板里写了游戏路径占位符、展开后却是空串吗？是的话返回一句人话。
    /// 只认 <c>{gameExe}</c> / <c>{gameDir}</c>：别的占位符在适配清单里都有兜底取值，不会变空。
    /// </summary>
    private static string DescribeMissingGamePath(AdapterLaunch launch,
        IReadOnlyDictionary<string, string> context)
    {
        foreach (string name in new[] { "gameExe", "gameDir" })
        {
            bool expanded = context.TryGetValue(name, out string? value) && value.Length > 0;
            if (expanded)
                continue;
            if (!TemplateMentions(launch.ArgsTemplate, name) && !TemplateMentions(launch.AlwaysArgs, name))
                continue;
            return LauncherVersionContract.GamePathVariableMessage(name)
                   + $"（占位符 {{{name}}}，出现在适配清单的启动参数里）";
        }
        return string.Empty;
    }

    /// <summary>
    /// Which program to run for an installed port.
    /// The adapter is the authority; the install record is the fallback so a
    /// manifest pointing at a file this release no longer ships still starts.
    /// </summary>
    internal static string ResolvePortExe(LauncherAdapter adapter, InstalledPort? installed)
    {
        string declaredRelative = adapter.Launch?.Exe ?? string.Empty;
        if (installed is null || installed.PortDir.Length == 0)
            return string.Empty;

        if (declaredRelative.Length > 0 &&
            LauncherPaths.TryResolveFileInside(installed.PortDir, declaredRelative, out string declared))
            return declared;

        return LauncherPaths.TryResolveFileInside(installed.PortDir, installed.Exe, out string recorded)
            ? recorded
            : string.Empty;
    }

    /// <summary>Locate the game's main executable.</summary>
    internal static string FindGameExe(string gameDir, string explicitPath = "")
    {
        if (explicitPath.Length > 0 && File.Exists(explicitPath))
            return explicitPath;
        if (gameDir.Length == 0 || !Directory.Exists(gameDir))
            return string.Empty;

        foreach (string name in PreferredGameExes)
        {
            string full = Path.Combine(gameDir, name);
            if (File.Exists(full))
                return full;
        }

        double Score(string name)
        {
            double score = 0;
            if (Regex.IsMatch(name, "scarlett|gta|americas|leonida", RegexOptions.IgnoreCase)) score += 30;
            if (Regex.IsMatch(name, "launcher|setup|crash|unins|vc_?redist|dxsetup|helper|service|test|bench",
                    RegexOptions.IgnoreCase)) score -= 40;
            return score;
        }

        var found = new List<(string Name, double Score)>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(gameDir, "*.exe"))
            {
                long size = 0;
                try { size = new FileInfo(file).Length; }
                catch (IOException) { }
                found.Add((file, Score(Path.GetFileName(file)) + Math.Log10(Math.Max(1, size)) * 2));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        return found.Count == 0 ? string.Empty : found.OrderByDescending(item => item.Score).First().Name;
    }

    // ─────────────────────────────────────────────── exit diagnosis ──
    private static readonly Dictionary<uint, (string Title, string Hint)> ExitText = new()
    {
        [0x887A0005] = ("DXGI_ERROR_DEVICE_REMOVED", "图形设备已失效。是否为显存不足需要结合本次运行日志判断。"),
        [0x887A0006] = ("DXGI_ERROR_DEVICE_HUNG", "图形设备在执行命令时停止响应。"),
        [0x887A0004] = ("DXGI_ERROR_UNSUPPORTED", string.Empty),
        [0x887A0007] = ("DXGI_ERROR_DEVICE_RESET", "图形设备被重置。"),
        [0x887A0020] = ("DXGI_ERROR_DRIVER_INTERNAL_ERROR", "显卡驱动报告内部状态异常并要求终止应用，通常与端口着色器/管线翻译或特定驱动版本兼容性有关。"),
        [0x80000003] = ("EXCEPTION_BREAKPOINT（0x80000003）", "游戏或运行时主动触发断点：常见于游戏调用了运行时未实现的接口（例如 larp 的 --unimplemented trap），或内存申请失败后自行中断；若在系统初始化（System Init）阶段立刻崩，且端口日志里是「0 title, N missing」，则是随附标题 DLL 没有和游戏程序放在一起"),
        [0xC0000005] = ("EXCEPTION_ACCESS_VIOLATION（0xC0000005）", "访问冲突，多为驱动或运行时读写非法地址"),
        [0xC00000FD] = ("STACK_OVERFLOW（0xC00000FD）", "栈溢出"),
        [0xC0000409] = ("FAST_FAIL（0xC0000409）", "进程被 abort() / __fastfail 终止：安全 Cookie 被改写，或 C/C++ 运行时判定无法继续；若端口日志里出现「页面文件太小 / os error 1455 / commit headroom」，就是系统提交内存（RAM + 页面文件）耗尽，先把页面文件调大再试"),
        [0xC0000094] = ("EXCEPTION_INT_DIVIDE_BY_ZERO（0xC0000094）", "整数除零"),
        [0xC0000135] = ("STATUS_DLL_NOT_FOUND（0xC0000135）", "缺少依赖 DLL：游戏镜像引用的某个 DLL 端口没有提供 shim（常见于尚不支持的商业游戏）；若是端口或预编译程序自己缺运行库（VC++ / MinGW，例如 libstdc++-6.dll），补装该版本的可选文件即可"),
        [0xC000007B] = ("STATUS_INVALID_IMAGE_FORMAT（0xC000007B）", "无效映像：多半是 32/64 位不匹配或缺 DLL（常见于缺 VC++ / MinGW 运行库）；请确认端口与它依赖的 DLL 位数一致，或补装该版本的可选文件"),
        [0xC0000139] = ("STATUS_ENTRYPOINT_NOT_FOUND（0xC0000139）", "DLL 入口点不匹配"),
        [0xC0000142] = ("STATUS_DLL_INIT_FAILED（0xC0000142）", "DLL 初始化失败"),
    };

    internal static ExitDiagnosis DescribeExitCode(int exitCode)
    {
        uint code = unchecked((uint)exitCode);
        if (ExitText.TryGetValue(code, out var known))
            return new ExitDiagnosis { Code = code, Title = known.Title, Hint = known.Hint };
        if (code >= 0xc0000000)
            return new ExitDiagnosis { Code = code, Title = $"0x{code:X}", Hint = "系统异常退出码" };
        return new ExitDiagnosis { Code = code, Title = $"代码 {code}", Hint = string.Empty };
    }

    /// <summary>
    /// Look for the newest victory-family log and pull the failed allocation out
    /// of it, which turns "代码 2147483651" into an explanation.
    /// </summary>
    internal static VictoryLogEvidence? ScanVictoryLog(DateTime since, string? baseDir = null)
    {
        string root = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "victory", "logs");
        if (!Directory.Exists(root))
            return null;

        List<(string Full, string Name, DateTime Modified)> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.log")
                .Select(file =>
                {
                    // 调用方传的是本地时间（DateTime.Now），比较必须用本地时间戳；
                    // 用 GetLastWriteTimeUtc 会差一个时区偏移，证据永远筛不到。
                    try { return (file, Path.GetFileName(file), File.GetLastWriteTime(file)); }
                    catch (IOException) { return (file, Path.GetFileName(file), DateTime.MinValue); }
                })
                .Where(item => item.Item3 >= since.AddSeconds(-5))
                .OrderByDescending(item => item.Item3)
                .Take(3)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var file in files)
        {
            string text;
            try
            {
                using var stream = new FileStream(file.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long start = Math.Max(0, stream.Length - 512 * 1024);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                text = reader.ReadToEnd();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var refused = Regex.Match(text, @"XMemVirtualAlloc refused size=(\d+)[^\n]*?error=([^\n(]+)");
            var available = Regex.Match(text, @"total_mb=(\d+) available_mb=(\d+)");
            if (!refused.Success && !available.Success)
                continue;

            return new VictoryLogEvidence
            {
                File = file.Full,
                Name = file.Name,
                RefusedMb = refused.Success && long.TryParse(refused.Groups[1].Value, out long size)
                    ? (int)Math.Round(size / (1024.0 * 1024.0))
                    : 0,
                Error = refused.Success ? refused.Groups[2].Value.Trim() : string.Empty,
                TotalMb = available.Success && int.TryParse(available.Groups[1].Value, out int total) ? total : 0,
                AvailableMb = available.Success && int.TryParse(available.Groups[2].Value, out int free) ? free : 0,
            };
        }
        return null;
    }

    /// <summary>
    /// 找端口自己写的崩溃日志。victory 家族把日志放在自己的目录里（<see cref="ScanVictoryLog"/>），
    /// 而 larp 这类端口把 <c>crashes.log</c> 和 <c>temp\game_*.crash.log</c> 写在
    /// <c>&lt;*_DATA_DIR&gt;\&lt;titleId&gt;\</c> 下面。退出后读一次，把「哪一行、哪个模块」
    /// 一起带进对话框，免得只剩一句对退出码的猜测。
    /// </summary>
    internal static GameCrashEvidence? ScanGameCrashLog(LaunchPlan? plan, DateTime since)
    {
        string root = GameDataDir(plan);
        if (root.Length == 0 || !Directory.Exists(root))
            return null;

        List<(string Full, string Name, DateTime Modified)> candidates;
        try
        {
            candidates = [];
            if (plan is not null
                && plan.Env.TryGetValue(LauncherEngineHook.HomeEnvVar, out string? ehHome)
                && !string.IsNullOrWhiteSpace(ehHome))
            {
                string ehCrashes = Path.Combine(ehHome, "logs", "crashes.log");
                if (File.Exists(ehCrashes))
                    candidates.Add((ehCrashes, Path.GetFileName(ehCrashes), File.GetLastWriteTime(ehCrashes)));
            }
            foreach (string titleDir in Directory.EnumerateDirectories(root))
            {
                string crashes = Path.Combine(titleDir, "crashes.log");
                if (File.Exists(crashes))
                    candidates.Add((crashes, Path.GetFileName(crashes), File.GetLastWriteTime(crashes)));

                string temp = Path.Combine(titleDir, "temp");
                if (!Directory.Exists(temp))
                    continue;
                foreach (string file in Directory.EnumerateFiles(temp, "game_*.crash.log"))
                    candidates.Add((file, Path.GetFileName(file), File.GetLastWriteTime(file)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // 优先 crashes.log：它才有完整栈；game_*.crash.log 只是状态快照。
        var newest = candidates
            .Where(item => item.Modified >= since.AddSeconds(-5))
            .OrderBy(item => Path.GetFileName(item.Full) == "crashes.log" ? 0 : 1)
            .ThenByDescending(item => item.Modified)
            .FirstOrDefault();
        if (string.IsNullOrEmpty(newest.Full))
            return null;

        string text;
        try
        {
            using var stream = new FileStream(newest.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, stream.Length - 256 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var (exception, frame) = LauncherPortLog.ParseGameCrashEvidence(text, since);
        return new GameCrashEvidence
        {
            File = newest.Full,
            Name = newest.Name,
            Exception = exception,
            Frame = frame,
        };
    }

    /// <summary>端口的数据目录：优先取自启动环境里的 <c>*_DATA_DIR</c>，否则用启动器数据目录。</summary>
    private static string GameDataDir(LaunchPlan? plan)
    {
        if (plan is not null)
        {
            foreach ((string key, string value) in plan.Env)
            {
                if (value.Length > 0 && key.EndsWith("_DATA_DIR", StringComparison.Ordinal))
                    return value;
            }
        }
        return LauncherPaths.DataDir;
    }

    /// <summary>Does this adapter understand the Series S switch?</summary>
    internal static bool SupportsSeriesS(LauncherAdapter adapter)
    {
        var launch = adapter.Launch;
        if (launch is null)
            return false;
        if (launch.SeriesArgs.Count > 0)
            return true;
        return TemplateMentions(launch.ArgsTemplate, "seriesS") || TemplateMentions(launch.AlwaysArgs, "seriesS");
    }

    private static bool TemplateMentions(IEnumerable<LaunchTemplateItem> items, string key)
    {
        foreach (var item in items)
        {
            if (item.Literal is not null && item.Literal.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.When is not null && item.When.Contains(key, StringComparison.Ordinal))
                return true;
            if (item.Arg is not null && item.Arg.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.Value is not null && item.Value.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.Args is not null && TemplateMentions(item.Args, key))
                return true;
        }
        return false;
    }

    internal static List<string> SeriesArgs(LauncherAdapter adapter)
    {
        var explicitArgs = adapter.Launch?.SeriesArgs ?? [];
        return explicitArgs.Count > 0 ? explicitArgs.Select(arg => arg).ToList() : ["--series-s"];
    }

    /// <summary>Already on the Series S profile? Handles both --series-s and --console series-s.</summary>
    internal static bool HasSeriesS(IReadOnlyList<string> args, LauncherAdapter adapter)
    {
        if (args.Any(arg => arg is "--series-s" or "-s"))
            return true;
        for (int index = 0; index < args.Count - 1; index += 1)
        {
            if (args[index] == "--console" &&
                Regex.IsMatch(args[index + 1], "^series-?s$", RegexOptions.IgnoreCase))
                return true;
        }
        var seriesArgs = SeriesArgs(adapter);
        return adapter.Launch?.SeriesArgs.Count > 0 && args.Count > 0 && seriesArgs.All(args.Contains);
    }

    /// <summary>Add the Series S profile flags, before "--" when the argv has one.</summary>
    internal static List<string> WithSeriesS(IReadOnlyList<string> args, LauncherAdapter adapter)
    {
        var output = new List<string>(args);
        if (HasSeriesS(output, adapter))
            return output;

        var extra = SeriesArgs(adapter);
        int separator = output.IndexOf("--");
        if (separator >= 0)
            output.InsertRange(separator, extra);
        else
            output.AddRange(extra);
        return output;
    }

    internal static string DescribeArgv(IEnumerable<string> args)
    {
        var list = args.ToList();
        return list.Count == 0 ? "（无）" : string.Join(' ', list.Select(Quote));
    }

    /// <summary>检查当前选中已装仓库版本里某条可选组件（如 dlss / fsr）的就绪状态。</summary>
    internal static RepositoryExtras.ExtraReadiness SelectedExtraReadiness(LauncherSettings settings, RepositoryCatalog? catalog, string extraId)
    {
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length == 0 || repo == LauncherLocalRepository.Id)
            return RepositoryExtras.ExtraReadiness.NotApplicable;
        InstalledPort? installed = settings.FindInstalled(repo);
        if (installed is null)
            return RepositoryExtras.ExtraReadiness.NotApplicable;
        RepositoryRecord? record = catalog?.Find(repo);
        RepositoryVersion? version = record?.Versions.FirstOrDefault(
            item => string.Equals(item.Name, installed.Version, StringComparison.OrdinalIgnoreCase));
        if (version is null)
            return RepositoryExtras.ExtraReadiness.NotApplicable;
        return RepositoryExtras.CheckExtraReadiness(version, BuildContractContext(installed, settings, version),
            settings.LaunchProfileFor(repo), extraId);
    }

    /// <summary>帧生成方式对应的可选组件 id；未匹配时返回 null。</summary>
    internal static string? ExtraIdForFramegenType(string? fgType) =>
        LauncherLaunchMerge.ExtraIdForFramegenType(fgType);

    /// <summary>合并显卡兼容性提示与可选组件就绪状态提示，供主浮层与设置页共用。</summary>
    internal static string CombineAdvisoryWithExtraReadiness(LauncherSettings settings, RepositoryCatalog? catalog,
        string? advisoryKey, string extraId,
        bool enabled, Func<string, string> loc)
    {
        var lines = new List<string>(2);
        if (advisoryKey is not null)
            lines.Add(loc(advisoryKey));
        if (enabled && extraId.Length > 0)
        {
            var readiness = SelectedExtraReadiness(settings, catalog, extraId);
            if (readiness == RepositoryExtras.ExtraReadiness.PendingDownload)
                lines.Add(string.Format(CultureInfo.CurrentCulture, loc("launchParamsExtraPendingHint"), extraId.ToUpperInvariant()));
            else if (readiness == RepositoryExtras.ExtraReadiness.Skipped)
                lines.Add(string.Format(CultureInfo.CurrentCulture, loc("launchParamsExtraSkippedHint"), extraId.ToUpperInvariant()));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string Quote(string value) =>
        value.Length > 0 && value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;
}
