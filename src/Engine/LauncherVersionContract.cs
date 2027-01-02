using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 展开 version.json 契约时用到的路径与用户设置。
/// 所有占位符都从这里取值，缺项一律落到空字符串，绝不把 <c>{...}</c> 原样交给进程。
/// </summary>
internal sealed class VersionContractContext
{
    internal PrecompileText Text { get; init; }
    internal string InstallDir { get; init; } = string.Empty;
    internal string GameDir { get; init; } = string.Empty;
    internal string GameExe { get; init; } = string.Empty;
    internal string CacheDir { get; init; } = string.Empty;
    /// <summary>本次缓存选择的一行说明（索引在不在、旧目录要不要重译），预编译时写进日志。</summary>
    internal string CacheNote { get; init; } = string.Empty;
    internal string DataDir { get; init; } = string.Empty;
    internal string UserCacheDir { get; init; } = string.Empty;
    internal string RepoSlug { get; init; } = string.Empty;

    /// <summary>
    /// 预编译并行数（0 = 让端口自己决定）。契约里写 <c>{jobs}</c> 时用它。
    /// 以前这里没有这个占位符，`--jobs {jobs}` 会被"清掉未知占位符"那条兜底吃成空串，
    /// 命令行上只剩一个没有值的 <c>--jobs</c>，端口直接 exit 2。
    /// </summary>
    internal int Jobs { get; init; }

    /// <summary>预编译模式（auto/used/all）。契约里写 <c>{mode}</c> 时用它。</summary>
    internal string Mode { get; init; } = "auto";

