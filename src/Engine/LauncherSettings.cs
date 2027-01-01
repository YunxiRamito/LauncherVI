using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>One deployed port, recorded after a successful deploy/adopt/build.</summary>
internal sealed class InstalledPort
{
    public string Repo { get; set; } = string.Empty;
    public string PortDir { get; set; } = string.Empty;
    public string Exe { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DeployedAt { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string AdapterId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    /// <summary>Launch contract captured at deploy time, so a later probe cannot change it.</summary>
    public AdapterLaunch? Launch { get; set; }

    /// <summary>Precompile contract captured at deploy time.</summary>
    public AdapterPreload? Preload { get; set; }

    /// <summary>Git branch a source build came from.</summary>
    public string BuildBranch { get; set; } = string.Empty;

    /// <summary>Full commit SHA a source build came from.</summary>
    public string BuildCommit { get; set; } = string.Empty;

    /// <summary><c>git</c> or <c>zip</c>.</summary>
    public string BuildMethod { get; set; } = string.Empty;

    /// <summary><c>repo</c> for an exact recipe, <c>generic</c> for the fallback.</summary>
    public string BuildRecipe { get; set; } = string.Empty;

    public string BuildConfidence { get; set; } = string.Empty;
    public string BuildProfile { get; set; } = string.Empty;
    public string BuildTargetDir { get; set; } = string.Empty;
    public string BuiltAt { get; set; } = string.Empty;

    [JsonIgnore]
    internal bool IsAdopted => string.Equals(Source, "adopt", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal bool IsBuilt => string.Equals(Source, "build", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal string ExePath => string.IsNullOrWhiteSpace(Exe) ? string.Empty : Path.Combine(PortDir, Exe);
}

/// <summary>A single <c>--set KEY VALUE</c> pair shown on the launch parameters page.</summary>
internal sealed class LaunchSetEntry
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = "1";
    public bool Enabled { get; set; } = true;
}

internal sealed class LaunchParamsSettings
{
    public string Res { get; set; } = "1440";
    public string Dlss { get; set; } = "quality";
    public int Framegen { get; set; }
    public string FgType { get; set; } = "auto";
    public int Fps { get; set; } = 1000;
    /// <summary>光线追踪档位：off / low / medium / high / ultra。</summary>
    public string RayTracing { get; set; } = "off";
    /// <summary>纹理质量：low / medium / high / ultra。</summary>
    public string TextureQuality { get; set; } = "high";
    /// <summary>垂直同步：off / on / adaptive。</summary>
    public string VSync { get; set; } = "off";
    public bool SeriesS { get; set; }
    /// <summary>
    /// 是否由启动器向端口注入画面与 S/X 模式预设环境变量/参数（并同步 F1 菜单配置文件）。
    /// 默认关闭（Issue #60）：端口环境变量优先级高于游戏内菜单和配置文件，自动注入会锁死游戏内设置；
    /// 用户的附加参数（<see cref="ExtraArgs"/>）与自定义键值（<see cref="ExtraSets"/>）不受此开关限制。
    /// </summary>
    public bool OverrideGameSettings { get; set; }
    public bool FramegenReady { get; set; }
    public List<LaunchSetEntry> ExtraSets { get; set; } = [];
    public List<string> ExtraArgs { get; set; } = [];

    internal LaunchParamsSettings Clone() => new()
    {
        Res = Res,
        Dlss = Dlss,
        Framegen = Framegen,
        FgType = FgType,
        Fps = Fps,
        RayTracing = RayTracing,
        TextureQuality = TextureQuality,
        VSync = VSync,
        SeriesS = SeriesS,
        OverrideGameSettings = OverrideGameSettings,
        FramegenReady = FramegenReady,
        ExtraSets = ExtraSets
            .Where(entry => entry is not null)
            .Select(entry => new LaunchSetEntry
            {
                Name = entry.Name,
                Value = entry.Value,
                Enabled = entry.Enabled,
            }).ToList(),
        ExtraArgs = [.. ExtraArgs],
    };
}

internal sealed class PrecompileSettings
{
    public bool OnLaunch { get; set; } = true;

    // A user preference for the whole repository, not a result for one installed version.
    public HashSet<string> SkipOnLaunchRepos { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    internal static bool CanSkipOnLaunch(string? repo) =>
        !string.IsNullOrWhiteSpace(repo) && !string.Equals(repo.Trim(), LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase);

    internal bool SkipsOnLaunch(string repo) => CanSkipOnLaunch(repo) && SkipOnLaunchRepos.Contains(repo.Trim());

    internal void SetSkipOnLaunch(string repo, bool skip)
    {
        if (!CanSkipOnLaunch(repo)) return;
        if (skip) SkipOnLaunchRepos.Add(repo.Trim());
        else SkipOnLaunchRepos.Remove(repo.Trim());
    }

    /// <summary>
    /// 缓存目录隔离模式：<c>shared</c>（默认）= 按仓库隔离、同仓库跨版本共用；
    /// <c>perPort</c> = 按版本隔离（每个版本号独立一套缓存目录）。
    /// </summary>
    public string CacheMode { get; set; } = "shared";
    /// <summary>旧字段：曾被当成第二套缓存目录，读取时并入 ShaderRoot 后清空。</summary>
    public string CacheDir { get; set; } = string.Empty;
    public int Jobs { get; set; }
    public string Mode { get; set; } = "auto";
    public List<string> ExtraArgs { get; set; } = [];
    /// <summary>
    /// 端口版本变化时是否顺手把着色器缓存整个删掉。
    /// 默认关：缓存是按内容寻址的（文件名就是着色器字节的哈希），该不该失效由端口
    /// 自己按它的翻译器版本判断。启动器按版本号一把清掉，会把本可以复用的几万条
    /// 着色器和管线记录一起删了，表现就是「每次换版本都从零重译」。
    /// </summary>
    public bool ClearOnVersionChange { get; set; }

    /// <summary>着色器缓存总大小超过 <see cref="AutoPruneMaxGb"/> GB 时自动按最久未修改优先清理旧着色器；默认关闭。</summary>
    public bool AutoPruneCache { get; set; }

    /// <summary>自动清理旧着色器的缓存总大小上限（GB），默认 10 GB，范围 1–200 GB。</summary>
    public int AutoPruneMaxGb { get; set; } = 10;

    /// <summary>默认值迁移标记：升到"预编译默认开启"之后置 1，老配置只迁一次。</summary>
    public int DefaultsVersion { get; set; }

    /// <summary>着色器已经翻译完成的标记：仓库 → "版本|UTC 时间"。启动按钮的小闪电看这里。</summary>
    public Dictionary<string, string> Compiled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 管线预热记录：仓库 → "版本|尝试次数|UTC 时间"（端口真的产出过则追加 "|warm"）。
    ///
    /// 为什么和 <see cref="Compiled"/> 分两份：着色器翻译跑一次就完事，管线预热却要等端口
    /// 手里有"已知管线"清单 —— 而清单只来自之前运行留下的产物，第一次预热必然是
    /// "0 pipelines known" 然后退出 0。把两件事记成一个状态，就是把"翻译完"当成整体完成，
    /// 管线那一半（几万条）再也补不上。尝试次数一边允许补跑，一边挡住"每次启动都空跑一遍"。
    /// </summary>
    public Dictionary<string, string> PipelineWarm { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这个版本没有预编译可做：仓库 → 版本。
    /// 契约里 <c>shaderCache.supported=false</c> 且适配器也没声明 preload 时记一笔，
    /// 免得「已编译」标记永远写不进去、启动按钮永远停在「编译着色器」。
    /// 与 <see cref="Compiled"/> 分开：一个是"跑完了"，一个是"没得跑"。
    /// </summary>
    public Dictionary<string, string> Unsupported { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BuildSettings
{
    public string SourceMode { get; set; } = "auto";
    public int Jobs { get; set; }
    public string TargetDir { get; set; } = string.Empty;
    public bool KeepSource { get; set; }
    public string Rustflags { get; set; } = string.Empty;
    public bool AutoUpdate { get; set; } = true;
}

/// <summary>
/// The cloud archive and the remote adapter manifest are fixed, read-only sources:
/// the launcher no longer ships a cloud settings page, so the endpoints below are
/// constants and any value an older build wrote under <c>cloud</c> is ignored on load.
/// </summary>
internal sealed class CloudSettings
{
    /// <summary>The site's dashboard document; the only archive endpoint in use.</summary>
    private const string DashboardEndpoint = "https://vi.ramirinko.top/api/dashboard";

    /// <summary>How long a cached archive counts as current. Fixed policy, not user-editable.</summary>
    private const int ArchiveTtlMinutes = 360;

    [JsonIgnore]
    public string DashboardUrl => DashboardEndpoint;

    [JsonIgnore]
    public int ManifestTtlMinutes => ArchiveTtlMinutes;

    /// <summary>
    /// Proxy for the git / cargo downloads a source build needs. It follows the 连接 page
    /// (Download scope) instead of a cloud-only field, so there is one place to configure it.
    /// </summary>
    [JsonIgnore]
    public string Proxy
    {
        get
        {
            var (mode, address) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
            return mode == LauncherProxyMode.Custom && address is not null ? address.ToString() : string.Empty;
        }
    }
}

internal sealed class UiSettings
{
    public string SelectedRepo { get; set; } = string.Empty;
    public string CustomRepositoryExecutable { get; set; } = string.Empty;
    public string[] CustomRepositoryArguments { get; set; } = [];
    public Dictionary<string, string> CustomRepositoryEnvironment { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CustomRepositoryPassLaunchParams { get; set; }

    /// <summary>上次在仓库面板里选中的构建日期（版本名，例如 <c>20261203_1</c>）。</summary>
    public string SelectedVersion { get; set; } = string.Empty;

    /// <summary>日志模式：编译着色器或启动游戏时，另开命令行窗口显示输出。</summary>
    public bool LogMode { get; set; } = true;

    public bool AiSessionsCollapsed { get; set; }

    /// <summary>
    /// 界面语言覆盖："" = 跟随系统，其余是 launcher-strings.json 里的语言代码
    /// （zh-CN / zh-Hant / en / ja）。
    /// 为什么留空当"跟随系统"而不是存一台机器的解析结果：系统区域是会变的，
    /// 存解析结果等于把用户钉死在某天的系统设置上。
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// 每个仓库一份启动配置：仓库 → (version.json 的 settings key → 用户选的值)。
    /// 键名与版本契约里的 <c>settings[].key</c> 一致；没有覆盖的项用契约默认值。
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> LaunchProfiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 已经弹出过「首次启动专项配置」引导的仓库集合（仓库版本更新时保留，卸载后清除）。
    /// 新增字段默认空集：升级启动器后，已部署专项仓库但从未弹过引导的用户会在下次启动前自动弹出一次。
    /// </summary>
    public HashSet<string> PortProfilePromptedRepos { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public double Scale { get; set; } = 1;
}

internal sealed class SilentOverride
{
    public string Exe { get; set; } = string.Empty;
    public List<string> ArgsTemplate { get; set; } = [];
}

internal enum MemoryCleanupMode { Off, LowMemory, Always }

internal sealed class LaunchSettings
{
    public bool Silent { get; set; } = true;
    public Dictionary<string, SilentOverride> SilentOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SingleInstance { get; set; } = true;
    // Older launchers read this switch. A missing or true switch retains the
    // original low-memory policy unless the user has explicitly opted in.
    public bool CleanMemoryBeforeGame { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanMemoryEveryLaunch { get; set; }
    [JsonIgnore]
    public MemoryCleanupMode MemoryCleanup
    {
        get => !CleanMemoryBeforeGame ? MemoryCleanupMode.Off :
            CleanMemoryEveryLaunch ? MemoryCleanupMode.Always : MemoryCleanupMode.LowMemory;
        set
        {
            CleanMemoryBeforeGame = value != MemoryCleanupMode.Off;
            CleanMemoryEveryLaunch = value == MemoryCleanupMode.Always;
        }
    }
    /// <summary>仅在游戏正常结束并完成收尾后退出启动器。旧配置默认返回主界面。</summary>
    public bool ExitAfterGame { get; set; }
    /// <summary>开启后，首次部署或更新完端口会自动衔接着色器预编译并启动游戏；关闭（默认）时安装与启动分离。</summary>
    public bool OneClickLaunch { get; set; }
    public bool AutoRetrySeriesS { get; set; } = true;
    /// <summary>用户勾选「不再提醒」后，启动前不再主动弹出 NVIDIA 着色器缓存配置提醒（设置页与 0x887A0005 崩溃弹窗仍可手动应用）。</summary>
    public bool DismissNvidiaProfilePrompt { get; set; }
    /// <summary>在 AMD RDNA 4（RX 9000 系）上启用「禁用超分层（LARP_UPSCALER=off）」规避的无配置档仓库集合。</summary>
    public HashSet<string> Rdna4DisableUpscalerRepos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class CloneEntry
{
    public string Dir { get; set; } = string.Empty;
    public string Marker { get; set; } = string.Empty;
    public string AddedAt { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

/// <summary>One repository that has a newer release than the deployed build.</summary>
internal sealed class UpdateCandidate
{
    public string Repo { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;

    /// <summary>给人看的版本标签（目录里的自定义版本号）；空串时界面退回 <see cref="CurrentVersion"/>。</summary>
    public string CurrentLabel { get; set; } = string.Empty;

    /// <summary>给人看的版本标签（目录里的自定义版本号）；空串时界面退回 <see cref="LatestVersion"/>。</summary>
    public string LatestLabel { get; set; } = string.Empty;
    public string PublishedAt { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string AssetUrl { get; set; } = string.Empty;
    public long AssetSize { get; set; }
}

/// <summary>Result of one update check, persisted so the UI survives a restart.</summary>
internal sealed class UpdateCheckResult
{
    public string CheckedAt { get; set; } = string.Empty;
    public List<UpdateCandidate> Updates { get; set; } = [];
    public int CheckedCount { get; set; }
    public int SkippedCount { get; set; }
    public string? Error { get; set; }

    internal string WithSkipped(string summary, Func<string, string> text) =>
        SkippedCount > 0 ? $"{summary} · {string.Format(text("portUpdateSkipped"), SkippedCount)}" : summary;

    internal string EmptySummary(Func<string, string> text) =>
        text(CheckedCount == 0 ? "portUpdateNoComparison" : "portUpdateNone");

    internal string FormatSummary(Func<string, string> text)
    {
        if (Updates.Count == 0)
            return WithSkipped(EmptySummary(text), text);

        var shown = Updates.Take(3)
            .Select(update => update.LatestVersion.Length > 0 ? $"{update.Repo} {update.LatestVersion}" : update.Repo);
        string tail = Updates.Count > 3 ? " …" : string.Empty;
        return WithSkipped($"{string.Format(text("portUpdateChip"), Updates.Count)} · {string.Join(", ", shown)}{tail}", text);
    }
}

internal sealed class UpdateSettings
{
    internal const string ModeSilent = "silent";
    internal const string ModePrompt = "prompt";
    internal const string ModeManual = "manual";

    /// <summary>更新方式：silent（静默下载并伴随启动器更新）/ prompt（仅提示手动安装）/ manual（仅手动检查）。</summary>
    public string Mode { get; set; } = ModeSilent;

    internal static string NormalizeMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        ModePrompt or "notify" => ModePrompt,
        ModeManual or "off" or "none" => ModeManual,
        _ => ModeSilent,
    };

    // Old builds shared AutoCheck between repository polling and the launcher.
    // Capture the old effective preference once, before allowing either control to change.
    public bool IndependentMode { get; set; }

    internal string EffectiveMode()
    {
        string mode = NormalizeMode(Mode);
        return !IndependentMode && !AutoCheck && mode == ModeSilent ? ModeManual : mode;
    }

    internal void NormalizeModePreference()
    {
        Mode = EffectiveMode();
        IndependentMode = true;
    }

    public bool AutoCheck { get; set; } = true;
    public int IntervalMinutes { get; set; } = 60;
    public bool AutoApply { get; set; }
    /// <summary>仓库与模组并发更新上限（1-8，默认 4）。</summary>
    public int MaxConcurrency { get; set; } = 4;

    internal static int NormalizeMaxConcurrency(int value) =>
        value <= 0 ? 4 : Math.Clamp(value, 1, 8);

    /// <summary>用户点了「稍后」的版本号；同一版本不再自动弹窗，设置页手动检查仍能看到。</summary>
    public string SkippedTag { get; set; } = string.Empty;

    /// <summary>用户回滚后跳过的 Mod 问题版本（modId -> 已跳过的版本号）。</summary>
    public Dictionary<string, string> SkippedModVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsModVersionSkipped(string modId, string? version) =>
        !string.IsNullOrWhiteSpace(modId) &&
        !string.IsNullOrWhiteSpace(version) &&
        SkippedModVersions.TryGetValue(modId, out string? skipped) &&
        string.Equals(skipped?.Trim(), version.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>更新日志从哪个 GitHub 仓库取；默认是启动器自己的发布仓库。</summary>
    public string NotesRepo { get; set; } = "YunxiRamito/LauncherVI";
    /// <summary>检查更新时是否先并发测速选最快源（默认开启；关闭后不再每次测速，直接按选定/默认顺序拉取）。</summary>
    public bool AutoProbeSource { get; set; } = true;
    /// <summary>关闭自动测速时优先使用的更新源标签；留空按默认顺序。</summary>
    public string PreferredSource { get; set; } = string.Empty;

    // 设置页、配置读回与 MCP 共用标签。实际请求仍只使用更新器的编译期可信地址。
    internal static IReadOnlyList<string> SourceLabels { get; } =
        Array.AsReadOnly<string>(["R2", "VI", "VIX", "VI-CC", "IP", "ghproxy.net", "gh-proxy", "GitHub"]);

    internal static string NormalizePreferredSource(string? value)
    {
        string label = value?.Trim() ?? string.Empty;
        return label.ToUpperInvariant() switch
        {
            "CC" => "VI-CC",
            "IP直连" or "IP直連" or "DIRECT IP" => "IP",
            "GHPROXYNET" => "ghproxy.net",
            "GHPROXY" => "gh-proxy",
            _ => SourceLabels.FirstOrDefault(source => source.Equals(label, StringComparison.OrdinalIgnoreCase)) ?? string.Empty,
        };
    }

    /// <summary>已向用户提醒过的仓库更新（repo -> 已提醒的最新版本标识）；同一仓库该版本下次不再重复提醒。</summary>
    public Dictionary<string, string> NotifiedRepoVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string LastCheckAt { get; set; } = string.Empty;
    public UpdateCheckResult? LastResult { get; set; }

    /// <summary>过滤出尚未向用户提醒过的仓库更新（提醒过的仓库该版本下次不再重复提醒）。</summary>
    internal static List<UpdateCandidate> FilterUnnotifiedUpdates(
        IReadOnlyList<UpdateCandidate>? updates,
        IReadOnlyDictionary<string, string>? notifiedRepoVersions)
    {
        if (updates is null || updates.Count == 0)
            return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UpdateCandidate>(updates.Count);
        foreach (var update in updates)
        {
            string repo = update.Repo?.Trim() ?? string.Empty;
            string latest = update.LatestVersion?.Trim() ?? string.Empty;
            if (repo.Length == 0 || latest.Length == 0 || !seen.Add(repo))
                continue;
            if (notifiedRepoVersions != null && notifiedRepoVersions.TryGetValue(repo, out string? reminded) &&
                string.Equals(reminded?.Trim(), latest, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(update);
        }
        return result;
    }

    /// <summary>记录已向用户提醒过的仓库最新版本，用于跨启动和定时检查去重。</summary>
    internal static bool MarkUpdatesNotified(
        IDictionary<string, string> notifiedRepoVersions,
        IReadOnlyList<UpdateCandidate>? updates)
    {
        if (updates is null || updates.Count == 0)
            return false;
        bool changed = false;
        foreach (var update in updates)
        {
            string repo = update.Repo?.Trim() ?? string.Empty;
            string latest = update.LatestVersion?.Trim() ?? string.Empty;
            if (repo.Length == 0 || latest.Length == 0)
                continue;
            if (!notifiedRepoVersions.TryGetValue(repo, out string? existing) ||
                !string.Equals(existing?.Trim(), latest, StringComparison.OrdinalIgnoreCase))
            {
                notifiedRepoVersions[repo] = latest;
                changed = true;
            }
        }
        return changed;
    }
}

internal sealed class SaveSettings
{
    public int Profile { get; set; }
    public string Dir { get; set; } = string.Empty;
    public string BackupDir { get; set; } = string.Empty;
    public bool AutoBackup { get; set; } = true;
    // null = undecided, 0 = declined, positive = consent for this launcher account only.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CloudBackupOwner { get; set; }
    public int KeepBackups { get; set; } = 10;
    public string ActiveSlot { get; set; } = string.Empty;
    // Local UI preferences only. They never become activation or migration requests.
    public Dictionary<string, int> ReservedManualSlots { get; set; } = new();
    public Dictionary<string, string> LocalSlotNotes { get; set; } = new();
    public Dictionary<string, string> ActiveSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PendingSlotSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PendingSlotActivations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ApplyOnLaunch { get; set; }
}

internal sealed class LaunchStats
{
    public int Launches { get; set; }
    public string LastLaunchAt { get; set; } = string.Empty;
    public string LastPrecompileAt { get; set; } = string.Empty;

    // A hint for choosing among registered installations, never a file-copy authority.
    public Dictionary<string, string> LastLaunchedDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal string? LastLaunchedDirectory(string repo) => LastLaunchedDirectories.GetValueOrDefault(repo);
}

internal sealed class CrashDumpSettings
{
    internal const int DefaultRetentionDays = 14;
    internal const int MinRetentionDays = 1;
    internal const int MaxRetentionDays = 365;
    internal const int DefaultMaxTotalMb = 512;
    internal const int MinMaxTotalMb = 64;
    internal const int MaxMaxTotalMb = 10240;

    /// <summary>是否在启动与游戏退出后自动清理旧崩溃转储；默认开启（始终保留最近 24 小时与最新份数）。</summary>
    public bool AutoClean { get; set; } = true;

    /// <summary>自动清理保留天数，默认 14 天（范围 1–365）。</summary>
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    /// <summary>自动清理总体积上限（MB），默认 512 MB（范围 64–10240）。</summary>
    public int MaxTotalMb { get; set; } = DefaultMaxTotalMb;
}

internal sealed record TelemetrySettings
{
    /// <summary>Privacy consent state: "unset" | "accepted" | "declined".</summary>
    public string ConsentState { get; set; } = "unset";
    public int ConsentVersion { get; set; } = 0;
    public bool StarScoutSynced { get; set; } = false;
    // A new explicit grant can otherwise serialize identically to the pre-withdrawal
    // grant, making old snapshots valid again. This revision stays in settings.json.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? GrantRevision { get; set; }
    // Local only. Never attach an account identifier to hardware or benchmark uploads.
    public long StarScoutSyncUid { get; set; }
    public bool StarScoutChoicePending { get; set; }
    public bool StarScoutHardwareV2Sent { get; set; }
}

internal enum ScoutChoiceSave { Saved, MarkerOnly, Failed }

/// <summary>
/// The launcher settings document.
/// One JSON file under the data directory, written atomically, every value
/// validated on load so a hand-edited file cannot break a launch.
/// </summary>
internal sealed class LauncherSettings
{
    // Null expects a missing file, including the first save of a new document.
    internal string? DiskRevision { get; set; }
    // File writer generation is independent of both the compatible schema and product build.
    // New documents get the stamp on their first successful save, without creating a backup.
    internal const int CurrentGeneration = 2;
    public int LauncherGeneration { get; set; }

    internal const int SchemaVersion = 1;

    public int Schema { get; set; } = SchemaVersion;
    public bool WelcomePending { get; set; }
    public HashSet<string> WelcomeSeen { get; set; } = new();
    public string GameDir { get; set; } = string.Empty;
    public string GameExe { get; set; } = string.Empty;
    public string DeployRoot { get; set; } = string.Empty;
    public string ShaderRoot { get; set; } = string.Empty;

    public LaunchParamsSettings Params { get; set; } = new();
    /// <summary>可选按仓库独立保存的画面/附加参数；开启独立配置后才会写入，关闭则回落全局 Params。</summary>
    public Dictionary<string, LaunchParamsSettings> RepoParams { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// 每个匹配专项配置档的仓库所保存的非 INI 选项值（<c>env</c> / <c>cli</c> / <c>sidecar-ini</c> / <c>theme-sync</c>）。
    /// 与 <see cref="Params"/> / <see cref="RepoParams"/> 互不干扰，未匹配专项配置档的仓库完全不读写此表。
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> PortProfileValues { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public PrecompileSettings Precompile { get; set; } = new();
    public BuildSettings Build { get; set; } = new();
    public CloudSettings Cloud { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public LaunchSettings Launch { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public SaveSettings Saves { get; set; } = new();

    public Dictionary<string, CloneEntry> Clones { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, InstalledPort> Installed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SeenVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public LaunchStats Stats { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public CrashDumpSettings CrashDumps { get; set; } = new();
    public TelemetrySettings Telemetry { get; set; } = new();

    /// <summary>
    /// 选过游戏目录了吗？只判「选没选」，不判目录里有没有游戏程序（那是
    /// <see cref="LauncherRuntime.GameReady"/>）。设置页的禁用态与主界面按钮的三态都读这一个判断。
    /// </summary>
    [JsonIgnore]
    internal bool HasGameDirectory => !string.IsNullOrWhiteSpace(GameDir);

    /// <summary>
    /// 仓库位置的默认值：优先放在游戏目录同级的 <c>LauncherVI-Ports</c>，避免内嵌进游戏目录
    /// 污染扫描（如离线着色器扫描递归扫进 <c>repo/</c>）；若游戏目录位于系统受保护父目录或系统盘根目录，
    /// 则回落到启动器数据目录。没选游戏目录时返回空串。
    /// </summary>
    internal static string DefaultDeployRootFor(string? gameDir) =>
        DefaultExternalRootFor(gameDir, "LauncherVI-Ports", "ports");

    /// <summary>
    /// 着色器位置的默认值：优先放在游戏目录同级的 <c>LauncherVI-Cache</c>，避免内嵌进游戏目录
    /// 导致离线扫描误扫几十万缓存文件；没选游戏目录时返回空串。
    /// </summary>
    internal static string DefaultShaderRootFor(string? gameDir) =>
        DefaultExternalRootFor(gameDir, "LauncherVI-Cache", "shader-cache");

    private static string DefaultExternalRootFor(string? gameDir, string siblingFolder, string dataDirFallbackFolder)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
            return string.Empty;

        string trimmed = gameDir.Trim();
        string? root = Path.GetPathRoot(trimmed);
        string normalized = !string.IsNullOrEmpty(root)
            && string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string? parent = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parent))
            return IsProtectedSystemDir(normalized)
                ? Path.Combine(LauncherPaths.DataDir, dataDirFallbackFolder)
                : Path.Combine(normalized, siblingFolder);

        if (IsProtectedSystemDir(parent))
            return Path.Combine(LauncherPaths.DataDir, dataDirFallbackFolder);

        return Path.Combine(parent, siblingFolder);
    }

    private static bool IsProtectedSystemDir(string dir)
    {
        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string osRoot = Path.TrimEndingDirectorySeparator(
            Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty);
        if (osRoot.Length > 0 && string.Equals(normalized, osRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var special in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.Windows,
        })
        {
            string folder = Environment.GetFolderPath(special);
            if (folder.Length == 0)
                continue;
            string cleanFolder = Path.TrimEndingDirectorySeparator(folder);
            if (string.Equals(normalized, cleanFolder, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(cleanFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    // 仓库位置：留空时默认放在游戏位置下的 repo 子目录；每个项目、每个版本再各自建子目录。
    // 没选游戏目录时既没有"留空默认值"，也不回落到数据目录（<数据目录>\ports 在默认安装下就是
    // C:\Users\…\AppData\Local\LauncherVI\ports）：还没定就是没有路径，落盘前由调用方拦下
    // （LauncherDeploy 的绝对路径检查、RepositoryDownloader 的目录检查）。
    [JsonIgnore]
    internal string EffectivePortsDir => !string.IsNullOrWhiteSpace(DeployRoot)
        ? DeployRoot
        : DefaultDeployRootFor(GameDir);

    // 着色器位置：留空时默认放在游戏位置下的 cache 子目录；没选游戏目录时同样是空。
    // 注意这只是「用户填了什么/沿用的老位置」这一个层面的值：端口真正读写的缓存根由
    // LauncherPrecompile.PortCacheDir 决定（留空时是启动器数据目录下的私有根）。
    // 这里保留旧语义，是因为仓库管理页还要用它把老目录列出来给用户清。
    [JsonIgnore]
    internal string EffectiveShaderDir => !string.IsNullOrWhiteSpace(ShaderRoot)
        ? ShaderRoot
        : DefaultShaderRootFor(GameDir);

    /// <summary>
    /// 选一个游戏目录：清空时只清目录与程序名（已经填过的存储位置不动，重选后照样沿用）；
    /// 选了目录时把「仓库位置 / 着色器位置」里**还没设过**的那两项定位到游戏目录下的默认位置，
    /// 用户手动改过的一律不覆盖。返回是否改动了存储位置（调用方据此决定要不要写盘/刷新）。
    /// </summary>
    internal bool SetGameDirectory(string? gameDir)
    {
        string cleaned = (gameDir ?? string.Empty).Trim();
        string previousShaderRoot = ShaderRoot;
        GameDir = cleaned;
        GameExe = cleaned.Length > 0 ? LauncherScan.GameExeName : string.Empty;
        if (cleaned.Length == 0)
            return false;

        bool changed = false;
        if (string.IsNullOrWhiteSpace(DeployRoot))
        {
            DeployRoot = DefaultDeployRootFor(cleaned);
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(ShaderRoot))
        {
            ShaderRoot = DefaultShaderRootFor(cleaned);
            changed = true;
        }
        if (!string.Equals(previousShaderRoot, ShaderRoot, StringComparison.OrdinalIgnoreCase))
            ResetCacheProgress();
        return changed;
    }

    /// <summary>某个项目某个版本的仓库子目录（下载与安装都写在这里）；仓库位置没定时是空串。</summary>
    internal string RepoDirFor(string repo, string version, string buildId)
    {
        string root = EffectivePortsDir;
        return root.Length == 0
            ? string.Empty
            : Path.Combine(root, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version), LauncherPaths.SafeSegment(buildId));
    }

    /// <summary>某个项目某个版本的着色器子目录；着色器位置没定时是空串。</summary>
    internal string ShaderDirFor(string repo, string version)
    {
        string root = EffectiveShaderDir;
        return root.Length == 0
            ? string.Empty
            : Path.Combine(root, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version));
    }

    /// <summary>某个仓库的启动配置；没存过就返回空表，全部走 version.json 的默认值。</summary>
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) =>
        repo.Length > 0 && Ui.LaunchProfiles.TryGetValue(repo, out var profile)
            ? profile
            : EmptyLaunchProfile;

    private static readonly IReadOnlyDictionary<string, string> EmptyLaunchProfile =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>这个仓库是否已经选过配置（首次启动前要弹窗让人选）；仅含 extra.* 结算状态不算已配置。</summary>
    internal bool HasLaunchProfile(string repo) =>
        repo.Length > 0
        && Ui.LaunchProfiles.TryGetValue(repo, out var profile)
        && profile.Keys.Any(key => !key.StartsWith("extra.", StringComparison.OrdinalIgnoreCase));

    internal void SaveLaunchProfile(string repo, IReadOnlyDictionary<string, string> values)
    {
        if (repo.Length == 0)
            return;
        var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in values)
        {
            if (entry.Key.Length > 0 && !string.IsNullOrWhiteSpace(entry.Value))
                cleaned[entry.Key] = entry.Value;
        }
        if (cleaned.Count == 0)
            Ui.LaunchProfiles.Remove(repo);
        else
            Ui.LaunchProfiles[repo] = cleaned;
    }

    internal void ClearLaunchProfile(string repo)
    {
        if (repo.Length > 0)
            Ui.LaunchProfiles.Remove(repo);
    }

    internal IReadOnlyDictionary<string, string> PortProfileValuesFor(string? repo)
    {
        string key = Clean(repo);
        return key.Length > 0 && PortProfileValues.TryGetValue(key, out var map) && map is not null
            ? map
            : EmptyLaunchProfile;
    }

    internal string? GetPortProfileValue(string? repo, string optionKey)
    {
        string repoKey = Clean(repo);
        string key = Clean(optionKey);
        if (repoKey.Length == 0 || key.Length == 0)
            return null;
        return PortProfileValues.TryGetValue(repoKey, out var map) && map is not null
               && map.TryGetValue(key, out string? value)
            ? value
            : null;
    }

    internal void SetPortProfileValue(string? repo, string optionKey, string? value)
    {
        string repoKey = Clean(repo);
        string key = Clean(optionKey);
        if (repoKey.Length == 0 || key.Length == 0)
            return;

        if (value is null)
        {
            if (PortProfileValues.TryGetValue(repoKey, out var existing) && existing is not null)
            {
                existing.Remove(key);
                if (existing.Count == 0)
                    PortProfileValues.Remove(repoKey);
            }
            return;
        }

        if (!PortProfileValues.TryGetValue(repoKey, out var map) || map is null)
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            PortProfileValues[repoKey] = map;
        }
        map[key] = value.Trim();
    }

    internal void ClearPortProfileValues(string? repo)
    {
        string repoKey = Clean(repo);
        if (repoKey.Length > 0)
            PortProfileValues.Remove(repoKey);
    }

    internal bool HasPortProfilePrompted(string? repo)
    {
        string repoKey = Clean(repo);
        return repoKey.Length > 0 && Ui.PortProfilePromptedRepos.Contains(repoKey);
    }

    internal void MarkPortProfilePrompted(string? repo)
    {
        string repoKey = Clean(repo);
        if (repoKey.Length > 0)
            Ui.PortProfilePromptedRepos.Add(repoKey);
    }

    internal void ClearPortProfilePrompted(string? repo)
    {
        string repoKey = Clean(repo);
        if (repoKey.Length > 0)
            Ui.PortProfilePromptedRepos.Remove(repoKey);
    }

    internal static bool SupportsRepoParamsOverride(string? repo) =>
        !string.IsNullOrWhiteSpace(repo) && !string.Equals(repo, LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase);

    internal bool HasRepoParamsOverride(string? repo) =>
        SupportsRepoParamsOverride(repo) && RepoParams.ContainsKey(repo!.Trim());

    internal LaunchParamsSettings EffectiveParamsFor(string? repo) =>
        SupportsRepoParamsOverride(repo) && RepoParams.TryGetValue(repo!.Trim(), out var custom) && custom is not null
            ? custom
            : Params;

    // Launch planning mutates only the effective parameter block. Never persist this view.
    internal LauncherSettings WithIsolatedParameters(string repo)
    {
        var copy = (LauncherSettings)MemberwiseClone();
        copy.Params = Params.Clone();
        copy.RepoParams = new(RepoParams, RepoParams.Comparer);
        if (HasRepoParamsOverride(repo)) copy.RepoParams[repo.Trim()] = EffectiveParamsFor(repo).Clone();
        return copy;
    }

    internal void SetRepoParamsOverride(string? repo, bool enabled)
    {
        if (!SupportsRepoParamsOverride(repo))
            return;
        string key = repo!.Trim();
        if (enabled)
        {
            if (!RepoParams.ContainsKey(key))
                RepoParams[key] = Params.Clone();
            SyncParamsToLaunchProfile(key);
            return;
        }
        RepoParams.Remove(key);
        SyncParamsToLaunchProfile(key);
    }

    /// <summary>把「设置 → 启动参数」和「画面参数」浮层的改动同步回当前仓库已保存的配置档。</summary>
    internal void SyncParamsToLaunchProfile(string? targetRepo = null)
    {
        string repo = (targetRepo ?? Ui.SelectedRepo).Trim();
        if (repo.Length == 0 || !Ui.LaunchProfiles.TryGetValue(repo, out var profile))
            return;

        MirrorParams(EffectiveParamsFor(repo), profile);
    }

    // Only update fields still following global defaults. Keep per-repository choices intact.
    internal void SyncFollowingProfiles(LaunchParamsSettings previous)
    {
        foreach (var (repo, profile) in Ui.LaunchProfiles)
        {
            if (HasRepoParamsOverride(repo)) continue;
            var before = new Dictionary<string, string>(profile, profile.Comparer);
            var after = new Dictionary<string, string>(profile, profile.Comparer);
            MirrorParams(previous, before);
            MirrorParams(Params, after);
            foreach (var (key, value) in after)
                if (profile[key] == before[key] && value != before[key]) profile[key] = value;
        }
    }

    private static void MirrorParams(LaunchParamsSettings p, Dictionary<string, string> profile)
    {
        if (profile.ContainsKey("resolution")) profile["resolution"] = p.Res;
        if (profile.ContainsKey("res")) profile["res"] = p.Res;
        if (profile.ContainsKey("dlss")) profile["dlss"] = p.Dlss;
        if (profile.ContainsKey("fsrQuality") && p.Dlss is "quality" or "balanced" or "performance")
            profile["fsrQuality"] = p.Dlss;
        if (profile.ContainsKey("fgType")) profile["fgType"] = p.FgType;
        if (profile.ContainsKey("framegen")) profile["framegen"] = p.Framegen.ToString(CultureInfo.InvariantCulture);
        if (profile.ContainsKey("frameGeneration")) profile["frameGeneration"] = p.Framegen > 0 ? "1" : "0";
        if (profile.ContainsKey("fps")) profile["fps"] = p.Fps.ToString(CultureInfo.InvariantCulture);
        if (profile.ContainsKey("raytracing")) profile["raytracing"] = p.RayTracing;
        if (profile.ContainsKey("textureQuality")) profile["textureQuality"] = p.TextureQuality;
        if (profile.ContainsKey("vsync")) profile["vsync"] = p.VSync;
        if (profile.ContainsKey("seriesS")) profile["seriesS"] = p.SeriesS ? "true" : "false";
        if (profile.ContainsKey("console")) profile["console"] = p.SeriesS ? "series-s" : "series-x";
    }

    /// <summary>仓库选项弹窗确认后，把与通用启动参数对应的字段回写到当前仓库生效的参数集。</summary>
    internal void SyncLaunchProfileToParams(string repo)
    {
        if (repo.Length == 0)
            return;
        if (Ui.SelectedRepo.Length > 0 && !string.Equals(Ui.SelectedRepo, repo, StringComparison.OrdinalIgnoreCase))
            return;
        if (!Ui.LaunchProfiles.TryGetValue(repo, out var profile))
            return;

        var p = EffectiveParamsFor(repo);
        if ((profile.TryGetValue("resolution", out string? res) || profile.TryGetValue("res", out res)) && res.Length > 0)
            p.Res = res switch
            {
                "1920x1080" => "1080",
                "2560x1440" => "1440",
                "3840x2160" => "4k",
                _ => res,
            };
        if ((profile.TryGetValue("dlss", out string? dlss) || profile.TryGetValue("fsrQuality", out dlss)) && dlss.Length > 0)
            p.Dlss = dlss;
        if (profile.TryGetValue("fgType", out string? fgType) && fgType.Length > 0)
            p.FgType = fgType;
        if (profile.TryGetValue("framegen", out string? fg)
            && int.TryParse(fg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int framegen))
        {
            p.Framegen = framegen;
            p.FramegenReady = framegen > 0;
        }
        else if (profile.TryGetValue("frameGeneration", out string? fgOn))
        {
            bool enabled = string.Equals(fgOn, "1", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(fgOn, "true", StringComparison.OrdinalIgnoreCase);
            p.Framegen = enabled ? Math.Max(2, p.Framegen) : 0;
            p.FramegenReady = enabled;
        }
        if (profile.TryGetValue("fps", out string? fpsText)
            && int.TryParse(fpsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
            p.Fps = fps;
        if (profile.TryGetValue("raytracing", out string? rt) && rt.Length > 0)
            p.RayTracing = rt;
        if (profile.TryGetValue("textureQuality", out string? tq) && tq.Length > 0)
            p.TextureQuality = tq;
        if (profile.TryGetValue("vsync", out string? vsync) && vsync.Length > 0)
            p.VSync = vsync;
        if (profile.TryGetValue("seriesS", out string? seriesS))
            p.SeriesS = string.Equals(seriesS, "true", StringComparison.OrdinalIgnoreCase) || seriesS == "1";
        else if (profile.TryGetValue("console", out string? console) && console.Length > 0)
            p.SeriesS = string.Equals(console, "series-s", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>这个仓库的这个版本，着色器是不是已经完整编译过（启动按钮的小闪电看它）。</summary>
    internal bool IsShaderCompiled(string repo, string version) =>
        repo.Length > 0 && version.Length > 0
        && Precompile.Compiled.TryGetValue(repo, out string? marked)
        && marked.StartsWith(version + "|", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 这个版本压根没有预编译这回事（契约里 supported=false、适配器也没有）。
    /// <para>
    /// 必须单独记一笔：不记的话「已编译」标记永远写不进去，启动按钮就永远停在
    /// 「编译着色器」，点了也只是跳过 —— 群友反馈的「卡在编译着色器进不去游戏」就是这个。
    /// 和 <see cref="Compiled"/> 分开放，是因为语义不同：一个是"跑完了"，一个是"没得跑"。
    /// </para>
    /// </summary>
    internal bool IsPrecompileUnsupported(string repo, string version) =>
        repo.Length > 0 && version.Length > 0
        && Precompile.Unsupported.TryGetValue(repo, out string? marked)
        && string.Equals(marked, version, StringComparison.OrdinalIgnoreCase);

    /// <summary>记下「这个版本没有预编译」，让启动判定不再卡在编译阶段。</summary>
    internal void MarkPrecompileUnsupported(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.Unsupported[repo] = version;
    }

    /// <summary>着色器可以直接用了：翻译完了，或者压根不需要。</summary>
    internal bool ShadersUsable(string repo, string version) =>
        IsShaderCompiled(repo, version) || IsPrecompileUnsupported(repo, version);

    internal void ResetCacheProgress()
    {
        Precompile.Compiled?.Clear();
        Precompile.PipelineWarm?.Clear();
    }

    /// <summary>预编译成功时打标，供启动按钮与后续启动判断。</summary>
    internal void MarkShaderCompiled(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.Compiled[repo] = $"{version}|{DateTime.UtcNow:o}";
    }

    /// <summary>切换版本 / 卸载后抹掉标记，避免旧标记冒充新版本的编译结果。</summary>
    internal void ForgetShaderCompiled(string repo, string version = "")
    {
        if (repo.Length == 0)
            return;
        if (version.Length == 0)
        {
            Precompile.Compiled.Remove(repo);
            // 版本未知时一并清掉「无需预热」：新版本可能就带上契约了。
            Precompile.Unsupported.Remove(repo);
            return;
        }
        if (IsShaderCompiled(repo, version))
            Precompile.Compiled.Remove(repo);
        Precompile.Unsupported.Remove(repo);
    }

    /// <summary>
    /// 管线预热最多自动尝试几次。留到 2 是因为补跑要有机会（端口要先被玩过一局才攒得出
    /// 已知管线清单），又不能无限重跑：清单还不存在时每跑一次就是几万条着色器的空转。
    /// </summary>
    internal const int PipelineWarmAttemptLimit = 2;

    // 记录格式与 Compiled 保持同一路子（"版本|…"），坏串一律当没记过：宁可多试一次，
    // 也不要因为一串手改坏的字符把管线预热永久关掉。格式与判定在 LauncherPipelineWarmup 里
    // （纯逻辑，测试工程直接编它）；这边只负责把它接到设置上。
    private static bool TryParsePipelineWarmMark(string? raw, out LauncherPipelineWarmup.WarmRecord mark) =>
        LauncherPipelineWarmup.WarmRecord.TryParse(raw, out mark);

    private static string EncodePipelineWarmMark(string version, int attempts, bool warmed,
        LauncherPipelineWarmup.IndexStamp index) =>
        new LauncherPipelineWarmup.WarmRecord(version, attempts, warmed, index).Encode();

    /// <summary>端口缓存里那本管线索引现在的指纹（大小 + 写入时间）。</summary>
    internal LauncherPipelineWarmup.IndexStamp CurrentPipelineIndex(string repo, string? pipelineDir = null) =>
        LauncherPipelineWarmup.IndexStamp.Read(pipelineDir ?? PipelineWarmupDir(repo), LauncherPipelineWarmup.IsLarpRepo(repo));

    /// <summary>上次记账时那本索引的指纹；没记过、换了版本、老格式都是 <c>Unknown</c>。</summary>
    internal LauncherPipelineWarmup.IndexStamp RecordedPipelineIndex(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return LauncherPipelineWarmup.IndexStamp.Unknown;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase)
            ? mark.Index
            : LauncherPipelineWarmup.IndexStamp.Unknown;
    }

    /// <summary>端口的管线目录（Darner/VIctory 在 <c>pipelines</c> 子目录；larp 通过 <c>LARP_PIPELINE_CACHE_DIR</c> 直接落在缓存根）。</summary>
    internal string PipelineWarmupDir(string repo, string? cacheDir = null)
    {
        cacheDir ??= LauncherPrecompile.PortCacheDir(this, repo);
        return LauncherPipelineWarmup.IsLarpRepo(repo) ? cacheDir : Path.Combine(cacheDir, "pipelines");
    }

    /// <summary>
    /// 这个仓库的这个版本，端口是不是真的产出过管线（与着色器翻译无关）。
    /// <para>
    /// 只有「打过 warm 标、且当时的索引指纹和现在一样」才算。索引变了（又玩了一局、
    /// 解锁了新管线）就不算 —— 那种情况本就该再补一次。老格式的记录没有指纹，
    /// 一律当没预热过：它们那个 warm 标就是「目录里有非空文件」这条坏判据打上去的。
    /// </para>
    /// </summary>
    internal bool IsPipelineWarm(string repo, string version, string? pipelineDir = null)
    {
        if (repo.Length == 0 || version.Length == 0)
            return false;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && mark.IsWarmFor(version, CurrentPipelineIndex(repo, pipelineDir));
    }

    /// <summary>这个版本已经自动试过几次管线预热；换版本、没记过都算 0。</summary>
    internal int PipelineWarmAttempts(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return 0;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase)
            ? mark.Attempts
            : 0;
    }

    /// <summary>
    /// 记一次尝试并返回累计次数。产出与否都要记：只记成功的话，"清单不存在 → 0 条 →
    /// 下次再跑"就是每次启动都空跑一遍几万着色器。
    /// <para>
    /// 例外：上一趟预编译开局时缓存目录里根本没有 <c>known-pipelines.bin</c>，端口因此报
    /// <c>0 pipelines known</c> —— 那是"我们把缓存指到了没有索引的目录"，属于环境问题，
    /// 不是"端口跑了一遍没产出"。额度是有限的（2 次），被环境问题吃掉之后，用户把目录
    /// 修好也不会再自动预热了，所以这种一趟不计数。
    /// </para>
    /// </summary>
    internal int RecordPipelineWarmAttempt(string repo, string version, string? pipelineDir = null, bool skipCredit = false)
    {
        if (repo.Length == 0 || version.Length == 0)
            return 0;

        if (skipCredit) return PipelineWarmAttempts(repo, version);

        var index = CurrentPipelineIndex(repo, pipelineDir);
        bool warmed = false;
        int attempts = 0;
        if (Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
            && TryParsePipelineWarmMark(raw, out var mark)
            && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase))
        {
            attempts = mark.Attempts;
            // 索引没变才保留原来的 warm 标；索引变了说明有新的管线要热，旧的 warm 不再作数
            // （留下来的话 IsPipelineWarm 会拿新索引配上老 warm，又变成「没产出也算预热过」）。
            warmed = mark.Warmed && mark.Index == index;
        }
        attempts = Math.Min(attempts + 1, 99);
        Precompile.PipelineWarm[repo] = EncodePipelineWarmMark(version, attempts, warmed, index);
        return attempts;
    }

    /// <summary>端口真的产出了管线（warm-done.txt 有内容 / 本次跑出了 host-pipelines.bin）时打标。</summary>
    internal void MarkPipelineWarmed(string repo, string version, string? pipelineDir = null)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.PipelineWarm[repo] = EncodePipelineWarmMark(version, PipelineWarmAttempts(repo, version), true,
            CurrentPipelineIndex(repo, pipelineDir));
    }


    // 旧的 EffectiveCacheDir 已删除：预编译缓存与「着色器位置」合并成同一份设置（EffectiveShaderDir）。

    internal InstalledPort? FindInstalled(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        return Installed.TryGetValue(repo, out var entry) ? entry : null;
    }

    internal void MarkInstalled(InstalledPort entry)
    {
        Installed[entry.Repo] = entry;
    }

    internal void UnmarkInstalled(string repo)
    {
        Installed.Remove(repo);
        SeenVersions.Remove(repo);
        ClearPortProfilePrompted(repo);
    }

    /// <summary>Clamp every value that came from disk or a remote document.</summary>
    internal LauncherSettings Normalize()
    {
        Schema = SchemaVersion;
        GameDir = Clean(GameDir);
        GameExe = Clean(GameExe);
        DeployRoot = Clean(DeployRoot);
        ShaderRoot = Clean(ShaderRoot);

        Params ??= new LaunchParamsSettings();
        NormalizeLaunchParams(Params);

        var cleanedRepoParams = new Dictionary<string, LaunchParamsSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (RepoParams ?? []).Take(64))
        {
            string key = Clean(entry.Key);
            if (!SupportsRepoParamsOverride(key) || entry.Value is null)
                continue;
            NormalizeLaunchParams(entry.Value);
            cleanedRepoParams[key] = entry.Value;
        }
        RepoParams = cleanedRepoParams;

        var cleanedPortProfileValues = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (PortProfileValues ?? []).Take(64))
        {
            string repoKey = Clean(entry.Key);
            if (repoKey.Length == 0 || entry.Value is null || entry.Value.Count == 0)
                continue;
            var cleanedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in entry.Value.Take(256))
            {
                string optKey = Clean(item.Key);
                if (optKey.Length > 0 && item.Value is not null)
                    cleanedValues[optKey] = item.Value.Trim();
            }
            // A short-lived upstream catalog exposed a second control for LARP_PANEL_COLOR.
            // Keep the original ten-color setting and never rename another port's own option.
            if ((repoKey.Equals("gamingwithhomie/larp", StringComparison.OrdinalIgnoreCase)
                    || repoKey.Equals("larpcity/larp", StringComparison.OrdinalIgnoreCase))
                && cleanedValues.TryGetValue("panel_color", out var oldColor)
                && oldColor is "default" or "black" or "plum" or "graphite" or "navy" or "petrol" or "forest")
            {
                cleanedValues.Remove("panel_color");
                if (oldColor != "default") cleanedValues.TryAdd("extra_panel_color", oldColor);
            }
            if (cleanedValues.Count > 0)
                cleanedPortProfileValues[repoKey] = cleanedValues;
        }
        PortProfileValues = cleanedPortProfileValues;

        Precompile ??= new PrecompileSettings();
        Precompile.SkipOnLaunchRepos = (Precompile.SkipOnLaunchRepos ?? []).Select(Clean)
            .Where(PrecompileSettings.CanSkipOnLaunch).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Precompile.CacheMode = Precompile.CacheMode is "shared" or "perPort" ? Precompile.CacheMode : "shared";
        // 旧版的预编译缓存目录是第二套设置；合并进「目录 → 着色器位置」后，
        // 着色器位置为空就沿用旧值，然后把旧字段清掉，之后只写 ShaderRoot。
        string legacyCacheDir = Clean(Precompile.CacheDir);
        if (legacyCacheDir.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(ShaderRoot))
                ShaderRoot = legacyCacheDir;
            Precompile.CacheDir = string.Empty;
        }
        Precompile.Jobs = Math.Clamp(Precompile.Jobs, 0, 256);
        Precompile.AutoPruneMaxGb = Math.Clamp(Precompile.AutoPruneMaxGb <= 0 ? 10 : Precompile.AutoPruneMaxGb, 1, 200);
        Precompile.Mode = LauncherOptionSets.PrecompileModeValues.Contains(Precompile.Mode, StringComparer.Ordinal)
            ? Precompile.Mode
            : "auto";
        Precompile.ExtraArgs = (Precompile.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();
        // 老配置里预编译是默认关闭的；只迁一次，之后用户自己的开关说了算。
        if (Precompile.DefaultsVersion < 1)
        {
            Precompile.OnLaunch = true;
            Precompile.DefaultsVersion = 1;
        }
        // v2：换版本不再清着色器缓存。老配置里这个值存的是旧默认 true，没法区分
        // 「用户特意开的」和「默认值」，所以这里一并改成 false —— 想清的用户还有旁边的
        // 「清理缓存」按钮，也不至于丢功能。
        if (Precompile.DefaultsVersion < 2)
        {
            Precompile.ClearOnVersionChange = false;
            Precompile.DefaultsVersion = 2;
        }
        // v3：以前「拿不到预编译契约」也会被打上「已编译」的标记，导致那台机器之后再也不预热。
        // 标记本身分不清真假，只能一次性全清，让每台机器下次启动重新判一次
        // （已经预热过的机器重判时缓存是全的，很快就过）。
        if (Precompile.DefaultsVersion < 3)
        {
            Precompile.Compiled?.Clear();
            Precompile.DefaultsVersion = 3;
        }
        // v4：默认缓存隔离从「按版本独立（perPort）」迁回「同仓库共用（shared）」，
        // 避免每次端口小版本升级都切到新空目录从零重编几万条管线；旧版本缓存目录保留不删，
        // 需要按版本隔离的用户仍可在「设置 → 目录」手动开启「版本隔离」。
        if (Precompile.DefaultsVersion < 4)
        {
            Precompile.CacheMode = "shared";
            // 旧记录没有缓存路径，无法证明新布局已有相同产物。仅重置状态，保留磁盘文件。
            ResetCacheProgress();
            Precompile.DefaultsVersion = 4;
        }
        Precompile.Compiled ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Precompile.Compiled.ToArray())
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
                Precompile.Compiled.Remove(entry.Key);
        }
        // 缺字段的老配置（只记过着色器翻译）在这里补成空表：启动判断会把它当成
        // "试过 0 次"，于是给一次补跑机会，再由尝试上限封顶。
        Precompile.PipelineWarm ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Precompile.PipelineWarm.ToArray())
        {
            if (!TryParsePipelineWarmMark(entry.Value, out _))
                Precompile.PipelineWarm.Remove(entry.Key);
        }

        Build ??= new BuildSettings();
        Build.SourceMode = Build.SourceMode is "auto" or "git" or "zip" ? Build.SourceMode : "auto";
        Build.Jobs = Math.Clamp(Build.Jobs, 0, 256);
        Build.TargetDir = Clean(Build.TargetDir);
        Build.Rustflags = Clean(Build.Rustflags);

        // Fixed read-only cloud sources: nothing to normalise, and a value written by an
        // older build (dashboard address, adapter manifest URL, TTL, proxy) is dropped.
        Cloud ??= new CloudSettings();

        Ui ??= new UiSettings();
        Ui.SelectedRepo = Clean(Ui.SelectedRepo);
        Ui.CustomRepositoryExecutable = Clean(Ui.CustomRepositoryExecutable);
        Ui.CustomRepositoryArguments = Ui.CustomRepositoryExecutable.Length > 0
            ? LauncherLocalRepository.NormalizeArguments(Ui.CustomRepositoryArguments)
            : [];
        Ui.SelectedVersion = Clean(Ui.SelectedVersion);
        // 认不出的语言代码当作「跟随系统」：手改坏的值既不崩，也不会把界面钉在一份不存在的词表上。
        Ui.Language = LauncherText.NormalizeLanguage(Ui.Language);
        // 启动配置：仓库键与设置键都做一次清洗，空值/空仓库整条丢掉。
        Ui.LaunchProfiles ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in Ui.LaunchProfiles.ToArray())
        {
            string repoKey = Clean(profile.Key);
            if (repoKey.Length == 0 || profile.Value is null || profile.Value.Count == 0)
            {
                Ui.LaunchProfiles.Remove(profile.Key);
                continue;
            }
            var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 组件状态按构建累积，不能挤掉后面的启动参数或截断另一构建的选择。
            static bool Component(KeyValuePair<string, string> entry) =>
                entry.Key.StartsWith("extra.", StringComparison.OrdinalIgnoreCase);
            foreach (var entry in profile.Value.Where(e => !Component(e)).Take(64)
                         .Concat(profile.Value.Where(Component).Take(2048)))
            {
                string key = Clean(entry.Key);
                string value = Clean(entry.Value);
                if (key.Length > 0 && value.Length > 0)
                    cleaned[key] = value;
            }
            Ui.LaunchProfiles.Remove(profile.Key);
            if (cleaned.Count > 0)
                Ui.LaunchProfiles[repoKey] = cleaned;
        }
        var cleanedPrompted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string repoKey in (Ui.PortProfilePromptedRepos ?? []).Take(128))
        {
            string trimmed = Clean(repoKey);
            if (trimmed.Length > 0)
                cleanedPrompted.Add(trimmed);
        }
        Ui.PortProfilePromptedRepos = cleanedPrompted;
        // 旧的 themeMode / themeAccent（壁纸取色）已随壁纸功能删除；旧文件里的键会被忽略。
        Ui.Scale = double.IsFinite(Ui.Scale) ? Math.Clamp(Ui.Scale, 0.8, 1.25) : 1;

        Launch ??= new LaunchSettings();
        var cleanedRdna4Repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string repoKey in (Launch.Rdna4DisableUpscalerRepos ?? []).Take(128))
        {
            string trimmed = Clean(repoKey);
            if (trimmed.Length > 0)
                cleanedRdna4Repos.Add(trimmed);
        }
        Launch.Rdna4DisableUpscalerRepos = cleanedRdna4Repos;
        Launch.SilentOverrides ??= new Dictionary<string, SilentOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Launch.SilentOverrides.ToArray())
        {
            if (value is null || string.IsNullOrWhiteSpace(value.Exe))
                Launch.SilentOverrides.Remove(key);
            else
                value.ArgsTemplate = (value.ArgsTemplate ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(32).ToList();
        }

        Updates ??= new UpdateSettings();
        Updates.NormalizeModePreference();
        Updates.IntervalMinutes = Math.Clamp(Updates.IntervalMinutes, 5, 1440);
        Updates.LastCheckAt = Clean(Updates.LastCheckAt);
        Updates.SkippedTag = Clean(Updates.SkippedTag);
        Updates.NotesRepo = GithubApi.IsValidRepo(Updates.NotesRepo) ? Updates.NotesRepo : "YunxiRamito/LauncherVI";
        Updates.PreferredSource = UpdateSettings.NormalizePreferredSource(Updates.PreferredSource);
        var notifiedRepoVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Updates.NotifiedRepoVersions ?? [])
        {
            string repoKey = Clean(pair.Key);
            string versionVal = Clean(pair.Value);
            if (repoKey.Length > 0 && versionVal.Length > 0 && notifiedRepoVersions.Count < 256)
                notifiedRepoVersions[repoKey] = versionVal;
        }
        Updates.NotifiedRepoVersions = notifiedRepoVersions;

        Saves ??= new SaveSettings();
        Saves.Dir = Clean(Saves.Dir);
        Saves.BackupDir = Clean(Saves.BackupDir);
        Saves.KeepBackups = Math.Clamp(Saves.KeepBackups, 0, 200);
        Saves.ActiveSlot = Clean(Saves.ActiveSlot);
        Saves.ReservedManualSlots ??= new();
        Saves.LocalSlotNotes ??= new();
        var activeSlots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Saves.ActiveSlots ?? [])
            activeSlots[pair.Key] = pair.Value ?? string.Empty;
        Saves.ActiveSlots = activeSlots;
        Saves.PendingSlotSources = new Dictionary<string, string>(
            Saves.PendingSlotSources ?? [], StringComparer.OrdinalIgnoreCase);
        Saves.PendingSlotActivations = new Dictionary<string, string>(
            Saves.PendingSlotActivations ?? [], StringComparer.OrdinalIgnoreCase);

        Clones ??= new Dictionary<string, CloneEntry>(StringComparer.OrdinalIgnoreCase);
        Installed ??= new Dictionary<string, InstalledPort>(StringComparer.OrdinalIgnoreCase);
        SeenVersions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Stats ??= new LaunchStats();
        var lastLaunched = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (repo, directory) in Stats.LastLaunchedDirectories ?? [])
            if (!string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(directory) &&
                Path.IsPathFullyQualified(directory))
                lastLaunched[repo] = directory;
        Stats.LastLaunchedDirectories = lastLaunched;

        Notifications ??= new();
        Notifications.Switches ??= new();
        Notifications.Volume = Math.Clamp(Notifications.Volume, 0, 100);
        CrashDumps ??= new CrashDumpSettings();
        CrashDumps.RetentionDays = Math.Clamp(
            CrashDumps.RetentionDays <= 0 ? CrashDumpSettings.DefaultRetentionDays : CrashDumps.RetentionDays,
            CrashDumpSettings.MinRetentionDays, CrashDumpSettings.MaxRetentionDays);
        CrashDumps.MaxTotalMb = Math.Clamp(
            CrashDumps.MaxTotalMb <= 0 ? CrashDumpSettings.DefaultMaxTotalMb : CrashDumps.MaxTotalMb,
            CrashDumpSettings.MinMaxTotalMb, CrashDumpSettings.MaxMaxTotalMb);
        Telemetry ??= new TelemetrySettings();
        WelcomeSeen ??= new();
        string consent = Clean(Telemetry.ConsentState).ToLowerInvariant();
        Telemetry.ConsentState = consent is "accepted" or "declined" or "unset" ? consent : "unset";
        Telemetry.ConsentVersion = Math.Clamp(Telemetry.ConsentVersion, 0, 1000);

        foreach (var (repo, entry) in Installed.ToArray())
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.PortDir))
                Installed.Remove(repo);
            else if (!string.Equals(entry.Repo, repo, StringComparison.Ordinal))
                entry.Repo = repo;
        }
        return this;
    }

    private static void NormalizeLaunchParams(LaunchParamsSettings p)
    {
        // 白名单与 UI 选项集统一由 LauncherOptionSets 提供：两处各写一份是「界面选了
        // 却保存不上」这类静默改写的根源（例如 UI 的 off / full / fast 曾被这里抹回
        // auto）。res 的旧值（1080/900/720/空串）也一并收敛到契约内的 1440。
        p.Res = LauncherOptionSets.ResValues.Contains(Clean(p.Res), StringComparer.Ordinal)
            ? Clean(p.Res)
            : "1440";
        p.Dlss = LauncherOptionSets.DlssValues.Contains(p.Dlss, StringComparer.Ordinal) ? p.Dlss : "quality";
        p.Framegen = Math.Clamp(p.Framegen, 0, 6);
        p.FgType = LauncherOptionSets.FgTypeValues.Contains(p.FgType, StringComparer.Ordinal) ? p.FgType : "auto";
        p.RayTracing = LauncherOptionSets.RayTracingValues.Contains(p.RayTracing, StringComparer.Ordinal) ? p.RayTracing : "off";
        p.TextureQuality = LauncherOptionSets.TextureQualityValues.Contains(p.TextureQuality, StringComparer.Ordinal) ? p.TextureQuality : "high";
        p.VSync = LauncherOptionSets.VSyncValues.Contains(p.VSync, StringComparer.Ordinal) ? p.VSync : "off";
        p.Fps = Math.Clamp(p.Fps <= 0 ? 1000 : p.Fps, 30, 1000);
        p.ExtraSets = (p.ExtraSets ?? []).Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .Take(64).ToList();
        foreach (var entry in p.ExtraSets)
        {
            entry.Name = Clean(entry.Name);
            entry.Value = string.IsNullOrWhiteSpace(entry.Value) ? "1" : Clean(entry.Value);
        }
        p.ExtraArgs = (p.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();
    }

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;
}

/// <summary>Load / save <see cref="LauncherSettings"/> with atomic replacement.</summary>
internal static partial class LauncherSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        MaxDepth = 32,
    };

    private static readonly object Gate = new();
    private static LauncherSettings? _cached;
    private static TelemetrySettings? _pendingWithdrawal;
    private static string WithdrawalFile => LauncherPaths.SettingsFile + ".scout-withdrawal";

    // Stable releases can leave this refusal beside the same settings file.
    private static string LegacyWithdrawalFile => LauncherPaths.SettingsFile + ".scout-off";

    // Always take Gate first. The named mutex is recursive on the owning thread:
    // migration and verified replacements can synchronously call Load / Save.
    private static string DiskKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.GetFullPath(LauncherPaths.SettingsFile).ToUpperInvariant())));

    private sealed class DiskLease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    private static DiskLease? EnterDisk(bool wait = true)
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, @"Global\LauncherVI.Settings." + DiskKey);
            try
            {
                if (mutex.WaitOne(wait ? TimeSpan.FromSeconds(3) : TimeSpan.Zero)) return new(mutex);
            }
            catch (AbandonedMutexException) { return new(mutex); } // Acquired. Recheck disk as usual.
            LauncherLog.Write("settings", "等待设置写锁超时");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            LauncherLog.Write("settings", $"无法获取设置写锁：{error.GetType().Name}");
        }
        mutex?.Dispose();
        return null;
    }

