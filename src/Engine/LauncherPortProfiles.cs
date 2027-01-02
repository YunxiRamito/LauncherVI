using System.Collections.Frozen;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal readonly record struct PortThemeContext(bool IsDark, string AccentId, string AccentHex);

internal sealed class PortProfileChoice
{
    internal string Value { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();

    internal string Label(string locale) => LauncherPortProfiles.Localize(Labels, locale, Value);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
}

internal sealed class PortOptionCondition
{
    internal string Key { get; init; } = string.Empty;
    internal string? EqualsValue { get; init; }
    internal string? NotEqualsValue { get; init; }
    internal bool? Truthy { get; init; }
}

internal sealed class PortProfileOption
{
    internal string Key { get; init; } = string.Empty;
    internal string Kind { get; init; } = "select";
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Placeholders { get; init; } = new Dictionary<string, string>();
    internal string DefaultValue { get; init; } = string.Empty;
    internal string DefaultAlias { get; init; } = string.Empty;
    internal IReadOnlyList<PortProfileChoice> Choices { get; init; } = [];
    internal double? Min { get; init; }
    internal double? Max { get; init; }
    internal double? Step { get; init; }
    internal string Unit { get; init; } = string.Empty;
    internal bool Nullable { get; init; }
    internal bool Advanced { get; init; }
    internal bool AtLaunch { get; init; }
    internal bool FirstLaunch { get; init; }
    internal string PathMode { get; init; } = string.Empty;
    internal string Target { get; init; } = "ini";
    internal string Section { get; init; } = string.Empty;
    internal string TargetKey { get; init; } = string.Empty;
    internal string SidecarId { get; init; } = string.Empty;
    internal string CliFlag { get; init; } = string.Empty;
    internal IReadOnlyList<string> CliArgs { get; init; } = [];
    internal string CliValueTemplate { get; init; } = "{value}";
    internal bool CliSeparateValue { get; init; } = true;
    internal string EmitWhen { get; init; } = "nonDefault";
    internal string EnvTrueValue { get; init; } = "1";
    internal string EnvFalseValue { get; init; } = "0";
    internal string EnvJoinSeparator { get; init; } = string.Empty;
    internal string EnvJoinToken { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> CompanionEnv { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, string> ValueMap { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    internal string SpecialRule { get; init; } = string.Empty;
    internal string Layout { get; init; } = string.Empty;
    internal PortOptionCondition? DependsOn { get; init; }

    internal bool IsIniBacked => Target is "ini" or "controls-ini";

    internal string Label(string locale) => LauncherPortProfiles.Localize(Labels, locale, Key);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
    internal string Placeholder(string locale) => LauncherPortProfiles.Localize(Placeholders, locale);
}

internal sealed class PortProfileSection
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal bool Collapsible { get; init; }
    internal bool DefaultExpanded { get; init; } = true;
    internal IReadOnlyList<PortProfileOption> Options { get; init; } = [];

    internal string Title(string locale) => LauncherPortProfiles.Localize(Titles, locale, Id);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
}

internal sealed class PortProfilePage
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal string IconGlyph { get; init; } = "\uE713";
    internal bool Searchable { get; init; }
    internal bool FirstLaunch { get; init; }
    internal IReadOnlyList<PortProfileSection> Sections { get; init; } = [];

    internal string Title(string locale) => LauncherPortProfiles.Localize(Titles, locale, Id);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
}

internal sealed class PortIniStorageSpec
{
    internal string RelativePath { get; init; } = string.Empty;
    internal string BaseDir { get; init; } = string.Empty;
    internal IReadOnlyList<string> FallbackPaths { get; init; } = [];
    internal string DefaultKeyword { get; init; } = "default";
    internal bool ElideDefault { get; init; } = true;
    internal bool Sectionless { get; init; }
    internal string Delimiter { get; init; } = " = ";
    internal string KeysSection { get; init; } = string.Empty;
    internal string EnvVar { get; init; } = string.Empty;
    internal string EnabledByOption { get; init; } = string.Empty;
    internal string UnboundToken { get; init; } = "none";
    internal IReadOnlyList<string> Sections { get; init; } = [];
}

internal sealed class PortThemeSyncSpec
{
    internal string EnvVar { get; init; } = string.Empty;
    internal string EnabledByOption { get; init; } = string.Empty;
    internal string DefaultValue { get; init; } = string.Empty;
    internal bool AppendAccent { get; init; }
    internal IReadOnlyDictionary<string, string> Map { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PortProfileSidecar
{
    internal string Id { get; init; } = string.Empty;
    internal string RelativePath { get; init; } = string.Empty;
    internal string BaseDir { get; init; } = "installDir";
    internal string Section { get; init; } = string.Empty;
    internal string Delimiter { get; init; } = "=";
    internal string EnabledByOption { get; init; } = string.Empty;
    internal string RequireFile { get; init; } = string.Empty;
    internal bool OnlyIfExists { get; init; }
    internal IReadOnlyDictionary<string, string> StaticEntries { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyDictionary<string, string> SyncFromOptions { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PortProfileStorage
{
    internal string DataLayout { get; init; } = "direct";
    internal string TitleId { get; init; } = LauncherPortIniStore.DefaultTitleId;
    internal PortIniStorageSpec? SettingsIni { get; init; }
    internal PortIniStorageSpec? ControlsIni { get; init; }
    internal PortThemeSyncSpec? ThemeSync { get; init; }
    internal IReadOnlyList<PortProfileSidecar> Sidecars { get; init; } = [];
}

internal sealed class PortKeybindAction
{
    internal string Key { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal string DefaultBinding { get; init; } = string.Empty;
    internal string DefaultSecondary { get; init; } = string.Empty;
    internal string Section { get; init; } = string.Empty;
    internal bool WriteNoneWhenEmpty { get; init; }

    internal string Label(string locale) => LauncherPortProfiles.Localize(Labels, locale, Key);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
}

internal sealed class PortKeybindGroup
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<PortKeybindAction> Actions { get; init; } = [];

    internal string Label(string locale) => LauncherPortProfiles.Localize(Labels, locale, Id);
}

internal sealed class PortKeybindSchema
{
    internal bool DualSlot { get; init; }
    internal IReadOnlyList<PortProfileOption> Settings { get; init; } = [];
    internal IReadOnlyList<PortKeybindGroup> Groups { get; init; } = [];
}

internal sealed class PortLaunchProfile
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyList<string> MatchRepos { get; init; } = [];
    internal IReadOnlyList<string> MatchPatterns { get; init; } = [];
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Badges { get; init; } = new Dictionary<string, string>();
    internal PortProfileStorage Storage { get; init; } = new();
    internal PortKeybindSchema? KeybindSchema { get; init; }
    internal IReadOnlyList<PortProfilePage> Pages { get; init; } = [];

    /// <summary>
    /// Optional sidecar start/stop rule. It used to be a hard-coded "vodka-mfg" branch in this
    /// file (62 lines of port-specific strings: env keys, DLL paths, the exclusive option, the
    /// XeSS multiplier table). The logic stays here, but every port-specific string now comes
    /// from this data — a second port with the same shape changes JSON, not C#.
    /// </summary>
    internal PortSidecarRule? SidecarRule { get; init; }

    internal string Title(string locale) => LauncherPortProfiles.Localize(Titles, locale, Id);
    internal string Description(string locale) => LauncherPortProfiles.Localize(Descriptions, locale);
    internal string Badge(string locale) => LauncherPortProfiles.Localize(Badges, locale);

    internal IEnumerable<PortProfileOption> AllOptions()
    {
        foreach (PortProfilePage page in Pages)
            foreach (PortProfileSection section in page.Sections)
                foreach (PortProfileOption option in section.Options)
                    yield return option;
    }

    internal PortProfileOption? FindOption(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        string trimmed = key.Trim();
        foreach (PortProfileOption option in AllOptions())
        {
            if (string.Equals(option.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                return option;
        }
        if (KeybindSchema is not null)
        {
            foreach (PortProfileOption setting in KeybindSchema.Settings)
            {
                if (string.Equals(setting.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                    return setting;
            }
        }
        return null;
    }

    internal IReadOnlyList<PortProfileOption> FirstLaunchOptions()
    {
        var flagged = new List<PortProfileOption>();
        foreach (PortProfileOption option in AllOptions())
        {
            if (option.FirstLaunch && !string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                flagged.Add(option);
        }
        if (flagged.Count > 0)
            return flagged;

        foreach (PortProfilePage page in Pages.Where(p => p.FirstLaunch))
        {
            foreach (PortProfileSection section in page.Sections)
            {
                foreach (PortProfileOption option in section.Options)
                {
                    if (!option.Advanced && !string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                        flagged.Add(option);
                    if (flagged.Count >= 8)
                        return flagged;
                }
            }
        }
        return flagged;
    }

    internal PortProfileSidecar? FindSidecar(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        string trimmed = id.Trim();
        return Storage.Sidecars.FirstOrDefault(s => string.Equals(s.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Sidecar 启停规则的数据形态（目前只有 <c>kind: "mfg"</c> 一种实现）。
///
/// 目的：把「依赖哪些文件、被哪个选项排斥、映射哪个环境变量」从 C# 字符串里搬出来。
/// </summary>
internal sealed class PortSidecarRule
{
    internal string Kind { get; init; } = string.Empty;
    internal string DllOption { get; init; } = string.Empty;
    internal string DefaultDll { get; init; } = string.Empty;
    internal string Interposer { get; init; } = string.Empty;
    internal string ExclusiveOption { get; init; } = string.Empty;
    internal string EnvKey { get; init; } = string.Empty;
    internal string XessEnvKey { get; init; } = string.Empty;
    internal string XessSection { get; init; } = "picture";
    internal string XessGeneratorKey { get; init; } = "frame_generator";
    internal string XessGenerationKey { get; init; } = "frame_generation";
    internal IReadOnlyDictionary<string, string> XessMultipliers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>云端专项配置档（<c>launch-profiles.json</c>）轻量条件刷新结果。</summary>
internal sealed record PortProfileCatalogRefreshResult(
    bool Updated,
    bool NotModified,
    bool UsedFallback,
    int ProfileCount,
    string? Error);

/// <summary>
/// 数据驱动的端口专项启动配置档引擎。
/// 优先加载云端同步到本地缓存的 <c>launch-profiles-cache.json</c>（当其仍匹配当前安装包内置基线哈希时），
/// 否则回退到内嵌 <c>launch-profiles.json.gz</c>；并支持按仓库或 <c>repos.json</c>/<c>version.json</c>
/// 的 <c>launchProfile</c> 声明解析配置档、计算有效值与修改数，以及将非 INI 选项以「仅覆盖」方式合成到 <see cref="LaunchPlan"/>。
/// 未命中任何配置档的仓库一律返回 <c>null</c>，确保经典界面与启动行为 100% 不变。
/// </summary>
internal static class LauncherPortProfiles
{
    internal const string ResourceName = "LauncherVI.PortProfiles";
    internal const string CloudCatalogUrl = "https://api.ramirinko.top/launch-profiles.json";
    internal const string CloudCatalogUrlVariable = "LAUNCHER_PORT_PROFILES_URL";
    internal static readonly TimeSpan DefaultCloudRefreshTimeout = TimeSpan.FromSeconds(4);

    private const string CacheFileName = "launch-profiles-cache.json";
    private const string CacheMetaFileName = "launch-profiles-cache.meta.json";

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static IReadOnlyList<PortLaunchProfile>? _builtIn;
    private static string? _activeEtag;
    private static string? _activeContentHash;
    private static string? _bundledHash;
    private static string? _cacheDirOverride;
    private static DateTime _lastAutoRefreshUtc = DateTime.MinValue;

    /// <summary>云端 <c>launch-profiles.json</c> 校验通过并热替换内存配置档后触发。</summary>
    internal static event EventHandler? CloudCatalogUpdated;

    internal static IReadOnlyList<PortLaunchProfile> BuiltInProfiles
    {
        get
        {
            lock (Gate)
                return _builtIn ??= LoadInitialProfilesLocked();
        }
    }

    // Searching before the first normal profile load must neither open the user's
    // cache nor mark the bundled catalog as authoritative for subsequent launches.
    private static IReadOnlyList<PortLaunchProfile>? _embeddedForSearch;
    internal static IReadOnlyList<PortLaunchProfile> ProfilesForSearch
    {
        get
        {
            lock (Gate)
            {
                if (_builtIn is not null) return _builtIn;
                if (_embeddedForSearch is not null) return _embeddedForSearch;
                var embedded = ReadEmbeddedCatalog();
                _bundledHash = BundledHash(embedded);
                return _embeddedForSearch = ParseEmbeddedCatalog(embedded);
            }
        }
    }

    internal static bool IsBooleanKind(string? kind) =>
        string.Equals(kind, "toggle", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "checkbox", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldAutoRefreshCloud(TimeSpan minInterval)
    {
        lock (Gate)
            return DateTime.UtcNow - _lastAutoRefreshUtc >= minInterval;
    }

    internal static string ResolveCloudCatalogUrl(string? explicitUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            return explicitUrl.Trim();
        string configured = AllowCatalogOverride
            ? Environment.GetEnvironmentVariable(CloudCatalogUrlVariable)?.Trim() ?? string.Empty
            : string.Empty;
        return configured.Length > 0 ? configured : CloudCatalogUrl;
    }

    private static bool AllowCatalogOverride
    {
        get
        {
            string? flag = Environment.GetEnvironmentVariable("LAUNCHER_ALLOW_CATALOG_OVERRIDE");
#if DEBUG
            return flag != "0";
#else
            return flag == "1";
#endif
        }
    }

    private static string ActiveCacheDir =>
        !string.IsNullOrWhiteSpace(_cacheDirOverride) ? _cacheDirOverride! : LauncherPaths.DataDir;

    internal static void ResetCatalogStateForTesting(string? cacheDir = null)
    {
        lock (Gate)
        {
            _builtIn = null;
            _embeddedForSearch = null;
            _activeEtag = null;
            _activeContentHash = null;
            _bundledHash = null;
            _cacheDirOverride = cacheDir;
            _lastAutoRefreshUtc = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 向云端 <c>launch-profiles.json</c> 做轻量条件对比（携带 <c>If-None-Match</c> 与短超时）：
    /// 服务端有变更则校验并原子落盘缓存 + 热更新内存目录；304 零解析复用；
    /// 404 / 超时 / 断网 / 畸形 JSON 一律优雅回退到当前有效配置档，绝不阻塞启动或界面。
    /// </summary>
    internal static async Task<PortProfileCatalogRefreshResult> RefreshCloudCatalogIfChangedAsync(
        HttpClient client,
        CancellationToken cancellation,
        TimeSpan? timeout = null,
        string? catalogUrl = null,
        bool markAutoRefresh = false)
    {
        using var online = new OnlineOperation(OnlineFeature.Profiles, cancellation);
        _ = BuiltInProfiles;
        await RefreshGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string? etag;
            string? contentHash;
            string bundledHash;
            string cacheDir;
            int currentCount;
            lock (Gate)
            {
                if (markAutoRefresh)
                    _lastAutoRefreshUtc = DateTime.UtcNow;
                etag = _activeEtag;
                contentHash = _activeContentHash;
                bundledHash = _bundledHash ?? string.Empty;
                cacheDir = ActiveCacheDir;
                currentCount = _builtIn?.Count ?? 0;
            }

            string targetUrl = ResolveCloudCatalogUrl(catalogUrl);
            using var timeoutCts = timeout is { } limit && limit > TimeSpan.Zero
                ? new CancellationTokenSource(limit)
                : null;
            using var linked = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeoutCts.Token)
                : null;
            CancellationToken requestToken = linked?.Token ?? cancellation;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                if (!string.IsNullOrWhiteSpace(etag))
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, requestToken)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    string? freshEtag = response.Headers.ETag?.ToString();
                    if (!string.IsNullOrWhiteSpace(freshEtag))
                    {
                        lock (Gate)
                            _activeEtag = freshEtag;
                    }
                    return new PortProfileCatalogRefreshResult(
                        Updated: false, NotModified: true, UsedFallback: false, ProfileCount: currentCount, Error: null);
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"云端专项配置档不可用 HTTP {(int)response.StatusCode}", null, response.StatusCode);
                }

                string? responseEtag = response.Headers.ETag?.ToString();
                string body = await response.Content.ReadAsStringAsync(requestToken).ConfigureAwait(false);
                string bodyHash = HashCatalogBody(body);

                if (string.Equals(contentHash, bodyHash, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(responseEtag) && !string.Equals(etag, responseEtag, StringComparison.Ordinal))
                    {
                        lock (Gate)
                            _activeEtag = responseEtag;
                        TryWriteCache(cacheDir, body, responseEtag, bodyHash, bundledHash);
                    }
                    return new PortProfileCatalogRefreshResult(
                        Updated: false, NotModified: true, UsedFallback: false, ProfileCount: currentCount, Error: null);
                }

                online.Complete(false);
                IReadOnlyList<PortLaunchProfile> parsed = ParseCloudCatalog(body, bodyHash);
                if (parsed.Count == 0)
                {
                    const string invalidReason = "云端专项配置档为空或格式无效";
                    LauncherLog.Write("port-profiles", $"{invalidReason}，继续使用当前配置档");
                    return new PortProfileCatalogRefreshResult(
                        Updated: false, NotModified: false, UsedFallback: true, ProfileCount: currentCount, Error: invalidReason);
                }

                online.Complete(true);
                TryWriteCache(cacheDir, body, responseEtag, bodyHash, bundledHash);
                lock (Gate)
                {
                    _builtIn = parsed;
                    _activeEtag = responseEtag;
                    _activeContentHash = bodyHash;
                }

                LauncherLog.Write("port-profiles", $"已同步云端专项配置档：{parsed.Count} 套（etag={responseEtag ?? "-"}）");
                if (CloudCatalogUpdated is { } listeners)
                {
                    foreach (EventHandler listener in listeners.GetInvocationList())
                    {
                        try { listener(null, EventArgs.Empty); }
                        catch (Exception error)
                        {
                            try { LauncherLog.Write("port-profiles", $"通知配置档热更新失败：{error.GetType().Name}"); }
                            catch (Exception) { /* Keep dispatching even if logging fails. */ }
                        }
                    }
                }

                return new PortProfileCatalogRefreshResult(
                    Updated: true, NotModified: false, UsedFallback: false, ProfileCount: parsed.Count, Error: null);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or OperationCanceledException or UnauthorizedAccessException)
            {
                string reason = error is OperationCanceledException ? "请求超时" : error.Message;
                LauncherLog.Write("port-profiles", $"云端专项配置档对比失败（{reason}），继续使用本地配置档");
                return new PortProfileCatalogRefreshResult(
                    Updated: false, NotModified: false, UsedFallback: true, ProfileCount: currentCount, Error: reason);
            }
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    internal static PortLaunchProfile? FindById(string? id) => FindById(id, BuiltInProfiles);

    internal static PortLaunchProfile? FindById(string? id, IReadOnlyList<PortLaunchProfile> catalog)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        string trimmed = id.Trim();
        return catalog.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 为指定仓库解析专项配置档。
    /// 优先级：1) <c>version.LaunchProfileJson</c> → 2) <c>record.LaunchProfileJson</c> →
    /// 3) 安装目录内本地 <c>launch-profile.json</c> / <c>version.json</c> → 4) 内置 <c>launch-profiles.json</c> 匹配。
    /// 显式声明 <c>"none"</c> / <c>false</c> 或均未命中时返回 <c>null</c>。
    /// </summary>
    internal static PortLaunchProfile? ResolveForRepo(string? repo, RepositoryVersion? version = null,
        RepositoryRecord? record = null, string? portDir = null) =>
        ResolveForRepo(repo, BuiltInProfiles, version, record, portDir);

    internal static PortLaunchProfile? ResolveForRepo(string? repo, IReadOnlyList<PortLaunchProfile> catalog,
        RepositoryVersion? version = null, RepositoryRecord? record = null, string? portDir = null)
    {
        // The native launcher owns settings.ini and options.ini. Do not inherit nerr-54 from the repo.
        if (LauncherPortRegistry.IsNerrNative(repo, version?.Name))
            return null;

        // Published 0.9 builds still reference the 0.8 profile, including in offline snapshots.
        // Vodka Continued 1.x and larp-nomesh-patch 0.10.x also upgrade off legacy vodka-08/vodka snapshots.
        string? trimmedRepoKey = repo?.Trim();
        static bool IsPrefix(string value, string prefix) => value.TrimStart('v', 'V').StartsWith(prefix, StringComparison.Ordinal);
        bool use09 = string.Equals(trimmedRepoKey, "skuza-oss/vodka", StringComparison.OrdinalIgnoreCase)
            && version is not null && (IsPrefix(version.Name, "0.9.") || IsPrefix(version.Label, "0.9."));
        bool useVodkaContinued = version is not null && (
            (string.Equals(trimmedRepoKey, "ClemEsBot1/vodka-continued", StringComparison.OrdinalIgnoreCase)
             && (IsPrefix(version.Name, "1.") || IsPrefix(version.Label, "1.")))
            || (string.Equals(trimmedRepoKey, "cgz12345/larp-nomesh-patch", StringComparison.OrdinalIgnoreCase)
                && (IsPrefix(version.Name, "0.10.") || IsPrefix(version.Label, "0.10."))));
        PortLaunchProfile? variant = use09 ? FindById("vodka-09", catalog)
            : useVodkaContinued ? FindById("vodka-continued", catalog) : null;
        string? overrideJson = version?.LaunchProfileJson ?? record?.LaunchProfileJson ?? ReadDiskOverrideJson(portDir);
        if (!string.IsNullOrWhiteSpace(overrideJson))
        {
            if (TryResolveOverride(overrideJson, catalog, variant, repo, version?.Name, out PortLaunchProfile? overridden))
                return overridden;
        }

        if (variant is not null)
            return variant;

        string trimmedRepo = (repo ?? string.Empty).Trim();
        if (trimmedRepo.Length == 0 || string.Equals(trimmedRepo, "local", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (PortLaunchProfile profile in catalog)
        {
            foreach (string candidate in profile.MatchRepos)
            {
                if (string.Equals(candidate, trimmedRepo, StringComparison.OrdinalIgnoreCase))
                    return profile;
            }
        }

        foreach (PortLaunchProfile profile in catalog)
        {
            foreach (string pattern in profile.MatchPatterns)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                    continue;
                try
                {
                    if (Regex.IsMatch(trimmedRepo, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                            TimeSpan.FromMilliseconds(100)))
                    {
                        return profile;
                    }
                }
                catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
                {
                }
            }
        }

        return null;
    }

    internal static string Localize(IReadOnlyDictionary<string, string>? map, string locale, string fallback = "")
    {
        if (map is null || map.Count == 0)
            return fallback;

        string normalized = NormalizeLocale(locale);
        string[] chain = normalized switch
        {
            "zh-Hant" => ["zh-Hant", "zh-TW", "zh-CN", "en", "ja"],
            "en" => ["en", "zh-CN", "zh-Hant", "ja"],
            "ja" => ["ja", "en", "zh-CN", "zh-Hant"],
            _ => ["zh-CN", "en", "zh-Hant", "ja"],
        };

        foreach (string key in chain)
        {
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return fallback;
    }

    internal static string ResolveEffectiveValue(PortLaunchProfile profile, PortProfileOption option,
        IReadOnlyDictionary<string, string>? storedValues, PortIniDocument? settingsIni = null,
        ControlsIniDocument? controlsIni = null)
    {
        string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
        if (storedValues is { Count: > 0 } && GameSettingPins.PinnedValue(profile, option, storedValues) is { } pinned)
            return pinned;
        string? raw = option.Target.ToLowerInvariant() switch
        {
            "ini" => settingsIni?.Get(option.Section, targetKey),
            "controls-ini" => controlsIni?.GetSetting(targetKey, option.Section),
            _ => storedValues is not null && storedValues.TryGetValue(option.Key, out string? stored) ? stored : null,
        };

        if (raw is null)
            return option.DefaultValue;
        string trimmed = raw.Trim();
        // F10 may save the explicit engine default instead of omitting the INI entry.
        if (option.DefaultAlias.Length > 0 && trimmed.Equals(option.DefaultAlias, StringComparison.OrdinalIgnoreCase))
            return option.DefaultValue;
        if (profile.Id is "vodka-09" or "vodka-continued" && option.Key is "streamBudget" or "cardBudget"
            && (!int.TryParse(trimmed, out int mb) || (option.Min is { } min && mb < min)))
            return option.DefaultValue;
        if (trimmed.Length == 0 && !option.Nullable)
            return option.DefaultValue;
        return trimmed;
    }

    internal static bool IsModified(PortLaunchProfile profile, PortProfileOption option,
        IReadOnlyDictionary<string, string>? storedValues, PortIniDocument? settingsIni = null,
        ControlsIniDocument? controlsIni = null)
    {
        if (string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
            return false;

        string current = ResolveEffectiveValue(profile, option, storedValues, settingsIni, controlsIni);
        return !EqualsDefault(current, option.DefaultValue, option.Kind);
    }

    internal static int CountModified(PortLaunchProfile profile, PortProfilePage page,
        IReadOnlyDictionary<string, string>? storedValues, PortIniDocument? settingsIni = null,
        ControlsIniDocument? controlsIni = null)
    {
        int count = 0;
        foreach (PortProfileSection section in page.Sections)
        {
            foreach (PortProfileOption option in section.Options)
            {
                if (IsModified(profile, option, storedValues, settingsIni, controlsIni))
                    count += 1;
            }
        }
        return count;
    }

    internal static bool EvaluateCondition(PortOptionCondition? condition, Func<string, string> valueLookup)
    {
        if (condition is null || condition.Key.Length == 0)
            return true;

        string actual = (valueLookup(condition.Key) ?? string.Empty).Trim();
        if (condition.Truthy is bool wantTruthy && IsTruthy(actual) != wantTruthy)
            return false;
        if (condition.EqualsValue is not null
            && !string.Equals(actual, condition.EqualsValue, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (condition.NotEqualsValue is not null
            && string.Equals(actual, condition.NotEqualsValue, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// 将端口专项配置档中的环境变量项（<c>target == "env"</c> 与伴随环境变量）合并到预编译环境，
    /// 保证离线预编译与正式启动拿到一致的渲染/翻译开关（如 <c>LARP_RT</c>、<c>LARP_ULTRAWIDE</c>、
    /// <c>LARP_AMD_GLASS_PREPASS</c>），避免缓存/manifest 身份哈希失配。
    /// 不修改 CLI 参数、不写入 sidecar 文件，也不覆盖 <paramref name="protectedEnvKeys"/> 中的受保护键。
    /// </summary>
    internal static Dictionary<string, string> ApplyEnvToPrecompile(
        PortLaunchProfile profile,
        IReadOnlyDictionary<string, string> baseEnv,
        IReadOnlyDictionary<string, string> storedValues,
        string installDir, string dataDir, string gameDir,
        IReadOnlySet<string>? protectedEnvKeys = null, bool disableUpscaler = false)
    {
        var env = new Dictionary<string, string>(baseEnv, StringComparer.Ordinal);
        var joinedEnv = new Dictionary<string, (string Separator, List<string> Tokens)>(StringComparer.Ordinal);

        PortIniDocument? settingsIni = profile.Storage.SettingsIni is not null
            ? LauncherPortIniStore.LoadSettings(profile, dataDir, installDir)
            : null;

        string ValueOf(string key)
        {
            PortProfileOption? opt = profile.FindOption(key);
            if (opt is null)
                return storedValues.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return ResolveEffectiveValue(profile, opt, storedValues, settingsIni);
        }

        int envApplied = 0;
        foreach (PortProfileOption option in profile.AllOptions())
        {
            if (!string.Equals(option.Target, "env", StringComparison.OrdinalIgnoreCase)
                || option.SpecialRule.Length > 0 || (profile.Id is "vodka-09" or "vodka-continued" && option.Key == "rain_fix"))
                continue;
            if (!EvaluateCondition(option.DependsOn, ValueOf))
                continue;

            string effective = ResolveEffectiveValue(profile, option, storedValues, settingsIni);
            if (!ShouldEmit(option, effective))
                continue;

            string envKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
            if (envKey.Length == 0 || (protectedEnvKeys is not null && protectedEnvKeys.Contains(envKey)))
                continue;

            if (option.EnvJoinToken.Length > 0)
            {
                string sep = option.EnvJoinSeparator.Length > 0 ? option.EnvJoinSeparator : ",";
                if (!joinedEnv.TryGetValue(envKey, out var bucket))
                {
                    bucket = (sep, []);
                    joinedEnv[envKey] = bucket;
                }
                if (!bucket.Tokens.Contains(option.EnvJoinToken, StringComparer.OrdinalIgnoreCase))
                    bucket.Tokens.Add(option.EnvJoinToken);
                ApplyCompanionEnv(option, effective, installDir, dataDir, gameDir, env, protectedEnvKeys, ref envApplied);
                continue;
            }

            string emitted = MapEmittedValue(option, effective, installDir, dataDir, gameDir);
            if (emitted.Length > 0)
            {
                env[envKey] = emitted;
                envApplied += 1;
                ApplyCompanionEnv(option, effective, installDir, dataDir, gameDir, env, protectedEnvKeys, ref envApplied);
            }
        }

        foreach ((string envKey, var bucket) in joinedEnv)
        {
            if (bucket.Tokens.Count > 0 && (protectedEnvKeys is null || !protectedEnvKeys.Contains(envKey)))
                env[envKey] = string.Join(bucket.Separator, bucket.Tokens);
        }

        GameSettingPins.Apply(profile, storedValues, env, protectedEnvKeys, disableUpscaler);
        return env;
    }

    /// <summary>
    /// 把专项配置档里的 <c>env</c> / <c>cli</c> / <c>theme-sync</c> / <c>sidecar-ini</c> 以覆盖模式合并到启动计划：
    /// 绝不删除 <paramref name="plan"/> 里来自 <c>version.json</c> 的底层调优环境变量（如 VIda 的 ~95 项 VICTORY_*）。
    /// <paramref name="protectedEnvKeys"/> 里的键（例如用户显式填写的 ExtraSets）不会被配置档覆盖。
    /// </summary>
    internal static LaunchPlan ApplyToLaunchPlan(PortLaunchProfile profile, LaunchPlan plan,
        IReadOnlyDictionary<string, string> storedValues, string installDir, string dataDir, string gameDir,
        PortThemeContext? theme = null, bool applySidecars = true,
        IReadOnlySet<string>? protectedEnvKeys = null, bool disableUpscaler = false)
    {
        bool wingvin = profile.Id == "wingvin";
        if (wingvin && plan.Args is not ["run", ..])
            return plan;
        var args = new List<string>(plan.Args);
        var passthroughArgs = new List<string>();
        var env = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal);
        var notes = new List<string>(plan.Notes);
        var joinedEnv = new Dictionary<string, (string Separator, List<string> Tokens)>(StringComparer.Ordinal);

        PortIniDocument? settingsIni = profile.Storage.SettingsIni is not null
            ? LauncherPortIniStore.LoadSettings(profile, dataDir, installDir)
            : null;

        string ValueOf(string key)
        {
            PortProfileOption? opt = profile.FindOption(key);
            if (opt is null)
                return storedValues.TryGetValue(key, out string? raw) ? raw : string.Empty;
            if (GameSettingPins.EnvKey(profile, opt) is { Length: > 0 } name &&
                GameSettingPins.ExplicitValue(name, env, args) is { } explicitValue)
                return explicitValue;
            return ResolveEffectiveValue(profile, opt, storedValues, settingsIni);
        }

        int envApplied = 0;
        int cliApplied = 0;
        bool skipMfgSidecar = false;

        foreach (PortProfileOption option in profile.AllOptions())
        {
            string target = option.Target.ToLowerInvariant();
            if (target is "ini" or "controls-ini" or "sidecar-ini" or "none")
                continue;
            if (!EvaluateCondition(option.DependsOn, ValueOf))
                continue;

            string effective = ResolveEffectiveValue(profile, option, storedValues, settingsIni);

            if (option.SpecialRule.Length > 0)
            {
                // 规则本身住在 profile 数据里（sidecarRule），这里只按 kind 找实现。
                // 第二个端口要同类行为时改 JSON，不用在这个文件里写第二份逻辑。
                PortSidecarRule? sidecarRule = profile.SidecarRule;
                if (sidecarRule is not null
                    && string.Equals(sidecarRule.Kind, option.SpecialRule, StringComparison.OrdinalIgnoreCase))
                {
                    if (ApplySidecarRule(sidecarRule, effective, ValueOf, settingsIni, installDir, env,
                            protectedEnvKeys, out bool suppressSidecar))
                    {
                        envApplied += 1;
                    }
                    if (suppressSidecar)
                        skipMfgSidecar = true;
                    continue;
                }
            }

            if (!ShouldEmit(option, effective))
                continue;

            if (target == "theme-sync")
            {
                string envVar = option.TargetKey.Length > 0
                    ? option.TargetKey
                    : profile.Storage.ThemeSync?.EnvVar ?? string.Empty;
                if (envVar.Length == 0 || (protectedEnvKeys is not null && protectedEnvKeys.Contains(envVar)))
                    continue;
                string resolvedTheme = ResolveThemeSyncValue(profile.Storage.ThemeSync, option, effective, theme);
                if (resolvedTheme.Length > 0)
                {
                    env[envVar] = resolvedTheme;
                    envApplied += 1;
                }
                continue;
            }

            if (target == "env")
            {
                string envKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
                if (envKey.Length == 0 || (protectedEnvKeys is not null && protectedEnvKeys.Contains(envKey)))
                    continue;

                if (option.EnvJoinToken.Length > 0)
                {
                    string sep = option.EnvJoinSeparator.Length > 0 ? option.EnvJoinSeparator : ",";
                    if (!joinedEnv.TryGetValue(envKey, out var bucket))
                    {
                        bucket = (sep, []);
                        joinedEnv[envKey] = bucket;
                    }
                    if (!bucket.Tokens.Contains(option.EnvJoinToken, StringComparer.OrdinalIgnoreCase))
                        bucket.Tokens.Add(option.EnvJoinToken);
                    ApplyCompanionEnv(option, effective, installDir, dataDir, gameDir, env, protectedEnvKeys, ref envApplied);
                    continue;
                }

                string emitted = MapEmittedValue(option, effective, installDir, dataDir, gameDir);
                if (emitted.Length > 0)
                {
                    env[envKey] = emitted;
                    envApplied += 1;
                    ApplyCompanionEnv(option, effective, installDir, dataDir, gameDir, env, protectedEnvKeys, ref envApplied);
                }
                continue;
            }

            if (target == "cli")
            {
                // WingVIn pins --set values for this run. Keep explicit arguments,
                // including a player's choice of profile (and therefore saves).
                if (wingvin && HasWingVInOverride(option, plan.Args))
                    continue;
                if (ApplyCliOption(args, passthroughArgs, option, effective, installDir, dataDir, gameDir))
                {
                    cliApplied += 1;
                    ApplyCompanionEnv(option, effective, installDir, dataDir, gameDir, env, protectedEnvKeys, ref envApplied);
                }
            }
        }

        // 合并逗号拼接类环境变量（如 VODKA LARP_OWNED=9PN4LLBR8RCH,9PLVSSH8849X）。
        foreach ((string envKey, var bucket) in joinedEnv)
        {
            if (bucket.Tokens.Count > 0 && (protectedEnvKeys is null || !protectedEnvKeys.Contains(envKey)))
            {
                env[envKey] = string.Join(bucket.Separator, bucket.Tokens);
                envApplied += 1;
            }
        }

        // 追加 `--` 透传参数（如 `-- -skipToIIS`），保证放在所有常规 CLI 选项之后且不重复 `--`。
        if (passthroughArgs.Count > 0)
        {
            int sepIdx = args.IndexOf("--");
            if (sepIdx < 0)
            {
                args.Add("--");
                foreach (string token in passthroughArgs)
                    args.Add(token);
            }
            else
            {
                foreach (string token in passthroughArgs)
                {
                    if (!args.Skip(sepIdx + 1).Contains(token, StringComparer.Ordinal))
                        args.Add(token);
                }
            }
        }

        // 键位文件路径环境变量（如 VODKA / Larp-D 的 LARP_MNK_BINDINGS={dataDir}\bindings.ini）。
        if (profile.Storage.ControlsIni is { EnvVar.Length: > 0 } ctrlSpec
            && (ctrlSpec.EnabledByOption.Length == 0 || IsTruthy(ValueOf(ctrlSpec.EnabledByOption)))
            && (protectedEnvKeys is null || !protectedEnvKeys.Contains(ctrlSpec.EnvVar)))
        {
            string controlsPath = LauncherPortIniStore.ResolveControlsIniPath(profile, dataDir, installDir);
            if (controlsPath.Length > 0 && File.Exists(controlsPath))
            {
                env[ctrlSpec.EnvVar] = controlsPath;
                envApplied += 1;
            }
        }

        // 若 storage.themeSync 配置了不挂选项的默认同步（EnabledByOption 为空），按主题上下文补齐。
        if (profile.Storage.ThemeSync is { EnvVar.Length: > 0, EnabledByOption.Length: 0 } autoTheme
            && !env.ContainsKey(autoTheme.EnvVar)
            && (protectedEnvKeys is null || !protectedEnvKeys.Contains(autoTheme.EnvVar)))
        {
            string resolved = ResolveThemeSyncValue(autoTheme, null, "auto", theme);
            if (resolved.Length > 0)
            {
                env[autoTheme.EnvVar] = resolved;
                envApplied += 1;
            }
        }

        envApplied += GameSettingPins.Apply(profile, storedValues, env, protectedEnvKeys, disableUpscaler, args);
        IReadOnlyList<string> sidecarNotes = applySidecars
            ? SyncSidecarsInternal(profile, storedValues, settingsIni, installDir, dataDir, gameDir, skipMfgSidecar)
            : [];

        if (envApplied > 0 || cliApplied > 0 || sidecarNotes.Count > 0)
        {
            var parts = new List<string>(3);
            if (cliApplied > 0) parts.Add($"{cliApplied} CLI");
            if (envApplied > 0) parts.Add($"{envApplied} ENV");
            if (sidecarNotes.Count > 0) parts.Add($"Sidecar: {string.Join(", ", sidecarNotes)}");
            notes.Add($"配置档 {profile.Id}：{string.Join(" · ", parts)}");
        }

        return new LaunchPlan
        {
            Exe = plan.Exe,
            Args = args,
            Env = env,
            Context = plan.Context,
            Notes = notes,
            Workdir = plan.Workdir,
        };
    }

    internal static IReadOnlyList<string> SyncSidecars(PortLaunchProfile profile,
        IReadOnlyDictionary<string, string> storedValues, string installDir, string dataDir, string gameDir)
    {
        PortIniDocument? settingsIni = profile.Storage.SettingsIni is not null
            ? LauncherPortIniStore.LoadSettings(profile, dataDir, installDir)
            : null;
        return SyncSidecarsInternal(profile, storedValues, settingsIni, installDir, dataDir, gameDir, skipMfgSidecar: false);
    }

    /// <summary>
    /// Applies a data-described sidecar rule. Every port-specific string (env keys, DLL paths,
    /// the exclusive option, the XeSS multiplier table) comes from <paramref name="rule"/>.
    ///
    /// Returns true when an env var was written. <paramref name="suppressSidecar"/> is true when
    /// the sidecar must not be installed for this launch — either because a competing option is
    /// on, the player turned it off, or the files it needs are missing.
    /// </summary>
    private static bool ApplySidecarRule(PortSidecarRule rule, string effective,
        Func<string, string> valueOf, PortIniDocument? settingsIni, string installDir,
        Dictionary<string, string> env, IReadOnlySet<string>? protectedEnvKeys, out bool suppressSidecar)
    {
        suppressSidecar = false;

        string EffectivePictureValue(string key)
        {
            string value = valueOf(key);
            return value.Length > 0 ? value : (settingsIni?.Get(rule.XessSection, key) ?? string.Empty).Trim();
        }
        string generator = EffectivePictureValue(rule.XessGeneratorKey);
        string generation = EffectivePictureValue(rule.XessGenerationKey);
        if (string.Equals(generator, "xess", StringComparison.OrdinalIgnoreCase))
        {
            suppressSidecar = true;
            if (rule.XessEnvKey.Length > 0
                && rule.XessMultipliers.TryGetValue(generation.ToLowerInvariant(), out string? multiplier)
                && (protectedEnvKeys is null || !protectedEnvKeys.Contains(rule.XessEnvKey)))
            {
                env[rule.XessEnvKey] = multiplier;
                return true;
            }
            return false;
        }

        // 与互斥选项（如 DLSS INT8）不能同时启用：开着就由那一项负责帧生成。
        if (rule.ExclusiveOption.Length > 0)
        {
            string exclusive = valueOf(rule.ExclusiveOption);
            if (exclusive.Length > 0 && !string.Equals(exclusive, "off", StringComparison.OrdinalIgnoreCase))
            {
                suppressSidecar = true;
                return false;
            }
        }

        if (!IsTruthy(effective))
        {
            suppressSidecar = true;
            return false;
        }

        string customDll = rule.DllOption.Length > 0 ? valueOf(rule.DllOption) : string.Empty;
        string resolvedDll = customDll.Length > 0
            ? customDll
            : (rule.DefaultDll.Length > 0 && installDir.Length > 0
                // 数据里是正斜杠（JSON 里好读），进环境变量前规范化成本机分隔符。
                ? Path.GetFullPath(Path.Combine(installDir, rule.DefaultDll))
                : string.Empty);

        bool hasInterposer = rule.Interposer.Length > 0 && installDir.Length > 0
                             && File.Exists(Path.Combine(installDir, rule.Interposer));
        bool hasDll = resolvedDll.Length > 0 && File.Exists(resolvedDll);
        if (customDll.Length == 0 && !hasDll && !hasInterposer)
        {
            suppressSidecar = true;
            return false;
        }

        string envKey = rule.EnvKey.Length > 0 ? rule.EnvKey : "LARP_MFG_UNLOCKER";
        if (protectedEnvKeys is null || !protectedEnvKeys.Contains(envKey))
        {
            env[envKey] = resolvedDll;
            return true;
        }
        return false;
    }

    private static IReadOnlyList<string> SyncSidecarsInternal(PortLaunchProfile profile,
        IReadOnlyDictionary<string, string> storedValues, PortIniDocument? settingsIni,
        string installDir, string dataDir, string gameDir, bool skipMfgSidecar)
    {
        if (profile.Storage.Sidecars.Count == 0)
            return [];

        string ValueOf(string key)
        {
            PortProfileOption? opt = profile.FindOption(key);
            if (opt is null)
                return storedValues.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return ResolveEffectiveValue(profile, opt, storedValues, settingsIni);
        }

        var synced = new List<string>();
        foreach (PortProfileSidecar sidecar in profile.Storage.Sidecars)
        {
            if (skipMfgSidecar && string.Equals(sidecar.Id, "rtx40mfg-ui", StringComparison.OrdinalIgnoreCase))
                continue;
            if (sidecar.EnabledByOption.Length > 0 && !IsTruthy(ValueOf(sidecar.EnabledByOption)))
                continue;
            if (sidecar.RequireFile.Length > 0)
            {
                string reqPath = Path.IsPathFullyQualified(sidecar.RequireFile)
                    ? sidecar.RequireFile
                    : Path.Combine(installDir, sidecar.RequireFile);
                if (!File.Exists(reqPath))
                    continue;
            }

            string path = LauncherPortIniStore.ResolveSidecarPath(sidecar, installDir, dataDir, gameDir);
            if (path.Length == 0)
                continue;
            if (sidecar.OnlyIfExists && !File.Exists(path))
                continue;

            var sidecarOptions = profile.AllOptions()
                .Where(o => string.Equals(o.Target, "sidecar-ini", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(o.SidecarId, sidecar.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (sidecarOptions.Count == 0 && sidecar.StaticEntries.Count == 0 && sidecar.SyncFromOptions.Count == 0)
                continue;

            string delimiter = sidecar.Delimiter.Length > 0 ? sidecar.Delimiter : "=";
            PortIniDocument doc = PortIniDocument.Load(path, delimiter);
            bool dirty = false;

            foreach ((string staticKey, string staticVal) in sidecar.StaticEntries)
            {
                string expanded = ExpandPathTokens(staticVal, installDir, dataDir, gameDir);
                if (doc.Set(sidecar.Section, staticKey, expanded))
                    dirty = true;
            }

            foreach ((string targetKey, string sourceOptionKey) in sidecar.SyncFromOptions)
            {
                PortProfileOption? sourceOption = profile.FindOption(sourceOptionKey);
                if (sourceOption is null)
                    continue;
                string effective = ResolveEffectiveValue(profile, sourceOption, storedValues, settingsIni);
                string mapped = MapEmittedValue(sourceOption, effective, installDir, dataDir, gameDir);
                if (mapped.Length > 0 && doc.Set(sidecar.Section, targetKey, mapped))
                    dirty = true;
            }

            foreach (PortProfileOption option in sidecarOptions)
            {
                if (!EvaluateCondition(option.DependsOn, ValueOf))
                    continue;

                string effective = ResolveEffectiveValue(profile, option, storedValues, settingsIni);
                string section = option.Section.Length > 0 ? option.Section : sidecar.Section;
                string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;

                if (ShouldEmit(option, effective))
                {
                    string mapped = MapEmittedValue(option, effective, installDir, dataDir, gameDir);
                    if (doc.Set(section, targetKey, mapped))
                        dirty = true;
                }
                else if (option.Nullable && doc.Remove(section, targetKey))
                {
                    dirty = true;
                }
            }

            if (dirty || !File.Exists(path))
            {
                if (doc.TrySaveAtomic(path, out _))
                    synced.Add(Path.GetFileName(path));
            }
        }

        return synced;
    }

    private static void ApplyCompanionEnv(PortProfileOption option, string effective, string installDir,
        string dataDir, string gameDir, Dictionary<string, string> env, IReadOnlySet<string>? protectedEnvKeys,
        ref int envApplied)
    {
        if (option.CompanionEnv.Count == 0)
            return;

        foreach ((string key, string rawTemplate) in option.CompanionEnv)
        {
            if (key.Length == 0 || (protectedEnvKeys is not null && protectedEnvKeys.Contains(key)))
                continue;
            string value = ExpandPathTokens(
                rawTemplate.Replace("{value}", effective, StringComparison.OrdinalIgnoreCase),
                installDir, dataDir, gameDir);
            if (value.Length > 0)
            {
                env[key] = value;
                envApplied += 1;
            }
        }
    }

    internal static IReadOnlyList<PortLaunchProfile> ParseCatalog(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            LauncherLog.Write("port-profiles", $"解析 launch-profiles.json 失败：{error.Message}");
            return [];
        }

        return ReadProfiles(root);
    }

    private static IReadOnlyList<PortLaunchProfile> ParseEmbeddedCatalog(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.IsEmpty) return [];
        try
        {
            // Keep one UTF-8 buffer for both hashing and parsing. The typed profiles
            // contain only materialized values, so the document can die immediately.
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 64 });
            var root = document.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.Array => ReadProfiles(JsonArray.Create(root)),
                JsonValueKind.Object => ReadProfiles(JsonObject.Create(root)),
                _ => [],
            };
        }
        catch (JsonException error)
        {
            LauncherLog.Write("port-profiles", $"解析 launch-profiles.json 失败：{error.Message}");
            return [];
        }
    }

    private static IReadOnlyList<PortLaunchProfile> ReadProfiles(JsonNode? root)
    {
        JsonArray? array = root switch
        {
            JsonArray list => list,
            JsonObject obj when obj["profiles"] is JsonArray profiles => profiles,
            _ => null,
        };
        if (array is null)
            return [];

        var result = new List<PortLaunchProfile>();
        foreach (JsonObject node in array.OfType<JsonObject>())
        {
            // Catalog variants extend a preceding profile using the same rules as version overrides.
            string parent = Text(node["extends"]);
            PortLaunchProfile? parsed = parent.Length == 0 ? ParseProfile(node)
                : Text(node["id"]).Length > 0 && FindById(parent, result) is { } basis
                    ? MergeOverride(basis, node) : null;
            if (parsed is not null)
                result.Add(parsed);
        }
        return result;
    }

    private static readonly FrozenSet<string> BundledSupplementIds = new[]
    {
        "vodka-09", "vodka-continued", "victory-bogdy", "vodka-rdna",
        "beer", "larp-more-better", "larp-sandwich", "gimzzy-larp", "nerr-6",
        "clancy", "tequila", "darner", "vividia", "yukibare", "coroq", "wingvin",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Only the two unmodified official snapshots (CRLF release file or LF Git blob)
    // predate the bundled fixes. A custom catalog can use exactly the same IDs.
    private static bool IsSupersededCatalog(string bodyHash) => bodyHash is
        // v2.0.0.2
        "666C6877E658D16B736DF86C9E1EC4E93740294D72F69C3DB6F6B02DDA778D9D" or
        "A774C86F924F7FE093E8D3536D21060C80C3A6DAA48E0DD8220001670AC71562" or
        // Initial 2027-01-01 catalog
        "40B16D6C31CE1B33A4FA33A796A306A5D70FC3D898C84C783F076F9AF866499B" or
        "8586AD682A33251DE2FD21E1F649EA0E07BE9BAB971BD27DBBCBD157ACAEF95A";

    internal static IReadOnlyList<PortLaunchProfile> ParseCloudCatalog(string json) =>
        ParseCloudCatalog(json, HashCatalogBody(json));

    private static IReadOnlyList<PortLaunchProfile> ParseCloudCatalog(string json, string bodyHash)
    {
        if (IsSupersededCatalog(bodyHash) && ParseEmbeddedCatalog(ReadEmbeddedCatalog()) is { Count: > 0 } current)
            return current;

        var profiles = ParseCatalog(json);
        // Never turn an invalid response into a successful refresh. Supplemental
        // variants require their actual parent, independent profiles do not.
        if (profiles.Count == 0 || BundledSupplementIds.All(id => FindById(id, profiles) is not null))
            return profiles;

        var embedded = ReadEmbeddedCatalog();
        if (embedded.IsEmpty || JsonNode.Parse(embedded.Span)?["profiles"] is not JsonArray bundled)
            return profiles;
        // A wholly custom catalog replaces the bundled set. A partial one can
        // keep any bundled ID, including a standalone profile without VODKA.
        if (!bundled.OfType<JsonObject>().Any(node => FindById(Text(node["id"]), profiles) is not null))
            return profiles;

        var result = profiles.ToList();
        foreach (JsonObject node in bundled.OfType<JsonObject>())
        {
            string id = Text(node["id"]);
            if (!BundledSupplementIds.Contains(id) || FindById(id, result) is not null)
                continue;
            string parent = Text(node["extends"]);
            PortLaunchProfile? bundledProfile = parent.Length == 0
                ? ParseProfile(node)
                : FindById(parent, result) is { } basis ? MergeOverride(basis, node) : null;
            if (bundledProfile is not null)
                result.Add(bundledProfile);
        }
        return result;
    }

    private static IReadOnlyList<PortLaunchProfile> LoadInitialProfilesLocked()
    {
        var parsedBundle = _embeddedForSearch;
        _embeddedForSearch = null;
        var embedded = parsedBundle is null ? ReadEmbeddedCatalog() : default;
        string bundledHash = _bundledHash ??= BundledHash(embedded);

        string cacheDir = ActiveCacheDir;
        if (TryLoadCachedCatalog(cacheDir, bundledHash,
                out IReadOnlyList<PortLaunchProfile> cached,
                out string? cachedEtag,
                out string? cachedHash))
        {
            _activeEtag = cachedEtag;
            _activeContentHash = cachedHash;
            return cached;
        }

        _activeEtag = null;
        _activeContentHash = bundledHash.Length > 0 ? bundledHash : null;
        return parsedBundle ?? ParseEmbeddedCatalog(embedded);
    }

    private static string BundledHash(ReadOnlyMemory<byte> utf8) =>
        utf8.IsEmpty ? string.Empty : Convert.ToHexString(SHA256.HashData(utf8.Span));

    private static ReadOnlyMemory<byte> ReadEmbeddedCatalog()
    {
        try
        {
            using Stream? stream = typeof(LauncherPortProfiles).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
                return default;

            // Assembly resources are seekable. Size the buffer from the bundled
            // gzip trailer, using it only as a bounded hint, never a read limit.
            Span<byte> header = stackalloc byte[4];
            bool gzip = stream.Length >= 18 && stream.Read(header) == 4 &&
                header[0] == 0x1f && header[1] == 0x8b;
            long length = stream.Length;
            if (gzip)
            {
                stream.Seek(-4, SeekOrigin.End);
                stream.ReadExactly(header);
                length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header);
            }
            stream.Position = 0;
            using var compressed = gzip ? new GZipStream(stream, CompressionMode.Decompress) : null;
            using var output = new MemoryStream((int)Math.Min(length, 8 * 1024 * 1024));
            (compressed ?? stream).CopyTo(output);
            var data = output.GetBuffer().AsMemory(0, (int)output.Length);
            return data.Span.StartsWith(Encoding.UTF8.Preamble) ? data[Encoding.UTF8.Preamble.Length..] : data;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("port-profiles", $"读取内嵌专项配置档失败：{error.Message}");
            return default;
        }
    }

    private static bool TryLoadCachedCatalog(string cacheDir, string bundledHash,
        out IReadOnlyList<PortLaunchProfile> profiles, out string? etag, out string? contentHash)
    {
        profiles = [];
        etag = null;
        contentHash = null;

        if (string.IsNullOrWhiteSpace(cacheDir))
            return false;

        try
        {
            string dataPath = Path.Combine(cacheDir, CacheFileName);
            string metaPath = Path.Combine(cacheDir, CacheMetaFileName);
            if (!File.Exists(dataPath) || !File.Exists(metaPath))
                return false;

            JsonNode? metaNode = JsonNode.Parse(File.ReadAllText(metaPath, Encoding.UTF8),
                documentOptions: new JsonDocumentOptions { MaxDepth = 16 });
            if (metaNode is not JsonObject metaObj)
                return false;

            string cachedBundledHash = Text(metaObj["bundledHash"]);
            if (bundledHash.Length > 0
                && !string.Equals(cachedBundledHash, bundledHash, StringComparison.Ordinal))
            {
                // 启动器已升级并携带更新的内置配置档，避免旧版云端缓存遮蔽新版内置修复。
                return false;
            }

            string json = File.ReadAllText(dataPath, Encoding.UTF8);
            // Metadata can be stale after a local edit or an interrupted cache write.
            string bodyHash = HashCatalogBody(json);
            IReadOnlyList<PortLaunchProfile> parsed = ParseCloudCatalog(json, bodyHash);
            if (parsed.Count == 0)
                return false;

            profiles = parsed;
            etag = Text(metaObj["etag"]) is { Length: > 0 } e ? e : null;
            contentHash = bodyHash;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void TryWriteCache(string cacheDir, string body, string? etag, string contentHash, string bundledHash)
    {
        if (string.IsNullOrWhiteSpace(cacheDir))
            return;

        try
        {
            Directory.CreateDirectory(cacheDir);
            string dataPath = Path.Combine(cacheDir, CacheFileName);
            string metaPath = Path.Combine(cacheDir, CacheMetaFileName);
            WriteAtomicUtf8(dataPath, body);

            var metaObj = new JsonObject
            {
                ["etag"] = etag ?? string.Empty,
                ["contentHash"] = contentHash,
                ["bundledHash"] = bundledHash,
                ["updatedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };
            WriteAtomicUtf8(metaPath, metaObj.ToJsonString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("port-profiles", $"写入云端配置档缓存失败：{error.Message}");
        }
    }

    private static void WriteAtomicUtf8(string targetPath, string content)
    {
        string tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string HashCatalogBody(string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private static string? ReadDiskOverrideJson(string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
            return null;

        try
        {
            string standalone = Path.Combine(portDir, "launch-profile.json");
            if (File.Exists(standalone))
                return File.ReadAllText(standalone);

            string versionFile = Path.Combine(portDir, "version.json");
            if (File.Exists(versionFile))
            {
                JsonNode? root = JsonNode.Parse(File.ReadAllText(versionFile),
                    documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
                if (root is JsonObject obj && obj["launchProfile"] is { } declared)
                    return declared.ToJsonString();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return null;
    }

    private static bool TryResolveOverride(string rawJson, IReadOnlyList<PortLaunchProfile> catalog,
        PortLaunchProfile? variant, string? repo, string? version, out PortLaunchProfile? profile)
    {
        PortLaunchProfile? Lookup(string id) =>
            variant is not null && (id.Equals("vodka-08", StringComparison.OrdinalIgnoreCase)
                || (variant.Id.Equals("vodka-continued", StringComparison.OrdinalIgnoreCase)
                    && id.Equals("vodka", StringComparison.OrdinalIgnoreCase)))
                ? variant : FindById(id, catalog);

        profile = null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawJson, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is null)
            return false;

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out bool flag) && !flag)
            {
                profile = null;
                return true;
            }
            if (val.TryGetValue(out string? id))
            {
                string trimmed = (id ?? string.Empty).Trim();
                if (trimmed.Length == 0 || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
                {
                    profile = null;
                    return true;
                }
                profile = Lookup(trimmed);
                return profile is not null;
            }
            return false;
        }

        if (node is not JsonObject obj)
            return false;

        string extendsId = Text(obj["extends"]);
        if (extendsId.Length > 0)
        {
            PortLaunchProfile? baseProfile = Lookup(extendsId);
            if (baseProfile is null)
                return false;
            profile = MergeOverride(baseProfile, obj);
            return true;
        }

        GameSettingPins.UpgradeNerrProfile(obj, repo, version);
        profile = ParseProfile(obj);
        return profile is not null;
    }

    private static PortLaunchProfile MergeOverride(PortLaunchProfile baseProfile, JsonObject patch)
    {
        var removeSet = new HashSet<string>(Strings(patch["removeOptions"]), StringComparer.OrdinalIgnoreCase);
        var removePageSet = new HashSet<string>(Strings(patch["removePages"]), StringComparer.OrdinalIgnoreCase);
        var optionOverrides = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (patch["overrideOptions"] is JsonObject overrideMap)
        {
            foreach ((string key, JsonNode? value) in overrideMap)
            {
                if (key.Length > 0 && value is JsonObject ov)
                    optionOverrides[key] = ov;
            }
        }

        var addRules = new List<(string PageId, string SectionId, string After, bool Prepend, PortProfileOption Option)>();
        if (patch["addOptions"] is JsonArray addNodes)
        {
            foreach (JsonObject entry in addNodes.OfType<JsonObject>())
            {
                PortProfileOption? parsed = ParseOption(entry["option"] as JsonObject ?? entry);
                if (parsed is null)
                    continue;
                string pageId = Text(entry["pageId"]);
                string sectionId = Text(entry["sectionId"]);
                bool prepend = string.Equals(Text(entry["position"]), "start", StringComparison.OrdinalIgnoreCase);
                addRules.Add((pageId, sectionId, Text(entry["after"]), prepend, parsed));
            }
        }

        var pages = new List<PortProfilePage>();
        foreach (PortProfilePage page in baseProfile.Pages)
        {
            if (removePageSet.Contains(page.Id))
                continue;

            var sections = new List<PortProfileSection>();
            foreach (PortProfileSection section in page.Sections)
            {
                var options = new List<PortProfileOption>();
                foreach (PortProfileOption opt in section.Options)
                {
                    if (removeSet.Contains(opt.Key))
                        continue;
                    if (optionOverrides.TryGetValue(opt.Key, out JsonObject? ov))
                        options.Add(MergeOption(opt, ov));
                    else
                        options.Add(opt);
                }

                foreach (var rule in addRules)
                {
                    bool pageMatch = rule.PageId.Length == 0
                        || string.Equals(rule.PageId, page.Id, StringComparison.OrdinalIgnoreCase);
                    bool sectionMatch = rule.SectionId.Length > 0
                        && string.Equals(rule.SectionId, section.Id, StringComparison.OrdinalIgnoreCase);
                    if (!pageMatch || !sectionMatch)
                        continue;

                    int existingIdx = options.FindIndex(o =>
                        string.Equals(o.Key, rule.Option.Key, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                        options[existingIdx] = rule.Option;
                    else if (rule.After.Length > 0 && options.FindIndex(o =>
                        string.Equals(o.Key, rule.After, StringComparison.OrdinalIgnoreCase)) is int anchor && anchor >= 0)
                        options.Insert(anchor + 1, rule.Option);
                    else if (rule.Prepend)
                        options.Insert(0, rule.Option);
                    else
                        options.Add(rule.Option);
                }

                if (options.Count > 0)
                {
                    sections.Add(new PortProfileSection
                    {
                        Id = section.Id,
                        Titles = section.Titles,
                        Descriptions = section.Descriptions,
                        Collapsible = section.Collapsible,
                        DefaultExpanded = section.DefaultExpanded,
                        Options = options,
                    });
                }
            }
            if (sections.Count > 0)
            {
                pages.Add(new PortProfilePage
                {
                    Id = page.Id,
                    Titles = page.Titles,
                    Descriptions = page.Descriptions,
                    IconGlyph = page.IconGlyph,
                    Searchable = page.Searchable,
                    FirstLaunch = page.FirstLaunch,
                    Sections = sections,
                });
            }
        }

        if (patch["extraPages"] is JsonArray extraPages)
        {
            foreach (JsonNode? pageNode in extraPages)
            {
                PortProfilePage? extra = ParsePage(pageNode as JsonObject);
                if (extra is not null)
                    pages.Add(extra);
            }
        }

        PortProfileStorage storage = patch["storage"] is JsonObject storagePatch
            ? ParseStorage(storagePatch, baseProfile.Storage)
            : baseProfile.Storage;

        return new PortLaunchProfile
        {
            Id = Text(patch["id"]) is { Length: > 0 } id ? id : baseProfile.Id,
            MatchRepos = patch["matchRepos"] is JsonArray ? Strings(patch["matchRepos"]) : baseProfile.MatchRepos,
            MatchPatterns = patch["matchPatterns"] is JsonArray ? Strings(patch["matchPatterns"]) : baseProfile.MatchPatterns,
            Titles = patch["title"] is not null ? LocaleMap(patch["title"]) : baseProfile.Titles,
            Descriptions = patch["description"] is not null ? LocaleMap(patch["description"]) : baseProfile.Descriptions,
            Badges = patch["badge"] is not null ? LocaleMap(patch["badge"]) : baseProfile.Badges,
            Storage = storage,
            KeybindSchema = patch["keybindSchema"] is JsonObject kb ? ParseKeybindSchema(kb)
                : Text(patch["id"]) == "vodka-09" && baseProfile.Id == "vodka-08"
                    ? Vodka09Bindings.Extend(baseProfile.KeybindSchema) : baseProfile.KeybindSchema,
            Pages = pages,
            SidecarRule = patch["sidecarRule"] is JsonObject sr ? ParseSidecarRule(sr) : baseProfile.SidecarRule,
        };
    }

    private static PortProfileOption MergeOption(PortProfileOption baseOpt, JsonObject ov) => new()
    {
        Key = baseOpt.Key,
        Kind = Text(ov["kind"]) is { Length: > 0 } kind ? kind : baseOpt.Kind,
        Labels = ov["label"] is not null ? LocaleMap(ov["label"]) : baseOpt.Labels,
        Descriptions = ov["description"] is not null ? LocaleMap(ov["description"]) : baseOpt.Descriptions,
        Placeholders = ov["placeholder"] is not null ? LocaleMap(ov["placeholder"]) : baseOpt.Placeholders,
        DefaultValue = ov["default"] is not null ? ScalarText(ov["default"]) : baseOpt.DefaultValue,
        DefaultAlias = ov["defaultAlias"] is not null ? ScalarText(ov["defaultAlias"]) : baseOpt.DefaultAlias,
        Choices = ov["choices"] is JsonArray ? ParseChoices(ov["choices"]) : baseOpt.Choices,
        Min = OptionalNumber(ov["min"]) ?? baseOpt.Min,
        Max = OptionalNumber(ov["max"]) ?? baseOpt.Max,
        Step = OptionalNumber(ov["step"]) ?? baseOpt.Step,
        Unit = ov["unit"] is not null ? Text(ov["unit"]) : baseOpt.Unit,
        Nullable = OptionalBool(ov["nullable"]) ?? baseOpt.Nullable,
        Advanced = OptionalBool(ov["advanced"]) ?? baseOpt.Advanced,
        AtLaunch = OptionalBool(ov["atLaunch"]) ?? baseOpt.AtLaunch,
        FirstLaunch = OptionalBool(ov["firstLaunch"]) ?? baseOpt.FirstLaunch,
        PathMode = ov["pathMode"] is not null ? Text(ov["pathMode"]) : baseOpt.PathMode,
        Target = Text(ov["target"]) is { Length: > 0 } target ? target : baseOpt.Target,
        Section = ov["section"] is not null ? Text(ov["section"]) : baseOpt.Section,
        TargetKey = Text(ov["targetKey"]) is { Length: > 0 } tk ? tk : baseOpt.TargetKey,
        SidecarId = ov["sidecarId"] is not null ? Text(ov["sidecarId"]) : baseOpt.SidecarId,
        CliFlag = ov["cliFlag"] is not null ? Text(ov["cliFlag"]) : baseOpt.CliFlag,
        CliArgs = ov["cliArgs"] is JsonArray ? Strings(ov["cliArgs"]) : baseOpt.CliArgs,
        CliValueTemplate = ov["cliValueTemplate"] is not null ? Text(ov["cliValueTemplate"]) : baseOpt.CliValueTemplate,
        CliSeparateValue = OptionalBool(ov["cliSeparateValue"]) ?? baseOpt.CliSeparateValue,
        EmitWhen = Text(ov["emitWhen"]) is { Length: > 0 } ew ? ew : baseOpt.EmitWhen,
        EnvTrueValue = ov["envTrueValue"] is not null ? ScalarText(ov["envTrueValue"]) : baseOpt.EnvTrueValue,
        EnvFalseValue = ov["envFalseValue"] is not null ? ScalarText(ov["envFalseValue"]) : baseOpt.EnvFalseValue,
        EnvJoinSeparator = ov["envJoinSeparator"] is not null ? Text(ov["envJoinSeparator"]) : baseOpt.EnvJoinSeparator,
        EnvJoinToken = ov["envJoinToken"] is not null ? Text(ov["envJoinToken"]) : baseOpt.EnvJoinToken,
        CompanionEnv = ov["companionEnv"] is JsonObject ce ? StringMapOrdinal(ce) : baseOpt.CompanionEnv,
        ValueMap = ov["valueMap"] is JsonObject vm ? StringMapCI(vm) : baseOpt.ValueMap,
        SpecialRule = ov["specialRule"] is not null ? Text(ov["specialRule"]) : baseOpt.SpecialRule,
        Layout = ov["layout"] is not null ? Text(ov["layout"]) : baseOpt.Layout,
        DependsOn = ov["dependsOn"] is JsonObject dep ? ParseCondition(dep) : baseOpt.DependsOn,
    };

    // Validate a temporary choice against the final plan using the actual emit rules.
    // Re-applying a CLI option should not change the resulting tokens.
    internal static bool MatchesEmittedOption(PortProfileOption option, string value, LaunchPlan plan)
    {
        bool emit = ShouldEmit(option, value);
        if (option.Target == "env")
        {
            string key = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
            string? actual = GameSettingPins.ExplicitValue(key, plan.Env, plan.Args);
            if (option.EnvJoinToken.Length > 0)
                return (actual?.Split(option.EnvJoinSeparator.Length > 0 ? option.EnvJoinSeparator : ",")
                    .Contains(option.EnvJoinToken, StringComparer.OrdinalIgnoreCase) == true) == emit;
            if (!emit && actual == null) return true;
            return string.Equals(actual, MapEmittedValue(option, value, "", "", ""), StringComparison.OrdinalIgnoreCase);
        }
        if (option.Target != "cli") return false;
        int split = plan.Args.IndexOf("--");
        var args = split < 0 ? new List<string>(plan.Args) : plan.Args.Take(split).ToList();
        var pass = split < 0 ? new List<string>() : plan.Args.Skip(split + 1).ToList();
        string flag = option.CliFlag.Trim();
        if (flag.Length > 0)
        {
            int count = args.Count(arg => arg == flag || arg.StartsWith(flag + "=", StringComparison.Ordinal));
            if (!emit || count != 1) return !emit && count == 0;
        }
        if (option.CliArgs.Count > 0 || flag.Length == 0)
        {
            var tokens = new List<string>();
            var extra = new List<string>();
            ApplyCliOption(tokens, extra, option, value, "", "", "");
            var expected = tokens.Count == 0 ? extra : tokens;
            var actual = tokens.Count == 0 ? pass : args;
            bool present = expected.Count > 0 && Enumerable.Range(0, actual.Count)
                .Any(i => actual.Skip(i).Take(expected.Count).SequenceEqual(expected));
            return present == emit;
        }
        var original = args.ToArray();
        return ApplyCliOption(args, pass, option, value, "", "", "") && original.SequenceEqual(args);
    }

    private static bool ShouldEmit(PortProfileOption option, string effective)
    {
        string rule = (option.EmitWhen ?? "nonDefault").Trim();
        if (rule.StartsWith("equals:", StringComparison.OrdinalIgnoreCase))
        {
            string expected = rule["equals:".Length..].Trim();
            return string.Equals(effective, expected, StringComparison.OrdinalIgnoreCase);
        }

        return rule.ToLowerInvariant() switch
        {
            "always" => true,
            "truthy" => IsTruthy(effective),
            "falsy" => !IsTruthy(effective),
            "nonempty" => effective.Length > 0,
            _ => !EqualsDefault(effective, option.DefaultValue, option.Kind) && effective.Length > 0,
        };
    }

    private static string MapEmittedValue(PortProfileOption option, string effective, string installDir,
        string dataDir, string gameDir)
    {
        string mapped;
        if (option.ValueMap.Count > 0 && option.ValueMap.TryGetValue(effective, out string? custom))
            mapped = custom;
        else if (IsBooleanKind(option.Kind))
            mapped = IsTruthy(effective) ? option.EnvTrueValue : option.EnvFalseValue;
        else
            mapped = effective;

        return ExpandPathTokens(mapped, installDir, dataDir, gameDir);
    }

    private static bool HasWingVInOverride(PortProfileOption option, IReadOnlyList<string> args)
    {
        if (LaunchPlan.ArgumentValue(option.Key, args) is not null)
            return true;
        return option.Key switch
        {
            "profile" => args.TakeWhile(a => a != "--").Any(a => a == "--profile" ||
                a.StartsWith("--profile=", StringComparison.Ordinal) || a.StartsWith("-p", StringComparison.Ordinal)),
            "run.precompile" => args.TakeWhile(a => a != "--").Any(a => a == "--precompile" ||
                a.StartsWith("--precompile=", StringComparison.Ordinal)),
            _ => false,
        };
    }

    private static bool ApplyCliOption(List<string> args, List<string> passthroughArgs, PortProfileOption option,
        string effective, string installDir, string dataDir, string gameDir)
    {
        // 多 token 开关（如 ["--", "-skipToIIS"]）。
        if (option.CliArgs.Count > 0)
        {
            if (option.CliArgs[0] == "--")
            {
                for (int i = 1; i < option.CliArgs.Count; i++)
                {
                    string tok = ExpandPathTokens(
                        option.CliArgs[i].Replace("{value}", effective, StringComparison.OrdinalIgnoreCase),
                        installDir, dataDir, gameDir);
                    if (tok.Length > 0 && !passthroughArgs.Contains(tok, StringComparer.Ordinal))
                        passthroughArgs.Add(tok);
                }
                return passthroughArgs.Count > 0;
            }

            int insertAt = args.IndexOf("--");
            if (insertAt < 0) insertAt = args.Count;
            foreach (string raw in option.CliArgs)
            {
                string tok = ExpandPathTokens(
                    raw.Replace("{value}", effective, StringComparison.OrdinalIgnoreCase),
                    installDir, dataDir, gameDir);
                if (tok.Length > 0)
                    args.Insert(insertAt++, tok);
            }
            return true;
        }

        string flag = option.CliFlag.Trim();
        if (IsBooleanKind(option.Kind))
        {
            if (flag.Length == 0)
                return false;
            if (!args.Contains(flag, StringComparer.Ordinal))
                args.Add(flag);
            return true;
        }

        string mapped = MapEmittedValue(option, effective, installDir, dataDir, gameDir);
        string template = option.CliValueTemplate.Length > 0 ? option.CliValueTemplate : "{value}";
        string value = ExpandPathTokens(
            template.Replace("{value}", mapped, StringComparison.OrdinalIgnoreCase),
            installDir, dataDir, gameDir);
        if (value.Length == 0)
            return false;

        if (flag.Length == 0)
        {
            args.Add(value);
            return true;
        }

        int sepLimit = args.IndexOf("--");
        int searchLimit = sepLimit >= 0 ? sepLimit : args.Count;
        for (int i = 0; i < searchLimit; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                if (option.CliSeparateValue)
                {
                    if (i + 1 < searchLimit)
                        args[i + 1] = value;
                    else
                        args.Insert(searchLimit, value);
                }
                else
                {
                    args[i] = $"{flag}={value}";
                    if (i + 1 < searchLimit && !args[i + 1].StartsWith('-'))
                        args.RemoveAt(i + 1);
                }
                return true;
            }
            if (args[i].StartsWith(flag + "=", StringComparison.Ordinal))
            {
                if (option.CliSeparateValue)
                {
                    args[i] = flag;
                    args.Insert(i + 1, value);
                }
                else
                {
                    args[i] = $"{flag}={value}";
                }
                return true;
            }
        }

        if (option.CliSeparateValue)
        {
            args.Insert(searchLimit, flag);
            args.Insert(searchLimit + 1, value);
        }
        else
        {
            args.Insert(searchLimit, $"{flag}={value}");
        }
        return true;
    }

    private static string ResolveThemeSyncValue(PortThemeSyncSpec? spec, PortProfileOption? option, string effective,
        PortThemeContext? theme)
    {
        if (string.Equals(effective, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(effective, "none", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (option is not null
            && !IsBooleanKind(option.Kind)
            && !string.Equals(effective, "auto", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effective, "follow", StringComparison.OrdinalIgnoreCase))
        {
            if (option.ValueMap.TryGetValue(effective, out string? mapped))
                return mapped;
            if (spec is not null && spec.Map.TryGetValue(effective, out string? specMapped))
                return specMapped;
            return effective;
        }

        string preset = string.Empty;
        if (spec is not null)
        {
            if (theme is { } ctx)
            {
                if (ctx.AccentId.Length > 0 && spec.Map.TryGetValue(ctx.AccentId, out string? byAccent) && byAccent.Length > 0)
                    preset = byAccent;
                if (preset.Length == 0)
                {
                    string modeKey = ctx.IsDark ? "dark" : "light";
                    if (spec.Map.TryGetValue(modeKey, out string? byMode) && byMode.Length > 0)
                        preset = byMode;
                }
            }
            if (preset.Length == 0 && spec.Map.TryGetValue("default", out string? fallback) && fallback.Length > 0)
                preset = fallback;
            if (preset.Length == 0 && spec.DefaultValue.Length > 0)
                preset = spec.DefaultValue;
        }

        if (preset.Length == 0)
            preset = theme is { IsDark: false } ? "paper" : "ember";

        if (spec is { AppendAccent: true } && theme is { AccentHex.Length: > 0 } t && !preset.Contains(";accent=", StringComparison.OrdinalIgnoreCase))
            preset = $"{preset};accent={t.AccentHex}";

        return preset;
    }

    private static string ExpandPathTokens(string text, string installDir, string dataDir, string gameDir)
    {
        if (text.Length == 0 || !text.Contains('{', StringComparison.Ordinal))
            return text;
        return text
            .Replace("{installDir}", installDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{dataDir}", dataDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{gameDir}", gameDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EqualsDefault(string actual, string defaultValue, string kind)
    {
        string a = actual.Trim();
        string d = defaultValue.Trim();
        if (string.Equals(a, d, StringComparison.OrdinalIgnoreCase))
            return true;
        if (IsBooleanKind(kind))
            return IsTruthy(a) == IsTruthy(d);
        if (string.Equals(kind, "number", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double na)
            && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out double nd))
        {
            return Math.Abs(na - nd) < 1e-9;
        }
        return false;
    }

    internal static bool IsTruthy(string? value) =>
        (value ?? string.Empty).Trim() is "1" or "true" or "True" or "TRUE" or "yes" or "Yes" or "on" or "On";

    private static string NormalizeLocale(string? locale)
    {
        string raw = (locale ?? string.Empty).Trim();
        if (raw.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("zh-HK", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hant";
        }
        if (raw.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return "en";
        if (raw.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return "ja";
        return "zh-CN";
    }

    // ────────────────────────────────────────────── JSON 解析 ──

    private static PortLaunchProfile? ParseProfile(JsonObject? obj)
    {
        if (obj is null)
            return null;
        string id = Text(obj["id"]);
        if (id.Length == 0)
            return null;

        var pages = new List<PortProfilePage>();
        if (obj["pages"] is JsonArray pageNodes)
        {
            foreach (JsonNode? p in pageNodes)
            {
                PortProfilePage? parsed = ParsePage(p as JsonObject);
                if (parsed is not null)
                    pages.Add(parsed);
            }
        }

        return new PortLaunchProfile
        {
            Id = id,
            MatchRepos = Strings(obj["matchRepos"]),
            MatchPatterns = Strings(obj["matchPatterns"]),
            Titles = LocaleMap(obj["title"]),
            Descriptions = LocaleMap(obj["description"]),
            Badges = LocaleMap(obj["badge"]),
            Storage = ParseStorage(obj["storage"] as JsonObject, null),
            KeybindSchema = ParseKeybindSchema(obj["keybindSchema"] as JsonObject),
            Pages = pages,
            SidecarRule = ParseSidecarRule(obj["sidecarRule"] as JsonObject),
        };
    }

    private static PortSidecarRule? ParseSidecarRule(JsonObject? obj)
    {
        if (obj is null)
            return null;
        string kind = Text(obj["kind"]);
        if (kind.Length == 0)
            return null;

        var multipliers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (obj["xessMultipliers"] is JsonObject nodes)
        {
            foreach ((string key, JsonNode? value) in nodes)
            {
                string mapped = Text(value);
                if (key.Length > 0 && mapped.Length > 0)
                    multipliers[key] = mapped;
            }
        }

        return new PortSidecarRule
        {
            Kind = kind,
            DllOption = Text(obj["dllOption"]),
            DefaultDll = Text(obj["defaultDll"]),
            Interposer = Text(obj["interposer"]),
            ExclusiveOption = Text(obj["exclusiveOption"]),
            EnvKey = Text(obj["envKey"]),
            XessEnvKey = Text(obj["xessEnvKey"]),
            XessSection = Text(obj["xessSection"]) is { Length: > 0 } section ? section : "picture",
            XessGeneratorKey = Text(obj["xessGeneratorKey"]) is { Length: > 0 } gen ? gen : "frame_generator",
            XessGenerationKey = Text(obj["xessGenerationKey"]) is { Length: > 0 } g2 ? g2 : "frame_generation",
            XessMultipliers = multipliers,
        };
    }

    private static PortProfileStorage ParseStorage(JsonObject? obj, PortProfileStorage? fallback)
    {
        if (obj is null)
            return fallback ?? new PortProfileStorage();

        var sidecars = new List<PortProfileSidecar>();
        if (obj["sidecars"] is JsonArray sidecarNodes)
        {
            foreach (JsonObject sc in sidecarNodes.OfType<JsonObject>())
            {
                string id = Text(sc["id"]);
                string rel = Text(sc["relativePath"]);
                if (id.Length == 0 || rel.Length == 0)
                    continue;
                sidecars.Add(new PortProfileSidecar
                {
                    Id = id,
                    RelativePath = rel,
                    BaseDir = Text(sc["baseDir"]) is { Length: > 0 } bd ? bd : "installDir",
                    Section = Text(sc["section"]),
                    Delimiter = sc["delimiter"] is not null ? Text(sc["delimiter"]) : "=",
                    EnabledByOption = Text(sc["enabledByOption"]),
                    RequireFile = Text(sc["requireFile"]),
                    OnlyIfExists = OptionalBool(sc["onlyIfExists"]) ?? false,
                    StaticEntries = StringMapCI(sc["staticEntries"]),
                    SyncFromOptions = StringMapCI(sc["syncFromOptions"]),
                });
            }
        }
        else if (fallback is not null)
        {
            sidecars.AddRange(fallback.Sidecars);
        }

        return new PortProfileStorage
        {
            DataLayout = Text(obj["dataLayout"]) is { Length: > 0 } layout
                ? layout
                : fallback?.DataLayout ?? "direct",
            TitleId = Text(obj["titleId"]) is { Length: > 0 } tid
                ? tid
                : fallback?.TitleId ?? LauncherPortIniStore.DefaultTitleId,
            SettingsIni = obj["settingsIni"] is JsonObject si ? ParseIniSpec(si) : fallback?.SettingsIni,
            ControlsIni = obj["controlsIni"] is JsonObject ci ? ParseIniSpec(ci) : fallback?.ControlsIni,
            ThemeSync = obj["themeSync"] is JsonObject ts ? ParseThemeSync(ts) : fallback?.ThemeSync,
            Sidecars = sidecars,
        };
    }

    private static PortIniStorageSpec ParseIniSpec(JsonObject obj) => new()
    {
        RelativePath = Text(obj["relativePath"]),
        BaseDir = Text(obj["baseDir"]),
        FallbackPaths = Strings(obj["fallbackPaths"]),
        DefaultKeyword = Text(obj["defaultKeyword"]) is { Length: > 0 } kw ? kw : "default",
        ElideDefault = OptionalBool(obj["elideDefault"]) ?? true,
        Sectionless = OptionalBool(obj["sectionless"]) ?? false,
        Delimiter = obj["delimiter"] is not null ? Text(obj["delimiter"]) : " = ",
        KeysSection = obj["keysSection"] is not null ? Text(obj["keysSection"]) : string.Empty,
        EnvVar = Text(obj["envVar"]),
        EnabledByOption = Text(obj["enabledByOption"]),
        UnboundToken = obj["unboundToken"] is not null ? Text(obj["unboundToken"]) : "none",
        Sections = Strings(obj["sections"]),
    };

    private static PortThemeSyncSpec ParseThemeSync(JsonObject obj) => new()
    {
        EnvVar = Text(obj["envVar"]),
        EnabledByOption = Text(obj["enabledByOption"]),
        DefaultValue = Text(obj["defaultValue"]),
        AppendAccent = OptionalBool(obj["appendAccent"]) ?? false,
        Map = StringMapCI(obj["map"]),
    };

    private static PortKeybindSchema? ParseKeybindSchema(JsonObject? obj)
    {
        if (obj is null)
            return null;

        var settings = new List<PortProfileOption>();
        if (obj["settings"] is JsonArray settingNodes)
        {
            foreach (JsonObject item in settingNodes.OfType<JsonObject>())
            {
                PortProfileOption? parsed = ParseOption(item, defaultTarget: "controls-ini");
                if (parsed is not null)
                    settings.Add(parsed);
            }
        }

        var groups = new List<PortKeybindGroup>();
        if (obj["groups"] is JsonArray groupNodes)
        {
            foreach (JsonObject g in groupNodes.OfType<JsonObject>())
            {
                string id = Text(g["id"]);
                var actions = new List<PortKeybindAction>();
                if (g["actions"] is JsonArray actionNodes)
                {
                    foreach (JsonObject a in actionNodes.OfType<JsonObject>())
                    {
                        string key = Text(a["key"]);
                        if (key.Length == 0)
                            continue;
                        actions.Add(new PortKeybindAction
                        {
                            Key = key,
                            Labels = LocaleMap(a["label"]),
                            Descriptions = LocaleMap(a["description"]),
                            DefaultBinding = ScalarText(a["default"]),
                            DefaultSecondary = ScalarText(a["defaultSecondary"]),
                            Section = Text(a["section"]),
                            WriteNoneWhenEmpty = OptionalBool(a["writeNoneWhenEmpty"]) ?? false,
                        });
                    }
                }
                if (actions.Count > 0)
                {
                    groups.Add(new PortKeybindGroup
                    {
                        Id = id.Length > 0 ? id : $"group-{groups.Count + 1}",
                        Labels = LocaleMap(g["label"]),
                        Actions = actions,
                    });
                }
            }
        }

        return new PortKeybindSchema
        {
            DualSlot = OptionalBool(obj["dualSlot"]) ?? false,
            Settings = settings,
            Groups = groups,
        };
    }

    private static PortProfilePage? ParsePage(JsonObject? obj)
    {
        if (obj is null)
            return null;
        string id = Text(obj["id"]);
        if (id.Length == 0)
            return null;

        var sections = new List<PortProfileSection>();
        if (obj["sections"] is JsonArray sectionNodes)
        {
            foreach (JsonObject s in sectionNodes.OfType<JsonObject>())
            {
                PortProfileSection? parsed = ParseSection(s);
                if (parsed is not null)
                    sections.Add(parsed);
            }
        }

        return new PortProfilePage
        {
            Id = id,
            Titles = LocaleMap(obj["title"]),
            Descriptions = LocaleMap(obj["description"]),
            IconGlyph = Text(obj["iconGlyph"]) is { Length: > 0 } glyph ? glyph : "\uE713",
            Searchable = OptionalBool(obj["searchable"]) ?? false,
            FirstLaunch = OptionalBool(obj["firstLaunch"]) ?? false,
            Sections = sections,
        };
    }

    private static PortProfileSection? ParseSection(JsonObject? obj)
    {
        if (obj is null)
            return null;

        var options = new List<PortProfileOption>();
        if (obj["options"] is JsonArray optionNodes)
        {
            foreach (JsonObject o in optionNodes.OfType<JsonObject>())
            {
                PortProfileOption? parsed = ParseOption(o);
                if (parsed is not null)
                    options.Add(parsed);
            }
        }

        if (options.Count == 0)
            return null;

        return new PortProfileSection
        {
            Id = Text(obj["id"]),
            Titles = LocaleMap(obj["title"]),
            Descriptions = LocaleMap(obj["description"]),
            Collapsible = OptionalBool(obj["collapsible"]) ?? false,
            DefaultExpanded = OptionalBool(obj["defaultExpanded"]) ?? true,
            Options = options,
        };
    }

    private static PortProfileOption? ParseOption(JsonObject? obj, string defaultTarget = "ini")
    {
        if (obj is null)
            return null;
        string key = Text(obj["key"]);
        if (key.Length == 0)
            return null;

        string target = Text(obj["target"]) is { Length: > 0 } t ? t : defaultTarget;
        string targetKey = Text(obj["targetKey"]) is { Length: > 0 } tk ? tk : key;
        string kind = Text(obj["kind"]) is { Length: > 0 } k ? k : "select";

        return new PortProfileOption
        {
            Key = key,
            Kind = kind,
            Labels = LocaleMap(obj["label"]),
            Descriptions = LocaleMap(obj["description"]),
            Placeholders = LocaleMap(obj["placeholder"]),
            DefaultValue = ScalarText(obj["default"]),
            DefaultAlias = ScalarText(obj["defaultAlias"]),
            Choices = ParseChoices(obj["choices"]),
            Min = OptionalNumber(obj["min"]),
            Max = OptionalNumber(obj["max"]),
            Step = OptionalNumber(obj["step"]),
            Unit = Text(obj["unit"]),
            Nullable = OptionalBool(obj["nullable"]) ?? false,
            Advanced = OptionalBool(obj["advanced"]) ?? false,
            AtLaunch = OptionalBool(obj["atLaunch"]) ?? false,
            FirstLaunch = OptionalBool(obj["firstLaunch"]) ?? false,
            PathMode = Text(obj["pathMode"]),
            Target = target,
            Section = Text(obj["section"]),
            TargetKey = targetKey,
            SidecarId = Text(obj["sidecarId"]),
            CliFlag = Text(obj["cliFlag"]),
            CliArgs = Strings(obj["cliArgs"]),
            CliValueTemplate = Text(obj["cliValueTemplate"]) is { Length: > 0 } tmpl ? tmpl : "{value}",
            CliSeparateValue = OptionalBool(obj["cliSeparateValue"]) ?? true,
            EmitWhen = Text(obj["emitWhen"]) is { Length: > 0 } ew ? ew : "nonDefault",
            EnvTrueValue = obj["envTrueValue"] is not null ? ScalarText(obj["envTrueValue"]) : "1",
            EnvFalseValue = obj["envFalseValue"] is not null ? ScalarText(obj["envFalseValue"]) : "0",
            EnvJoinSeparator = Text(obj["envJoinSeparator"]),
            EnvJoinToken = Text(obj["envJoinToken"]),
            CompanionEnv = StringMapOrdinal(obj["companionEnv"]),
            ValueMap = StringMapCI(obj["valueMap"]),
            SpecialRule = Text(obj["specialRule"]),
            Layout = Text(obj["layout"]),
            DependsOn = ParseCondition(obj["dependsOn"] as JsonObject),
        };
    }

    private static IReadOnlyList<PortProfileChoice> ParseChoices(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];

        var list = new List<PortProfileChoice>(array.Count);
        foreach (JsonNode? item in array)
        {
            if (item is JsonValue scalar)
            {
                string value = ScalarText(scalar);
                if (value.Length > 0)
                    list.Add(new PortProfileChoice { Value = value });
                continue;
            }
            if (item is not JsonObject obj)
                continue;
            string v = ScalarText(obj["value"]);
            list.Add(new PortProfileChoice
            {
                Value = v,
                Labels = LocaleMap(obj["label"]),
                Descriptions = LocaleMap(obj["description"]),
            });
        }
        return list;
    }

    private static PortOptionCondition? ParseCondition(JsonObject? obj)
    {
        if (obj is null)
            return null;
        string key = Text(obj["key"]);
        if (key.Length == 0)
            return null;
        return new PortOptionCondition
        {
            Key = key,
            EqualsValue = obj["equals"] is not null ? ScalarText(obj["equals"]) : null,
            NotEqualsValue = obj["notEquals"] is not null ? ScalarText(obj["notEquals"]) : null,
            Truthy = OptionalBool(obj["truthy"]),
        };
    }

    private static IReadOnlyDictionary<string, string> LocaleMap(JsonNode? node)
    {
        if (node is null) return System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
        var map = new Dictionary<string, string>((node as JsonObject)?.Count ?? 1, StringComparer.OrdinalIgnoreCase);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = Text(value);
                if (key.Length > 0 && text.Length > 0)
                    map[key] = text;
            }
        }
        else if (node is JsonValue val)
        {
            string text = Text(val);
            if (text.Length > 0)
                map["zh-CN"] = text;
        }
        return map;
    }

    private static IReadOnlyDictionary<string, string> StringMapCI(JsonNode? node)
    {
        if (node is null) return System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = ScalarText(value);
                if (key.Length > 0)
                    map[key] = text;
            }
        }
        return map;
    }

    private static IReadOnlyDictionary<string, string> StringMapOrdinal(JsonNode? node)
    {
        if (node is null) return System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = ScalarText(value);
                if (key.Length > 0)
                    map[key] = text;
            }
        }
        return map;
    }

    private static IReadOnlyList<string> Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(ScalarText).Where(v => v.Length > 0).ToArray()
            : [];

    private static string Text(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue(out string? text) ? text ?? string.Empty : string.Empty;

    private static string ScalarText(JsonNode? node)
    {
        if (node is not JsonValue val)
            return string.Empty;
        if (val.TryGetValue(out string? s))
            return s ?? string.Empty;
        if (val.TryGetValue(out bool b))
            return b ? "true" : "false";
        if (val.TryGetValue(out long l))
            return l.ToString(CultureInfo.InvariantCulture);
        if (val.TryGetValue(out double d) && double.IsFinite(d))
            return d.ToString("0.######", CultureInfo.InvariantCulture);
        return string.Empty;
    }

    private static double? OptionalNumber(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue(out double n) && double.IsFinite(n) ? n : null;

    private static bool? OptionalBool(JsonNode? node)
    {
        if (node is not JsonValue val)
            return null;
        if (val.TryGetValue(out bool flag))
            return flag;
        return null;
    }
}