    /// <summary>用户覆盖的设置值（key → 值）；没有覆盖时用版本声明的默认值。</summary>
    internal IReadOnlyDictionary<string, string> Overrides { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// version.json 契约展开器：把 <c>{installDir}</c>、<c>{setting:resolution}</c> 这类占位符换成真实值，
/// 产出 argv 数组、环境变量与工作目录。这里只做字符串替换，不经 shell，每个参数都是独立 argv 项。
/// </summary>
internal static class LauncherVersionContract
{
    /// <summary>单条模板展开；未知占位符换成空串，避免把 <c>{gameDir}</c> 这种当参数传下去。</summary>
    internal static string Expand(string? template, VersionContractContext context,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        if (string.IsNullOrEmpty(template))
            return string.Empty;

        string text = template;
        text = text.Replace("{installDir}", context.InstallDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{gameDir}", context.GameDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{gameExe}", context.GameExe, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{cacheDir}", context.CacheDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{dataDir}", context.DataDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{userCacheDir}", context.UserCacheDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{repoSlug}", context.RepoSlug, StringComparison.OrdinalIgnoreCase);
        // 0 表示"让端口自己决定"：展开成空串，由 ExpandAll 把它前面的 --jobs 一起摘掉。
        text = text.Replace("{jobs}", context.Jobs > 0 ? context.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{mode}", context.Mode, StringComparison.OrdinalIgnoreCase);
        // VODKA prepare-shaders 模式映射：auto / used 默认走 balanced（全量着色器 + Compute/已绘管线），
        // 仅用户显式选「全部资源 (all)」时切到 full。
        string vodkaPrepareMode = string.Equals(context.Mode, "all", StringComparison.OrdinalIgnoreCase)
            ? "full"
            : "balanced";
        text = text.Replace("{vodkaPrepareMode}", vodkaPrepareMode, StringComparison.OrdinalIgnoreCase);

        if (settings is { Count: > 0 })
        {
            foreach ((string key, string value) in settings)
            {
                text = text.Replace("{setting:" + key + "}", value, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 兜底：剩下的 {xxx} 一律清掉，别让占位符漏进命令行。
        if (text.Contains('{', StringComparison.Ordinal) && text.Contains('}', StringComparison.Ordinal))
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\{[A-Za-z:_\-\.]+\}", string.Empty);

        return text;
    }

    internal static IReadOnlyList<string> ExpandAll(IEnumerable<string>? items, VersionContractContext context,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        if (items is null)
            return [];
        var result = new List<string>();
        foreach (string item in items)
        {
            string expanded = Expand(item, context, settings);
            if (expanded.Length > 0)
            {
                result.Add(expanded);
                continue;
            }
            if (item.Length == 0)
                continue;
            // 纯占位符展开成空串时，别把它前面的开关留在命令行上：
            // `shaders {gameDir} --jobs {jobs}` 在 jobs=0 时会只剩一个没有值的
            // `--jobs`，clap 直接 exit 2 —— 群友看到的就是「预编译进程退出(代码2)」。
            bool purePlaceholder = System.Text.RegularExpressions.Regex.IsMatch(item, @"\A\{[A-Za-z:_\-\.]+\}\z");
            if (purePlaceholder && result.Count > 0 && result[^1].StartsWith("--", StringComparison.Ordinal))
                result.RemoveAt(result.Count - 1);
        }
        return result;
    }

    // ─────────────────────────────────────────── 空占位符拦截（P0-3）──

    private static readonly Regex PlaceholderToken = new(@"\{([A-Za-z0-9_:\-\.]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// 命令行里必须展开成实值、展开成空串就会生成坏命令的占位符 → 这一次的取值。
    /// <para>
    /// <c>{jobs}</c> / <c>{mode}</c> 故意不在这里：它们展开为空表示"让端口自己决定"，
    /// <see cref="ExpandAll"/> 会把前面的开关一起摘掉，命令仍然成立（那是既有行为，别弄坏）。
    /// </para>
    /// </summary>
    private static Dictionary<string, string> RequiredPlaceholders(VersionContractContext context) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["installDir"] = context.InstallDir,
            ["gameDir"] = context.GameDir,
            ["gameExe"] = context.GameExe,
            ["cacheDir"] = context.CacheDir,
            ["dataDir"] = context.DataDir,
            ["userCacheDir"] = context.UserCacheDir,
            ["repoSlug"] = context.RepoSlug,
        };

    /// <summary>一条模板里"现在展开成空串"的必填占位符名（<c>{gameExe}</c> → <c>gameExe</c>）。</summary>
    private static IEnumerable<string> EmptyPlaceholders(string? template,
        IReadOnlyDictionary<string, string> values)
    {
        if (string.IsNullOrEmpty(template))
            yield break;
        foreach (Match match in PlaceholderToken.Matches(template))
        {
            string name = match.Groups[1].Value;
            if (values.TryGetValue(name, out string? value) && value.Length == 0)
                yield return name;
        }
    }

    /// <summary>
    /// 「这个版本要用游戏路径，但启动器没有记录到」这句人话（<c>gameExe</c> / <c>gameDir</c> 共用，
    /// 适配清单那条路也用它，免得两处措辞不一致）。
    /// </summary>
    internal static string GamePathVariableMessage(string name) => name switch
    {
        "gameExe" => "这个版本要用游戏程序路径，但启动器没有记录到，请先在设置里指定游戏目录",
        "gameDir" => "这个版本要用游戏目录，但启动器没有记录到，请先在设置里指定游戏目录",
        _ => $"这个版本的启动命令要用 {name}，但启动器这一侧算出来是空的，请检查设置",
    };

    /// <summary>把"哪个占位符空了、空在哪一项上"写成一句能照做的人话。</summary>
    private static string DescribeMissingPlaceholder(string name, string where) =>
        $"{GamePathVariableMessage(name)}（占位符 {{{name}}}，出现在 {where}）";

    /// <summary>启动契约里会被拼进命令行的模板：程序名、工作目录、参数。</summary>
    private static IEnumerable<(string Where, string? Template)> LaunchCommandTemplates(RepositoryVersion version)
    {
        yield return ("launch.executable", version.Launch.Executable);
        yield return ("launch.workingDirectory", version.Launch.WorkingDirectory);
        foreach (string argument in version.Launch.Arguments)
            yield return ("launch.arguments", argument);
    }

    /// <summary>预编译契约里会被拼进命令行的模板。</summary>
    private static IEnumerable<(string Where, string? Template)> PrecompileCommandTemplates(RepositoryVersion version)
    {
        if (version.ShaderCache.Precompile is not { } precompile)
            yield break;
        yield return ("shaderCache.precompile.workingDirectory", precompile.WorkingDirectory);
        foreach (string argument in precompile.Arguments)
            yield return ("shaderCache.precompile.arguments", argument);
    }

    /// <summary>
    /// 这条启动命令会不会因为"占位符展开成空串"而变成空壳。
    /// <para>
    /// 现场：用户没登记游戏程序时 <c>run {gameExe} --execute</c> 被展开成 <c>run --execute</c>，
    /// 端口以 exit 2 退出，日志里只有一行「代码 2」—— 看起来像端口坏了。
    /// 这种命令不该发出去：返回一句人话，调用方据此取消这次启动。
    /// </para>
    /// </summary>
    internal static string DescribeUnlaunchableCommand(RepositoryVersion version, VersionContractContext context)
    {
        var values = RequiredPlaceholders(context);
        foreach (var (where, template) in LaunchCommandTemplates(version))
        {
            foreach (string name in EmptyPlaceholders(template, values))
                return DescribeMissingPlaceholder(name, where);
        }
        return string.Empty;
    }

    /// <summary>同上，看的是预编译契约：<c>preload {gameDir}</c> 少了 gameDir 会退化成 <c>preload --all</c>。</summary>
    internal static string DescribeUnbuildablePrecompile(RepositoryVersion version, VersionContractContext context)
    {
        var values = RequiredPlaceholders(context);
        foreach (var (where, template) in PrecompileCommandTemplates(version))
        {
            foreach (string name in EmptyPlaceholders(template, values))
                return DescribeMissingPlaceholder(name, where);
        }
        return string.Empty;
    }

    /// <summary>
    /// 环境变量里的必填占位符展开成空串时，那个变量会被整条丢掉（端口于是回落到它自己的
    /// 全局默认值）。这不会生成坏命令，所以只记一条说明，不拦启动。
    /// </summary>
    internal static IEnumerable<string> DescribeDroppedEnvironment(RepositoryVersion version,
        VersionContractContext context)
    {
        var values = RequiredPlaceholders(context);
        foreach (var (key, value) in version.Launch.Environment)
        {
            foreach (string name in EmptyPlaceholders(value, values))
            {
                yield return $"环境变量 {key} 引用的占位符 {{{name}}} 展开为空，这一条没有传给端口";
                break;
            }
        }
    }

    /// <summary>版本声明的设置表 → key/当前值（默认值 + 用户覆盖），占位符已展开。</summary>
    internal static IReadOnlyDictionary<string, string> ResolveSettings(RepositoryVersion version,
        VersionContractContext context)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (RepositorySetting setting in version.Settings)
        {
            if (setting.Key.Length == 0)
                continue;
            string raw = context.Overrides.TryGetValue(setting.Key, out string? overridden) && overridden.Length > 0
                ? overridden
                : setting.DefaultValue;
            values[setting.Key] = Expand(raw, context, values);
        }
        return values;
    }

    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>附加给版本契约启动命令的通用参数（帧生成倍率、--set 键值对、额外参数、运行时环境变量）。</summary>
    internal sealed class ContractLaunchExtras
    {
        /// <summary>
        /// 是否应用 <c>version.json</c> <c>settings[]</c> 中的非路径类预设（画面、主机 S/X 模式等）。
        /// 为 false 时只保留 <c>type = "path"</c> 的运行路径设置，避免把预设环境变量写死进进程环境、锁死游戏内菜单。
        /// </summary>
        internal bool ApplyPresetSettings { get; init; } = true;
        internal int Framegen { get; init; }
        internal bool SupportsSet { get; init; } = true;
        internal bool GuiOnly { get; init; }
        internal IReadOnlyList<KeyValuePair<string, string>> Sets { get; init; } = [];
        internal IReadOnlyList<string> Args { get; init; } = [];
        internal IReadOnlyDictionary<string, string>? Env { get; init; }
        internal string? Note { get; init; }
    }

    /// <summary>
    /// 把全局「启动参数」键值合并进版本契约的覆盖表：
    /// 保留仓库特有的键（如 mandy 的 console/strict 与 extra.* 状态），
    /// 并把分辨率、DLSS、帧生成、FPS、Series S 等通用项按版本声明的合法取值范围写入覆盖。
    /// </summary>
    internal static Dictionary<string, string> BuildLaunchOverrides(RepositoryVersion? version,
        IReadOnlyDictionary<string, string> profile, IReadOnlyDictionary<string, string> globalParams)
    {
        var merged = new Dictionary<string, string>(profile, StringComparer.OrdinalIgnoreCase);
        if (version is null)
            return merged;

        foreach (RepositorySetting setting in version.Settings)
        {
            string? candidate = ResolveGlobalParam(globalParams, setting.Key);
            if (string.IsNullOrEmpty(candidate))
                continue;

            if (string.Equals(setting.Type, "select", StringComparison.OrdinalIgnoreCase) && setting.Options.Count > 0)
            {
                if (TryMatchSelectOption(setting.Options, candidate, out string matched))
                    merged[setting.Key] = matched;
                continue;
            }

            if (string.Equals(setting.Type, "integer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(setting.Type, "number", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                    continue;
                double clamped = number;
                if (setting.Min is { } lo && clamped < lo) clamped = lo;
                if (setting.Max is { } hi && clamped > hi) clamped = hi;
                merged[setting.Key] = string.Equals(setting.Type, "integer", StringComparison.OrdinalIgnoreCase)
                    ? ((int)Math.Round(clamped)).ToString(CultureInfo.InvariantCulture)
                    : clamped.ToString("0.###", CultureInfo.InvariantCulture);
                continue;
            }

            merged[setting.Key] = candidate;
        }
        return merged;
    }

    private static bool TryMatchSelectOption(IReadOnlyList<string> options, string candidate, out string matched)
    {
        if (options.Contains(candidate, StringComparer.Ordinal))
        {
            matched = candidate;
            return true;
        }

        string? ci = options.FirstOrDefault(option => string.Equals(option, candidate, StringComparison.OrdinalIgnoreCase));
        if (ci is not null)
        {
            matched = ci;
            return true;
        }

        ReadOnlySpan<string> aliases = candidate.ToLowerInvariant() switch
        {
            "1080" => ["1080to1440", "1920x1080"],
            "1440" or "1080to1440" => ["2560x1440"],
            "4k" => ["3840x2160"],
            _ => [],
        };
        foreach (string alias in aliases)
        {
            if (options.Contains(alias, StringComparer.Ordinal))
            {
                matched = alias;
                return true;
            }
        }

        matched = string.Empty;
        return false;
    }

    private static string? ResolveGlobalParam(IReadOnlyDictionary<string, string> globalParams, string key)
    {
        if (globalParams.TryGetValue(key, out string? value) && value.Length > 0)
            return value;
        if (string.Equals(key, "resolution", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("res", out string? res) && res.Length > 0)
            return res;
        if (string.Equals(key, "console", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("seriesS", out string? seriesS) && seriesS.Length > 0)
            return IsTruthy(seriesS) ? "series-s" : "series-x";
        if (string.Equals(key, "fsrQuality", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("dlss", out string? dlss) && dlss.Length > 0)
            return dlss;
        if (string.Equals(key, "frameGeneration", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("framegen", out string? fg)
            && int.TryParse(fg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fgCount))
            return fgCount > 0 ? "1" : "0";
        return null;
    }

    private static string ExpandEnvironmentValue(string key, string value, VersionContractContext context,
        IReadOnlyDictionary<string, string> settings)
    {
        // An absent root must not turn "{dataDir}/data" into a drive-relative "/data".
        if (string.IsNullOrWhiteSpace(context.DataDir) && value.Contains("{dataDir}", StringComparison.OrdinalIgnoreCase)
            && (key.EndsWith("_DATA_DIR", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_HOME", StringComparison.OrdinalIgnoreCase)))
            return string.Empty;
        return Expand(value, context, settings);
    }

    /// <summary>展开 version.json 的 launch.environment，供主启动与 extras 子命令共用。</summary>
    internal static Dictionary<string, string> BuildLaunchEnvironment(RepositoryVersion version,
        VersionContractContext context, IReadOnlyDictionary<string, string>? resolvedSettings = null)
    {
        var settings = resolvedSettings ?? ResolveSettings(version, context);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in version.Launch.Environment)
        {
            string expanded = ExpandEnvironmentValue(key, value, context, settings);
            if (key.Length > 0 && expanded.Length > 0)
                env[key] = expanded;
        }
        return env;
    }

    /// <summary>
    /// 这份契约到底需不需要外部游戏路径：参数 / 环境 / 工作目录里真的写了
    /// <c>{gameExe}</c> 或 <c>{gameDir}</c> 才算。
    /// <para>
    /// 为什么只认这两个占位符：启动前预检游戏目录会把"没配游戏目录"变成一次拦截，
    /// 而有些端口（自带上采样器、AGX 模拟、纯编辑器界面）压根不需要外部游戏，
    /// 拦住它们等于把一个能用的端口弄坏（issue #39 复现步骤第 4 条）。
    /// </para>
    /// </summary>
    internal static bool NeedsGamePath(RepositoryVersion version)
    {
        if (ReferencesGamePlaceholder(version.Launch.Arguments)
            || ReferencesGamePlaceholder(version.Launch.Environment.Values)
            || ReferencesGamePlaceholder(version.Launch.WorkingDirectory)
            || ReferencesGamePlaceholder(version.ShaderCache.DefaultPath))
            return true;

        if (PrecompileNeedsGamePath(version))
            return true;

        // 设置项的默认值也可能是 `{gameDir}\something`：那种端口同样需要游戏目录。
        foreach (RepositorySetting setting in version.Settings)
        {
            if (ReferencesGamePlaceholder(setting.DefaultValue))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 预编译契约自己需不需要游戏路径。预热那一段要用它：不需要外部游戏的端口，
    /// 不能因为用户没配游戏目录就把预热跳过（跳过了又会被当成「已完成」）。
    /// </summary>
    internal static bool PrecompileNeedsGamePath(RepositoryVersion version)
    {
        if (version.ShaderCache.Precompile is not { } precompile)
            return false;
        return ReferencesGamePlaceholder(precompile.Arguments)
               || ReferencesGamePlaceholder(precompile.Environment.Values)
               || ReferencesGamePlaceholder(precompile.WorkingDirectory);
    }

    internal static bool RequiresPrecompileContract(RepositoryVersion? version, string repo, string installedVersion) =>
        version?.ShaderCache.Precompile?.RequireBeforeLaunch == true ||
        LauncherEngineHook.IsContract(version) || LauncherPortRegistry.IsEngineHook(repo) ||
        LauncherPortRegistry.IsNerrNative(repo, installedVersion);

    // These native ports do not accept the generic adapter fallback, even with an offline catalog.
    internal static string? RequiredPrecompileError(RepositoryVersion? version, string repo, string installedVersion,
        PrecompileText words)
    {
        if (!RequiresPrecompileContract(version, repo, installedVersion)) return null;
        if (version is { IsLauncherCompatible: false })
            return version.LauncherRequirementLabel(words.Language ?? "zh-CN");
        return version is { ShaderCache: { Supported: true, Precompile: not null }, Executable.EntryPoint.Length: > 0 }
            ? null : words.MissingContract;
    }

    /// <summary>只要有一处（一处多值也算）写了游戏路径占位符就成立。</summary>
    internal static bool ReferencesGamePlaceholder(IEnumerable<string>? templates)
    {
        if (templates is null)
            return false;
        foreach (string template in templates)
        {
            if (ReferencesGamePlaceholder(template))
                return true;
        }
        return false;
    }

    internal static bool ReferencesGamePlaceholder(string? template) =>
        !string.IsNullOrEmpty(template)
        && (template.Contains("{gameExe}", StringComparison.OrdinalIgnoreCase)
            || template.Contains("{gameDir}", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 版本的启动契约：exe 取安装目录里的 entryPoint，参数/环境/工作目录按占位符展开。
    /// 契约不可用（没有 launch 或没有可执行文件名）时返回 null 并给出原因。
    /// </summary>
    internal static LaunchPlan? BuildLaunchPlan(RepositoryVersion version, VersionContractContext context,
        out string error) =>
        BuildLaunchPlan(version, context, out error, extras: null);

    internal static LaunchPlan? BuildLaunchPlan(RepositoryVersion version, VersionContractContext context,
        out string error, ContractLaunchExtras? extras)
    {
        error = version.LauncherRequirementLabel("zh-CN");
        if (!version.IsLauncherCompatible) return null;
        RepositoryLaunchSpec launch = version.Launch;

        // 先看命令行会不会是个空壳（`run --execute`）：这种命令发出去只会换来一个 exit 2，
        // 而且解释错方向（用户以为端口坏了）。给一句人话，这次启动到此为止。
        string broken = DescribeUnlaunchableCommand(version, context);
        if (broken.Length > 0)
        {
            error = broken;
            return null;
        }

        if (launch.Executable.Length == 0)
        {
            error = "version.json 没有声明启动程序";
            return null;
        }

        var settings = ResolveSettings(version, context);
        string exe = Expand(launch.Executable, context, settings);
        if (exe.Length == 0)
        {
            error = "version.json 的启动程序占位符展开为空";
            return null;
        }
        if (!Path.IsPathFullyQualified(exe))
            exe = Path.Combine(context.InstallDir, exe);
        exe = Path.GetFullPath(exe);

        string workdir = Expand(launch.WorkingDirectory, context, settings);
        if (workdir.Length == 0)
            workdir = Path.GetDirectoryName(exe) ?? context.InstallDir;
        else if (!Path.IsPathFullyQualified(workdir))
            workdir = Path.Combine(context.InstallDir, workdir);

        bool applyPresets = extras?.ApplyPresetSettings ?? true;
        var env = BuildLaunchEnvironment(version, context, settings);
        ApplySettings(version, context, settings, env, out List<string> settingArgs, applyPresets);

        // 顺序是「契约参数 → 设置派生开关」：子命令必须在前，子命令自己的选项在后
        // （darner.exe play <exe> --res 1440 合法；--res 1440 play 会被 clap 拒绝）。
        var args = new List<string>();
        foreach (string argument in ExpandAll(launch.Arguments, context, settings))
            args.Add(argument);
        args.AddRange(settingArgs);

        var notes = new List<string>();
        // 这次用的是哪一份缓存（缓存目录已经改成按端口共用，换版本不再换目录；旧目录的去留也在这里说清）。
        if (context.CacheNote.Length > 0)
            notes.Add(context.CacheNote);
        // 环境变量里引用的占位符展开为空时，那条变量会被整条丢掉 —— 记一笔，别让端口悄悄回落到自己的全局默认值。
        notes.AddRange(DescribeDroppedEnvironment(version, context));

        if (extras is not null && !extras.GuiOnly)
        {
            if (extras.Env is not null)
            {
                foreach ((string key, string value) in extras.Env)
                {
                    if (key.Length > 0 && value.Length > 0 && !env.ContainsKey(key))
                        env[key] = value;
                }
            }
            if (!string.IsNullOrWhiteSpace(extras.Note))
                notes.Add(extras.Note);

            if (extras.Framegen > 0
                && version.Settings.All(s => !string.Equals(s.Key, "framegen", StringComparison.OrdinalIgnoreCase))
                && version.Settings.Any(s => string.Equals(s.Key, "fgType", StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(s.Key, "dlss", StringComparison.OrdinalIgnoreCase)))
            {
                args.Add("--framegen");
                args.Add(extras.Framegen.ToString(CultureInfo.InvariantCulture));
            }

            if (extras.SupportsSet && extras.Sets.Count > 0)
            {
                foreach (var entry in extras.Sets)
                {
                    args.Add("--set");
                    args.Add($"{entry.Key}={entry.Value}");
                }
            }
            else if (!extras.SupportsSet && extras.Sets.Count > 0)
            {
                var applied = new List<string>();
                foreach (var entry in extras.Sets)
                {
                    if (!EnvName.IsMatch(entry.Key))
                        continue;
                    env[entry.Key] = entry.Value;
                    applied.Add(entry.Key);
                }
                notes.Add(applied.Count > 0
                    ? $"该仓库不支持 --set 开关，已改为环境变量传入：{string.Join("、", applied)}"
                    : "该仓库不支持 --set 开关，额外的参数已忽略");
            }

            foreach (string extra in extras.Args)
            {
                string filled = Expand(extra, context, settings);
                if (filled.Length > 0)
                    args.Add(filled);
            }
        }

        // 着色器缓存目录：设置表里有就用手表的，否则用 shaderCache.defaultPath。
        string cacheDir = ResolveShaderCacheDir(version, context, settings);
        ApplyShaderCacheEnvironment(version, env, cacheDir, exe, context.DataDir);

        return new LaunchPlan
        {
            Exe = exe,
            Args = args,
            Workdir = workdir,
            Env = env,
            Notes = notes,
        };
    }

    private static readonly string[] InheritedPrecompileLaunchEnvKeys =
    [
        "LARP_PIPELINE_CACHE_DIR",
        "LARP_SHADER_REPLACE",
        "SUSPECT_PIPELINE_CACHE_DIR",
        "SUSPECT_FSR_PATH",
        "SUSPECT_DLSS_PATH",
        "SUSPECT_STREAMLINE_DIR",
        "SUSPECT_XESS_PATH",
    ];

    /// <summary>
    /// 版本的预编译契约：shaderCache.precompile 优先；exe 仍然是安装目录里的 entryPoint，
    /// 参数 / 工作目录 / 环境按占位符展开。
    /// </summary>
    internal static PrecompilePlan? BuildPrecompilePlan(RepositoryVersion version, VersionContractContext context,
        out string error, bool applyPresets = true)
    {
        error = version.LauncherRequirementLabel(context.Text.Language ?? "zh-CN");
        if (!version.IsLauncherCompatible) return null;
        RepositoryPrecompileSpec? precompile = version.ShaderCache.Precompile;
        if (precompile is null)
        {
            error = context.Text.Pick("version.json 没有声明预编译契约", "version.json 沒有宣告預編譯契約",
                "version.json has no precompilation instructions.", "version.json に事前コンパイルの設定がありません。");
            return null;
        }
        if (version.Executable?.EntryPoint is not { Length: > 0 } entryPoint)
        {
            error = context.Text.Pick("version.json 没有声明 entryPoint，无法定位预编译程序",
                "version.json 沒有宣告 entryPoint，無法定位預編譯程式",
                "The precompiler entryPoint is missing from version.json.", "version.json に事前コンパイル用の entryPoint がありません。");
            return null;
        }

        // `preload {gameDir}` 少了 gameDir 会退化成 `preload --all`：端口报
        // 「no paths given and none configured」然后退出 0，看起来像"已经预热好了"。
        // 与其空跑一趟还记账，不如这次就别跑，把原因写清楚。
        string broken = DescribeUnbuildablePrecompile(version, context);
        if (broken.Length > 0)
        {
            error = context.Text.Language is null or "zh-CN" ? broken :
                PrecompileNeedsGamePath(version) && (context.GameDir.Length == 0 || context.GameExe.Length == 0)
                    ? context.Text.GameDirectoryRequired : context.Text.MissingContract;
            return null;
        }

        var settings = ResolveSettings(version, context);
        string exe = Path.Combine(context.InstallDir, entryPoint);
        string workdir = Expand(precompile.WorkingDirectory, context, settings);
        if (workdir.Length == 0)
            workdir = context.InstallDir;
        else if (!Path.IsPathFullyQualified(workdir))
            workdir = Path.Combine(context.InstallDir, workdir);

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        // 继承启动契约里决定着色器/管线布局的关键环境变量（仅在预编译契约未显式覆盖时补齐），
        // 避免预编译与正式启动读写不同管线目录或缺失替换着色器路径。
        foreach (string inheritedKey in InheritedPrecompileLaunchEnvKeys)
        {
            if (version.Launch.Environment.TryGetValue(inheritedKey, out string? rawValue))
            {
                string expanded = Expand(rawValue, context, settings);
                if (expanded.Length > 0)
                    env[inheritedKey] = expanded;
            }
        }
        foreach ((string key, string value) in precompile.Environment)
        {
            string expanded = ExpandEnvironmentValue(key, value, context, settings);
            if (key.Length > 0 && expanded.Length > 0)
                env[key] = expanded;
        }
        ApplySettings(version, context, settings, env, out _, applyPresets);

        string cacheDir = ResolveShaderCacheDir(version, context, settings);
        if (cacheDir.Length == 0)
            cacheDir = context.CacheDir;
        ApplyShaderCacheEnvironment(version, env, cacheDir, exe, context.DataDir);

        var notes = new List<string> { $"契约：version.json shaderCache.precompile（{entryPoint}）" };
        if (context.CacheNote.Length > 0)
            notes.Add(context.CacheNote);

        return new PrecompilePlan
        {
            Exe = exe,
            Args = [.. ExpandAll(precompile.Arguments, context, settings)],
            Workdir = workdir,
            Env = env,
            CacheDir = cacheDir,
            Notes = string.Join("\n", notes),
            RequireBeforeLaunch = precompile.RequireBeforeLaunch,
        };
    }

    /// <summary>
    /// 端口 HOME 那个旋钮的名字（<c>DARNER_HOME</c> / <c>LEONIDA_HOME</c> …）。
    /// HOME 同时决定 cache、data（存档）和端口自己的设置文件放在哪；契约没写时就按 exe 名补一个，
    /// 免得端口回落到全局 <c>%LOCALAPPDATA%\&lt;端口名&gt;</c> —— 那是别的启动器的地盘。
    /// 注意它只用来钉死"端口的数据与设置文件归谁"，缓存根仍由缓存键单独指定：
    /// 把 HOME 挪到缓存根下会连存档一起搬走，那是另一件事，不该被一次缓存修复顺手做掉。
    /// </summary>
    internal static string PortEnvPrefix(string portExe)
    {
        string name = Path.GetFileNameWithoutExtension(portExe.Length > 0 ? portExe : "port").ToUpperInvariant();
        var cleaned = new char[name.Length];
        int length = 0;
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                cleaned[length++] = c;
        }
        return length == 0 ? "DARNER" : PortSaveEnvironment.RuntimePrefix(new string(cleaned, 0, length));
    }

    internal static string HomeEnvKey(string portExe) => PortEnvPrefix(portExe) + "_HOME";

    internal static string DataDirEnvKey(string portExe) => PortEnvPrefix(portExe) + "_DATA_DIR";

    /// <summary>
    /// 把缓存根交给端口。契约声明的那个变量优先（Darner 是 <c>DARNER_CACHE_DIR</c>），
    /// 并且必须压过契约里可能自带的取值：缓存根要跟着启动器的私有目录走，
    /// 否则端口会退到它自己的全局缓存去，索引和产物又分到两个目录。
    /// 存档优先采用契约显式声明的目录。缺项时按运行时的真实前缀和布局补齐，
    /// 避免可执行文件的别名把同一份进度分到两处。
    /// </summary>
    private static void ApplyShaderCacheEnvironment(RepositoryVersion version, Dictionary<string, string> env,
        string cacheDir, string portExe, string? contextDataDir = null)
    {
        // WingVIn keeps saves with the selected portable profile. It has no
        // *_HOME, *_DATA_DIR or launcher-managed shader cache contract.
        if (string.Equals(Path.GetFileName(portExe), "WingVIn.exe", StringComparison.OrdinalIgnoreCase))
            return;
        string variable = version.ShaderCache.EnvironmentVariable;
        if (variable.Length > 0 && cacheDir.Length > 0)
            env[variable] = cacheDir;

        string dataDir = !string.IsNullOrWhiteSpace(contextDataDir) ? contextDataDir : LauncherPaths.DataDir;
        bool isEngineHook = LauncherEngineHook.IsContract(version)
            || string.Equals(Path.GetFileName(portExe), "enginehook.exe", StringComparison.OrdinalIgnoreCase);

        string prefix = PortEnvPrefix(portExe);
        string EnvKey(string name) => env.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
        string homeKey = EnvKey(prefix + "_HOME");
        if (!env.TryGetValue(homeKey, out var home) || string.IsNullOrWhiteSpace(home))
            env[homeKey] = isEngineHook ? LauncherEngineHook.ResolveHomeDir(dataDir) : dataDir;

        // EngineHook 3.3+ 明确拒绝 ENGINEHOOK_DATA_DIR，数据与存档统一由 ENGINEHOOK_HOME 管理。
        string dataDirKey = EnvKey(prefix + "_DATA_DIR");
        if (!isEngineHook && (!env.TryGetValue(dataDirKey, out var root) || string.IsNullOrWhiteSpace(root)))
            env[dataDirKey] = PortSaveEnvironment.DefaultDataRoot(prefix, dataDir);
    }

    /// <summary>着色器缓存目录：设置表里的 path 值优先，其次 shaderCache.defaultPath，最后回落到缓存目录。</summary>
    internal static string ResolveShaderCacheDir(RepositoryVersion version, VersionContractContext context,
        IReadOnlyDictionary<string, string> settings)
    {
        string key = version.ShaderCache.SettingKey;
        if (key.Length > 0 && settings.TryGetValue(key, out string? value) && value.Length > 0)
            return value;

        string fallback = Expand(version.ShaderCache.DefaultPath, context, settings);
        return fallback.Length > 0 ? fallback : context.CacheDir;
    }

    /// <summary>把设置表应用到环境变量与参数上；bool 用 1/0，其余按声明的 name/value 拼。</summary>
    private static void ApplySettings(RepositoryVersion version, VersionContractContext context,
        IReadOnlyDictionary<string, string> settings, Dictionary<string, string> environment,
        out List<string> arguments, bool applyPresets = true)
    {
        arguments = [];
        foreach (RepositorySetting setting in version.Settings)
        {
            if (setting.Key.Length == 0 || !settings.TryGetValue(setting.Key, out string? value) || value.Length == 0)
                continue;

            // 默认不注入画面/S-X 模式预设（Issue #60），仅保留路径类设置（如缓存/数据目录）。
            if (!applyPresets && !string.Equals(setting.Type, "path", StringComparison.OrdinalIgnoreCase))
                continue;

            RepositorySettingApply apply = setting.Apply;
            if (apply.Kind.Length == 0)
                continue;

            if (string.Equals(apply.Kind, "environment", StringComparison.OrdinalIgnoreCase))
            {
                if (apply.Name.Length > 0)
                    environment[apply.Name] = value;
                continue;
            }

            if (!string.Equals(apply.Kind, "argument", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(setting.Type, "boolean", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTruthy(value))
                    continue;
                string flag = apply.Value.Length > 0 ? apply.Value : apply.Name;
                if (flag.Length > 0)
                    arguments.Add(flag);
                continue;
            }

            // select / integer / path：apply.name 是开关名，apply.value 可覆盖取值（例如固定写死的档位）。
            if (apply.Name.Length > 0)
            {
                arguments.Add(apply.Name);
                arguments.Add(apply.Value.Length > 0 ? Expand(apply.Value, context, settings) : value);
            }
            else if (apply.Value.Length > 0)
            {
                arguments.Add(Expand(apply.Value, context, settings));
            }
        }
    }

    private static bool IsTruthy(string value) =>
        value is "1" or "true" or "True" or "TRUE" or "yes" or "on";

    /// <summary>
    /// 若端口曾经在游戏内按 F1 存过 <c>darner-settings.txt</c> / <c>leonida-settings.txt</c>，
    /// 端口启动时会用该文件覆盖 CLI 参数；这里只刷新启动器管理且文件中已存在的键，
    /// 保留用户自定义注释和其它 F1 微调项，避免旧的 F1 保存把设置页调参顶回旧档位。
    /// </summary>
    internal static IReadOnlyList<string> SyncMenuSettingsFile(string filePath, IReadOnlyDictionary<string, string> updates)
    {
        if (string.IsNullOrWhiteSpace(filePath) || updates.Count == 0 || !File.Exists(filePath))
            return [];

        var changed = new List<string>();
        try
        {
            string[] lines = File.ReadAllLines(filePath, Encoding.UTF8);
            bool dirty = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line[..eq].Trim();
                if (!updates.TryGetValue(key, out string? desired))
                    continue;
                string current = line[(eq + 1)..];
                if (string.Equals(current, desired, StringComparison.Ordinal))
                    continue;
                lines[i] = $"{key}={desired}";
                changed.Add($"{key}: {(current.Length == 0 ? "(空)" : current)} → {(desired.Length == 0 ? "(取消)" : desired)}");
                dirty = true;
            }
            if (dirty)
                File.WriteAllLines(filePath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return changed;
    }

    /// <summary>数值/布尔默认值统一转成字符串，便于占位符替换与界面显示。</summary>
    internal static string NormalizeDefault(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null)
            return string.Empty;
        if (node is System.Text.Json.Nodes.JsonValue value)
        {
            if (value.TryGetValue(out bool flag))
                return flag ? "true" : "false";
            if (value.TryGetValue(out int number))
                return number.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue(out double real))
                return real.ToString("0.###", CultureInfo.InvariantCulture);
            if (value.TryGetValue(out string? text))
                return text ?? string.Empty;
        }
        return node.ToJsonString();
    }
}