    // Keep a volatile stop signal for other running launchers even if the entire
    // data directory refuses writes. Windows releases it with the last handle.
    private static EventWaitHandle? _stopScout;
    private static string? _signalPath;

    private static void OpenScoutSignal()
    {
        if (!OperatingSystem.IsWindows() || _signalPath == LauncherPaths.SettingsFile) return;
        _signalPath = null;
        _stopScout?.Dispose();
        _stopScout = null;
        try
        {
            _stopScout = new EventWaitHandle(_pendingWithdrawal is not null, EventResetMode.ManualReset,
                @"Global\LauncherVI.ScoutOff." + DiskKey);
            _signalPath = LauncherPaths.SettingsFile;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            LauncherLog.Write("settings", $"无法打开星探停采信号：{error.GetType().Name}");
        }
    }

    private static void SuppressGrant(LauncherSettings settings)
    {
        if (settings.Telemetry.ConsentState == "accepted" && _stopScout?.WaitOne(0) == true)
            settings.Telemetry = Withdrawal(0);
    }

    internal static LauncherSettings Current
    {
        get
        {
            lock (Gate)
            {
                _cached ??= Load();
                SuppressGrant(_cached);
                return _cached;
            }
        }
    }

    internal static (string Repo, string Version)[] InstalledVersionsForUpdate()
    {
        lock (Gate)
            return Current.Installed
                .Where(pair => !pair.Value.IsAdopted && !pair.Value.IsBuilt && !string.IsNullOrWhiteSpace(pair.Value.Version))
                .Select(pair => (pair.Key, pair.Value.Version)).ToArray();
    }

    internal static LauncherSettings Load(bool persistMigration = true)
    {
        lock (Gate)
        {
            using var lease = EnterDisk();
            OpenScoutSignal();
            if (lease is null) return new LauncherSettings().Normalize();
            var settings = ReadDocument(persistMigration);
            if (PendingWithdrawal() is { } refusal) settings.Telemetry = refusal with { };
            SuppressGrant(settings);
            return settings;
        }
    }

    private static TelemetrySettings? PendingWithdrawal()
    {
        if (_pendingWithdrawal is not null)
        {
            // Only a successfully persisted explicit grant resets the shared signal.
            // A queued retry from before that choice must not revoke it again.
            if (_stopScout?.WaitOne(0) != false) return _pendingWithdrawal;
            _pendingWithdrawal = null;
            if (_cached?.Telemetry.ConsentState == "declined") _cached.Telemetry = Withdrawal(0);
        }
        foreach (string path in new[] { WithdrawalFile, LegacyWithdrawalFile })
        {
            try
            {
                string text = File.ReadAllText(path);
                return Withdrawal(long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long uid) ? uid : 0);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Withdrawal(0); // An unreadable refusal cannot authorize an account operation.
            }
        }
        return null;
    }

    private static LauncherSettings ReadDocument(bool persistMigration, bool strict = false)
    {
        try
        {
            if (strict || File.Exists(LauncherPaths.SettingsFile))
            {
                string text = File.ReadAllText(LauncherPaths.SettingsFile);
                var parsed = JsonSerializer.Deserialize<LauncherSettings>(text, Json);
                if (parsed is not null)
                {
                    // Normalize 里挂着 v1/v2/v3 的迁移。以前它只改内存、不落盘，
                    // 于是「只迁一次」实际是「每次启动都重跑」——v3 那次会清 Compiled 标记，
                    // 只要中间任何一次 Save 失败，用户就永久回到「每次启动重新编译着色器」。
                    int defaultsVersionBefore = parsed.Precompile?.DefaultsVersion ?? 0;
                    bool migrateUpdateMode = parsed.Updates is { IndependentMode: false };
                    var settings = parsed.Normalize();
                    settings.DiskRevision = text;
                    if (persistMigration && settings.LauncherGeneration <= LauncherSettings.CurrentGeneration && (settings.Precompile.DefaultsVersion != defaultsVersionBefore || migrateUpdateMode)
                        && LauncherSettingsStore.Save(settings))
                    {
                        LauncherLog.Write("settings",
                            $"设置迁移已落盘（预编译默认值版本 {defaultsVersionBefore} → {settings.Precompile.DefaultsVersion}，更新方式分离={migrateUpdateMode}）");
                    }
                    // 旧布局按版本分的缓存留在 <数据目录>\ports\<端口>\<版本>\home\cache 里白占地方。
                    // 这里只在日志里报一句"发现可清理的 N 份 / X"（后台线程量大小），绝不自动删：
                    // 清理入口是设置 → 通用 → 旧版缓存，用户点了才动磁盘。
                    if (persistMigration) LauncherPrecompile.LogOldCacheHint(settings);
                    return settings;
                }
                if (strict) throw new JsonException();
            }
            else
            {
                // Only new installs need the full setup. Upgrades check individual topics.
                return new LauncherSettings { WelcomePending = true }.Normalize();
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
        {
            if (strict) throw;
            LauncherLog.Write("settings", $"读取设置失败，改用默认值：{error.Message}");
            if (persistMigration && error is JsonException) QuarantineCorruptSettings();
        }
        return new LauncherSettings().Normalize();
    }

    /// <summary>
    /// 设置文件解析失败时先把它改名留档，避免随后任意一次 Save 用默认值覆盖掉用户的配置。
    /// 改名失败也只是记日志，读取仍然回落到默认值。
    /// </summary>
    private static void QuarantineCorruptSettings()
    {
        try
        {
            if (!File.Exists(LauncherPaths.SettingsFile))
                return;

            string backup = LauncherPaths.SettingsFile
                + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            File.Move(LauncherPaths.SettingsFile, backup, overwrite: true);
            LauncherLog.Write("settings", $"已把损坏的设置文件留档为 {Path.GetFileName(backup)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LauncherLog.Write("settings", $"损坏设置留档失败：{error.Message}");
        }
    }

    /// <summary>Serialize directory replacement and registration with other settings writes.</summary>
    internal static void SaveInstallation(InstalledPort entry, string? stagedDirectory = null)
    {
        lock (Gate)
        {
            void Register()
            {
                var settings = Current;
                var previous = settings.FindInstalled(entry.Repo);
                settings.MarkInstalled(entry);
                try
                {
                    if (!Save(settings))
                        throw new IOException("无法保存安装登记，请检查磁盘空间和设置文件的写入权限");
                }
                catch
                {
                    // UnmarkInstalled also deletes version and profile preferences.
                    if (previous is null)
                        settings.Installed.Remove(entry.Repo);
                    else
                        settings.MarkInstalled(previous);
                    throw;
                }
            }

            if (stagedDirectory is null)
                Register();
            else
                LauncherPaths.ReplaceDirectory(stagedDirectory, entry.PortDir, Register);
        }
    }

    internal static bool TryRecordLaunch() => TryCommit(draft =>
    {
        draft.Stats.Launches++;
        draft.Stats.LastLaunchAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
        return true;
    }, (live, draft) =>
    {
        live.Stats.Launches = draft.Stats.Launches;
        live.Stats.LastLaunchAt = draft.Stats.LastLaunchAt;
    });

    internal static void RecordLaunchedDirectory(string repo, string directory)
    {
        if (string.IsNullOrWhiteSpace(repo) || !Path.IsPathFullyQualified(directory)) return;
        if (string.Equals(Current.Stats.LastLaunchedDirectory(repo), directory, StringComparison.OrdinalIgnoreCase))
            return;
        if (!TryCommit(draft =>
        {
            draft.Stats.LastLaunchedDirectories[repo] = directory;
            return true;
        }, (live, draft) => live.Stats.LastLaunchedDirectories =
            new(draft.Stats.LastLaunchedDirectories, StringComparer.OrdinalIgnoreCase)))
            LauncherLog.Write("launch", "未能保存最近启动目录，保留上一次登记。");
    }

    // Callbacks must be synchronous, in-memory operations. Only the named fields
    // are published, preserving live UI references and unrelated pending edits.
    internal static bool TryCommit(Func<LauncherSettings, bool> edit,
        Action<LauncherSettings, LauncherSettings> publish) => Commit(edit, publish, explicitGrant: false);

    private static bool Commit(Func<LauncherSettings, bool> edit,
        Action<LauncherSettings, LauncherSettings> publish, bool explicitGrant)
    {
        lock (Gate)
        {
            var live = Current;
            using var lease = EnterDisk();
            if (lease is null) return false;
            // The UI may already have mutated a slider or text field whose own
            // debounce has not expired. Start from the last committed document.
            var draft = live.DiskRevision is { } saved
                ? JsonSerializer.Deserialize<LauncherSettings>(saved, Json)!.Normalize()
                : new LauncherSettings { WelcomePending = live.WelcomePending }.Normalize();
            if (PendingWithdrawal() is { } refusal) draft.Telemetry = refusal with { };
            SuppressGrant(draft);
            if (!edit(draft)) return false;
            // Normalize drops installations with no directory. Never report success
            // and then ask a registration callback to publish a missing entry.
            if (draft.Installed.Values.Any(port => string.IsNullOrWhiteSpace(port?.PortDir))) return false;
            draft.Normalize();
            if (!TryWrite(live, draft, explicitGrant)) return false;
            if (draft.Telemetry.ConsentState == "declined" && live.Telemetry.ConsentState != "declined")
                live.Telemetry = draft.Telemetry;
            publish(live, draft);
            return true;
        }
    }

    private static string? ReadRevision()
    {
        try { return File.ReadAllText(LauncherPaths.SettingsFile); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // The desktop host adds the v2 upgrade guard. Isolated engine tools link this store alone.
    static partial void ProtectUpgrade(string previous);

    // Caller holds both locks through comparison, atomic replacement and publication.
    // A newly constructed document can create a file, never blindly replace one.
    private static bool TryWrite(LauncherSettings owner, LauncherSettings document, bool explicitGrant = false)
    {
        try
        {
            // Do not serialize a newer document through an older, lossy model, even on reset.
            if (owner.LauncherGeneration > LauncherSettings.CurrentGeneration ||
                document.LauncherGeneration > LauncherSettings.CurrentGeneration) return false;
            if (!explicitGrant && document.Telemetry.ConsentState == "accepted" &&
                (PendingWithdrawal() is not null || _stopScout?.WaitOne(0) == true)) return false;
            if (owner.LauncherGeneration < LauncherSettings.CurrentGeneration && owner.DiskRevision is { } previous)
            {
                if (ReadRevision() != previous) return false;
                ProtectUpgrade(previous);
            }
            int originalGeneration = document.LauncherGeneration;
            string text;
            try
            {
                document.LauncherGeneration = Math.Max(LauncherSettings.CurrentGeneration, owner.LauncherGeneration);
                text = JsonSerializer.Serialize(document, Json);
            }
            finally
            {
                document.LauncherGeneration = originalGeneration;
            }
            if (ReadRevision() != owner.DiskRevision)
            {
                LauncherLog.Write("settings", "设置文件已被其他操作修改，请重新载入后重试");
                return false;
            }
            LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, text);
            owner.DiskRevision = text;
            owner.LauncherGeneration = Math.Max(LauncherSettings.CurrentGeneration, owner.LauncherGeneration);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LauncherLog.Write("settings", $"写入设置失败：{error.Message}");
            return false;
        }
    }

    internal static bool Save(LauncherSettings settings)
    {
        lock (Gate)
        {
            using var lease = EnterDisk();
            if (lease is null) return false;
            OpenScoutSignal();
            settings.Normalize();
            if (PendingWithdrawal() is { } refusal) settings.Telemetry = refusal with { };
            SuppressGrant(settings);
            if (!TryWrite(settings, settings)) return false;
            _cached = settings;
            return true;
        }
    }

    private static TelemetrySettings Withdrawal(long uid) => new()
    {
        ConsentState = "declined", ConsentVersion = 2, StarScoutSyncUid = uid,
        StarScoutChoicePending = uid > 0,
    };

    internal static bool TrySetScoutConsent(bool accepted, bool initialPrompt, long uid) =>
        CommitScoutChoice(accepted, initialPrompt, uid) == ScoutChoiceSave.Saved;

    internal static ScoutChoiceSave CommitScoutChoice(bool accepted, bool initialPrompt, long uid)
    {
        lock (Gate)
        {
            var live = Current;
            if (!accepted)
            {
                _pendingWithdrawal = Withdrawal(initialPrompt ? 0 : uid);
                live.Telemetry = _pendingWithdrawal with { };
                _stopScout?.Set();
                return RetryScoutWithdrawal();
            }

            using var lease = EnterDisk();
            if (lease is null) return ScoutChoiceSave.Failed;
            // Retire any marker only after a durable decline. A failed delete or
            // failed subsequent grant must leave collection off, even on restart.
            if (PendingWithdrawal() is not null && RetryScoutWithdrawal() != ScoutChoiceSave.Saved)
                return ScoutChoiceSave.Failed;
            if (!Commit(draft =>
            {
                draft.Telemetry = new TelemetrySettings { ConsentState = "accepted", ConsentVersion = 2,
                    GrantRevision = Guid.NewGuid(), StarScoutSyncUid = uid, StarScoutChoicePending = true };
                return true;
            }, (current, draft) => current.Telemetry = draft.Telemetry, explicitGrant: true))
                return ScoutChoiceSave.Failed;
            _stopScout?.Reset();
            return ScoutChoiceSave.Saved;
        }
    }

    internal static ScoutChoiceSave RetryScoutWithdrawal()
    {
        lock (Gate)
        {
            using var lease = EnterDisk();
            if (lease is null) return ScoutChoiceSave.Failed;
            OpenScoutSignal();
            if (PendingWithdrawal() is not { } refusal) return ScoutChoiceSave.Saved;
            _stopScout?.Set();

            var live = Current;
            live.Telemetry = refusal with { };
            try
            {
                // A concurrent save may have changed unrelated fields. Patch only
                // telemetry, retaining unknown keys and the live UI's unsaved edits.
                string? revision = ReadRevision();
                var root = revision is null
                    ? JsonSerializer.SerializeToNode(new LauncherSettings { WelcomePending = live.WelcomePending }.Normalize(), Json)!.AsObject()
                    : System.Text.Json.Nodes.JsonNode.Parse(revision,
                        new System.Text.Json.Nodes.JsonNodeOptions { PropertyNameCaseInsensitive = true })?.AsObject()
                        ?? throw new JsonException();
                root["telemetry"] = JsonSerializer.SerializeToNode(refusal, Json);
                string text = root.ToJsonString(Json);
                if (revision != ReadRevision()) throw new IOException("Settings changed during withdrawal");
                if (revision != text) LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, text);
                // Do not certify a stale whole-document cache as current.
                if (live.DiskRevision == revision) live.DiskRevision = text;
                _pendingWithdrawal = null;
                File.Delete(WithdrawalFile);
                File.Delete(LegacyWithdrawalFile);
                return ScoutChoiceSave.Saved;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or ArgumentException)
            {
                LauncherLog.Write("settings", $"未能完成星探撤回保存：{error.GetType().Name}");
            }
            if (_pendingWithdrawal is null) return ScoutChoiceSave.MarkerOnly;
            try
            {
                LauncherPaths.WriteAllTextAtomic(WithdrawalFile, refusal.StarScoutSyncUid.ToString(CultureInfo.InvariantCulture));
                _pendingWithdrawal = null;
                return ScoutChoiceSave.MarkerOnly;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("settings", $"星探撤回仅在本次运行生效：{error.GetType().Name}");
                return ScoutChoiceSave.Failed;
            }
        }
    }

    /// <summary>Re-read from disk (used after an external edit).</summary>
    // A live reload must never substitute defaults or block behind an unrelated writer.
    internal static LauncherSettings ReloadLive()
    {
        if (!Monitor.TryEnter(Gate)) throw new IOException("Settings busy");
        try
        {
            using var lease = EnterDisk(wait: false) ?? throw new IOException("Settings busy");
            OpenScoutSignal();
            var settings = ReadDocument(persistMigration: false, strict: true);
            if (PendingWithdrawal() is { } refusal) settings.Telemetry = refusal with { };
            SuppressGrant(settings);
            return _cached = settings;
        }
        finally { Monitor.Exit(Gate); }
    }

    internal static LauncherSettings Reload()
    {
        lock (Gate)
        {
            using var lease = EnterDisk();
            if (lease is null) return _cached ?? new LauncherSettings().Normalize();
            return _cached = Load();
        }
    }

    // Serialize a verified on-disk replacement with normal saves, including the final
    // fingerprint comparison. Invalidate the cache only when replacement succeeded.
    internal static bool TryReplaceSettings(Func<bool> replace)
    {
        lock (Gate)
        {
            using var lease = EnterDisk();
            if (lease is null || PendingWithdrawal() is not null) return false;
            try
            {
                if (_cached is { } expected && ReadRevision() != expected.DiskRevision) return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
            if (!replace()) return false;
            _cached = null;
            return true;
        }
    }

    internal static LauncherSettings Reset()
    {
        lock (Gate)
        {
            if (Current.LauncherGeneration > LauncherSettings.CurrentGeneration) return Current;
            var fresh = new LauncherSettings { DiskRevision = Current.DiskRevision }.Normalize();
            return Save(fresh) ? fresh : Current;
        }
    }
}
