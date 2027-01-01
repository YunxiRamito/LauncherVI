using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal sealed record WorkshopItem(
    string Id,
    string Kind,
    string PackageMode,
    string Version,
    string MinLauncherVersion,
    string Author,
    IReadOnlyDictionary<string, string> Titles,
    IReadOnlyDictionary<string, string> Descriptions,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> TargetRepos,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Tags,
    string? SourceUrl,
    string? PackageUrl,
    string? PackageSha256,
    long SizeBytes,
    int Downloads,
    bool Featured,
    string PublishedAt,
    string Changelog,
    LauncherThemeCatalogEntry? ThemeEntry = null,
    string SubmittedBy = "",
    string InstallLayout = LauncherWorkshopCatalogParser.LayoutModsDir,
    IReadOnlyList<string>? ProxyFiles = null,
    string ProxyMarker = "",
    string ConfigPath = "",
    bool BackupNotice = false,
    IReadOnlyDictionary<string, string>? BackupNoticeTexts = null,
    IReadOnlyList<string>? Dependencies = null,
    IReadOnlyDictionary<string, string>? Changelogs = null,
    Uri? PreviewImage = null)
{
    internal IReadOnlyList<string> EffectiveProxyFiles => ProxyFiles ?? [];
    internal string PackageHosting { get; init; } = "";
    internal WorkshopPack? Pack { get; init; }
    internal string UpdatedAt { get; init; } = "";
    internal IReadOnlyList<Uri> PreviewImages { get; init; } = [];
    internal IReadOnlyList<WorkshopCompanionPlugin> CompanionPlugins { get; init; } = [];

    internal bool TryPackage(out Uri? uri) =>
        LauncherWorkshopCatalogParser.TryPackage(PackageUrl, PackageHosting, SizeBytes, PackageSha256, out uri);

    // Older catalogues omit "mods" for genuine repository extras. Only an explicit
    // empty mapping and an original HTTPS link identify a reference-only listing.
    internal bool EmptyModMapping { get; init; }
    internal bool SourceOnly => EmptyModMapping && Kind == "mod" && PackageMode == "mod-extra" &&
        string.IsNullOrWhiteSpace(PackageUrl) && !string.IsNullOrWhiteSpace(SourceUrl);

    internal IReadOnlyList<string> EffectiveDependencies =>
        Kind == "mod" && InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins &&
        Dependencies?.Contains(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparer.OrdinalIgnoreCase) != true
            ? [LauncherWorkshopCatalogParser.ViseRuntimeId, .. Dependencies ?? []]
            : Dependencies ?? [];

    internal bool IsThemeBlocked(bool themePlaybackSupported) =>
        !themePlaybackSupported && string.Equals(Kind, "theme", StringComparison.OrdinalIgnoreCase) &&
        ThemeEntry?.ThemeSchema != 2;

    internal bool MatchesThemeTags(bool animation, bool sound, bool dualMode) =>
        (!animation || Tags.Contains("animation")) && (!sound || Tags.Contains("sound")) &&
        (!dualMode || Tags.Contains("dualMode"));

    internal string DisplayAuthor =>
        !string.IsNullOrWhiteSpace(SubmittedBy) &&
        !string.Equals(SubmittedBy, Author, StringComparison.OrdinalIgnoreCase)
            ? $"{Author} (@{SubmittedBy})"
            : (string.IsNullOrWhiteSpace(Author) ? "Community" : Author);

    internal string LocalizedTitle(string language) =>
        PickLocalized(Titles, language, Id);

    internal string LocalizedDescription(string language) =>
        PickLocalized(Descriptions, language, string.Empty);

    internal string LocalizedChangelog(string language) =>
        Changelogs is { Count: > 0 }
            ? PickLocalized(Changelogs, language, Changelog)
            : Changelog;

    internal string LocalizedBackupNotice(string language, string defaultFallback)
    {
        if (!BackupNotice)
            return string.Empty;
        if (BackupNoticeTexts is { Count: > 0 })
            return PickLocalized(BackupNoticeTexts, language, defaultFallback);
        return defaultFallback;
    }

    internal static string PickLocalized(IReadOnlyDictionary<string, string> map, string language, string fallback)
    {
        if (map.Count == 0)
            return fallback;
        if (!string.IsNullOrWhiteSpace(language))
        {
            if (map.TryGetValue(language, out var exact) && !string.IsNullOrWhiteSpace(exact))
                return exact;
            if (string.Equals(language, "zh-Hant", StringComparison.OrdinalIgnoreCase) &&
                map.TryGetValue("zh-TW", out var tw) && !string.IsNullOrWhiteSpace(tw))
                return tw;
            if (string.Equals(language, "zh-TW", StringComparison.OrdinalIgnoreCase) &&
                map.TryGetValue("zh-Hant", out var hant) && !string.IsNullOrWhiteSpace(hant))
                return hant;
        }
        foreach (string key in new[] { "zh-CN", "en", "zh-TW", "zh-Hant", "ja" })
        {
            if (map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                return val;
        }
        foreach (var pair in map)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }
        return fallback;
    }
}

internal sealed record WorkshopCompanionPlugin(
    string Id,
    bool Required,
    IReadOnlyDictionary<string, string> Reasons)
{
    internal string LocalizedReason(string language) =>
        WorkshopItem.PickLocalized(Reasons, language, string.Empty);
}

internal enum WorkshopCompanionState
{
    NotInstalled,
    UpdateAvailable,
    Installed,
    Unavailable,
}

internal sealed record ResolvedWorkshopCompanion(
    WorkshopCompanionPlugin Declaration,
    WorkshopItem? PluginItem,
    WorkshopCompanionState State,
    string? InstalledVersion = null,
    string? UnavailableReason = null)
{
    internal bool IsSelectable => CanInstallOrUpdate && !Declaration.Required;
    internal bool IsCheckedByDefault => State == WorkshopCompanionState.Installed || CanInstallOrUpdate;

    internal bool CanInstallOrUpdate =>
        PluginItem is not null &&
        State is WorkshopCompanionState.NotInstalled or WorkshopCompanionState.UpdateAvailable;
}

internal sealed record WorkshopDependencyPlan(
    IReadOnlyList<WorkshopItem> OrderedInstallList,
    IReadOnlyList<WorkshopItem> MissingDependencies,
    IReadOnlyList<string> UnresolvedDependencyIds,
    bool CycleDetected,
    IReadOnlyList<string> CycleIds);

internal sealed record WorkshopCatalogSnapshot(
    IReadOnlyList<WorkshopItem> Items,
    string UpdatedAt,
    string? ExtensionsError = null,
    string? ThemesError = null,
    bool ExtensionsFromCache = false,
    bool ThemesPartial = false);

/// <summary>
/// Pure parsing, URL allowlisting, and merging logic for the unified Workshop catalog
/// (website /api/launcher/extensions + R2 theme-packs/themes.json).
/// Kept WinUI-free so console unit checks can exercise it directly.
/// </summary>
internal static partial class LauncherWorkshopCatalogParser
{
    internal const string ExtensionsCatalogPath = "/api/launcher/extensions";
    internal const string ExtensionsDownloadReportPath = "/api/launcher/extensions/download";
    internal const string WebWorkshopSubmitPath = "/workshop/#submit";

    internal const string ExtensionsCatalogUrl = "https://vi.ramirinko.top/api/launcher/extensions";
    internal const string ExtensionsDownloadReportUrl = "https://vi.ramirinko.top/api/launcher/extensions/download";
    internal const string PublicAssetsBaseUrl = "https://dl.ramirinko.top/";
    internal const string WebWorkshopSubmitUrl = "https://vi.ramirinko.top/workshop/#submit";

    internal const string LayoutModsDir = "mods-dir";
    internal const string LayoutAutoLarp = "auto-larp";
    internal const string LayoutProxyRoot = "proxy-root";
    internal const string LayoutAppDataMods = "appdata-mods";
    internal const string LayoutVisePlugins = "vise-plugins";
    internal const string ViseRuntimeId = "community.vise";
    internal const string PandaMartV8Hash = "2d94928f734d1322f9f81bba1fbfa65606c979722c25d1f4d044420919123a99";

    private const int MaxProxyFiles = 8;
    private const int MaxProxyMarkerLength = 128;
    private const int MaxCompanionPlugins = 8;
    private const int MaxCompanionReasonLength = 200;
    private static readonly IReadOnlyDictionary<string, string> s_emptyLocalizedMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> s_allowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "dl.ramirinko.top",
        "api.ramirinko.top",
    };

    private static readonly HashSet<string> s_allowedLayouts = new(StringComparer.OrdinalIgnoreCase)
    {
        LayoutModsDir,
        LayoutAutoLarp,
        LayoutProxyRoot,
        LayoutAppDataMods,
        LayoutVisePlugins,
    };

    // Artwork uses a narrower policy than install packages. Check the unnormalized
    // path first so URI decoding cannot hide a traversal or an alternate authority.
    internal static Uri? PreviewUri(string? raw, bool theme)
    {
        if (raw is not { Length: > 0 and <= 512 } ||
            !raw.StartsWith(PublicAssetsBaseUrl + (theme ? "theme-packs/" : "workshop/"), StringComparison.Ordinal))
            return null;
        foreach (string part in raw[PublicAssetsBaseUrl.Length..].Split('/'))
            if (part.Length is 0 or > 128 || part is "." or ".." ||
                part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return null;
        return Path.GetExtension(raw).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp"
            ? new Uri(raw, UriKind.Absolute) : null;
    }

    internal static bool ValidPackageMetadata(long bytes, string? hash) =>
        bytes is > 0 and <= LauncherWorkshopStore.MaxPackageBytes && HostedDownloads.Digest(hash);

    // A listing may be browsed without a digest. Resolving a download always requires both pins.
    internal static bool TryPackage(string? raw, string hosting, long bytes, string? hash, out Uri? uri)
    {
        uri = null;
        if (!ValidPackageMetadata(bytes, hash)) return false;
        return hosting.Length == 0
            ? IsAllowedPackageUrl(raw, out uri)
            : HostedDownloads.ValidUrl(raw, hosting, out uri);
    }

    internal static bool IsAllowedPackageUrl(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim();
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Contains("..", StringComparison.Ordinal) ||
                trimmed.StartsWith('/') ||
                trimmed.Contains("://", StringComparison.Ordinal))
                return false;
            trimmed = PublicAssetsBaseUrl + trimmed.TrimStart('/');
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(parsed.UserInfo) || !parsed.IsDefaultPort)
            return false;
        if (!s_allowedHosts.Contains(parsed.Host))
            return false;
        uri = parsed;
        return true;
    }

    internal static string NormalizeInstallLayout(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return LayoutModsDir;
        string trimmed = raw.Trim().ToLowerInvariant();
        return s_allowedLayouts.Contains(trimmed) ? trimmed : LayoutModsDir;
    }

    /// <summary>
    /// Normalizes an optional <c>configPath</c> token to a safe allowlisted form:
    /// <c>%LOCALAPPDATA%/&lt;rel&gt;</c>, <c>%APPDATA%/&lt;rel&gt;</c>, <c>{repoDir}</c>, or <c>{repoDir}/&lt;rel&gt;</c>.
    /// Rejects drive paths, UNC paths, traversal segments (<c>.</c> / <c>..</c>), and invalid filename characters.
    /// </summary>
    internal static string NormalizeSafeConfigPathToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string normalized = raw.Trim().Replace('\\', '/');
        if (normalized.Length > 260)
            return string.Empty;

        string prefix;
        string rest;
        bool requireSubpath;
        if (normalized.StartsWith("%LOCALAPPDATA%", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "%LOCALAPPDATA%";
            rest = normalized["%LOCALAPPDATA%".Length..];
            requireSubpath = true;
        }
        else if (normalized.StartsWith("%APPDATA%", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "%APPDATA%";
            rest = normalized["%APPDATA%".Length..];
            requireSubpath = true;
        }
        else if (normalized.StartsWith("{repoDir}", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "{repoDir}";
            rest = normalized["{repoDir}".Length..];
            requireSubpath = false;
        }
        else
        {
            return string.Empty;
        }

        if (rest.Length == 0)
            return requireSubpath ? string.Empty : prefix;
        if (!rest.StartsWith('/'))
            return string.Empty;

        string trimmedRest = rest.Trim('/');
        if (trimmedRest.Length == 0)
            return requireSubpath ? string.Empty : prefix;

        string[] segments = trimmedRest.Split('/');
        char[] invalidChars = Path.GetInvalidFileNameChars();
        var cleanSegments = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
                return string.Empty;
            if (seg.Contains(':') || seg.IndexOfAny(invalidChars) >= 0)
                return string.Empty;
            string trimmedSeg = seg.Trim();
            if (trimmedSeg.Length == 0 || trimmedSeg is "." or ".." || trimmedSeg.EndsWith('.'))
                return string.Empty;
            cleanSegments.Add(trimmedSeg);
        }

        return cleanSegments.Count == 0
            ? (requireSubpath ? string.Empty : prefix)
            : $"{prefix}/{string.Join('/', cleanSegments)}";
    }

    /// <summary>
    /// Safely resolves an allowlisted <c>configPath</c> token to a full local path strictly inside
    /// <c>%LOCALAPPDATA%</c>, <c>%APPDATA%</c>, or <paramref name="repoDir"/>, rejecting any traversal or reparse points.
    /// </summary>
    internal static bool TryResolveSafeConfigPath(
        string? rawToken,
        string? repoDir,
        out string resolvedPath,
        string? localAppDataOverride = null,
        string? appDataOverride = null)
    {
        resolvedPath = string.Empty;
        string token = NormalizeSafeConfigPathToken(rawToken);
        if (token.Length == 0)
            return false;

        string baseRoot;
        string rel;
        if (token.StartsWith("%LOCALAPPDATA%/", StringComparison.Ordinal))
        {
            baseRoot = localAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            rel = token["%LOCALAPPDATA%/".Length..];
        }
        else if (token.StartsWith("%APPDATA%/", StringComparison.Ordinal))
        {
            baseRoot = appDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            rel = token["%APPDATA%/".Length..];
        }
        else if (string.Equals(token, "{repoDir}", StringComparison.Ordinal))
        {
            baseRoot = repoDir ?? string.Empty;
            rel = string.Empty;
        }
        else if (token.StartsWith("{repoDir}/", StringComparison.Ordinal))
        {
            baseRoot = repoDir ?? string.Empty;
            rel = token["{repoDir}/".Length..];
        }
        else
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(baseRoot) || !Path.IsPathFullyQualified(baseRoot))
            return false;

        string fullRoot;
        string fullCandidate;
        try
        {
            fullRoot = Path.GetFullPath(baseRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullCandidate = rel.Length == 0
                ? fullRoot
                : Path.GetFullPath(Path.Combine(fullRoot, rel.Replace('/', Path.DirectorySeparatorChar)))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        bool contained = string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase)
            || fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!contained)
            return false;

        if (HasReparseSegment(fullRoot, fullCandidate))
            return false;

        resolvedPath = fullCandidate;
        return true;
    }

    private static bool HasReparseSegment(string fullRoot, string fullTarget)
    {
        try
        {
            var rootInfo = new DirectoryInfo(fullRoot);
            if (rootInfo.Exists && rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;

            string current = fullRoot;
            while (current.Length < fullTarget.Length)
            {
                int next = fullTarget.IndexOf(Path.DirectorySeparatorChar, current.Length + 1);
                if (next < 0)
                    next = fullTarget.Length;
                current = fullTarget[..next];
                if (Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                else if (File.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Resolves prerequisite <c>dependencies</c> in topological order (dependencies first, root last)
    /// while guarding against cycles and skipping already-installed dependency IDs.
    /// </summary>
    internal static WorkshopDependencyPlan ResolveDependencies(
        WorkshopItem root,
        IReadOnlyList<WorkshopItem> catalog,
        IReadOnlySet<string> alreadyInstalledIds)
    {
        var byId = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                continue;
            // Prefer matching kind (mod -> mod), otherwise keep first entry.
            if (!byId.TryGetValue(item.Id, out var existing) ||
                (!string.Equals(existing.Kind, root.Kind, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(item.Kind, root.Kind, StringComparison.OrdinalIgnoreCase)))
            {
                byId[item.Id] = item;
            }
        }

        var ordered = new List<WorkshopItem>();
        var missing = new List<WorkshopItem>();
        var unresolved = new List<string>();
        var unresolvedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cycleIds = new List<string>();
        var cycleSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool cycleDetected = false;

        void Visit(WorkshopItem current, bool isRoot)
        {
            visiting.Add(current.Id);
            foreach (string depId in current.EffectiveDependencies)
            {
                if (string.IsNullOrWhiteSpace(depId))
                    continue;
                if (string.Equals(depId, current.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (visiting.Contains(depId))
                {
                    cycleDetected = true;
                    if (cycleSeen.Add(depId))
                        cycleIds.Add(depId);
                    continue;
                }
                if (alreadyInstalledIds.Contains(depId))
                    continue;
                if (visited.Contains(depId))
                    continue;
                if (!byId.TryGetValue(depId, out var depItem))
                {
                    if (unresolvedSeen.Add(depId))
                        unresolved.Add(depId);
                    continue;
                }
                Visit(depItem, isRoot: false);
            }
            visiting.Remove(current.Id);
            if (visited.Add(current.Id))
            {
                ordered.Add(current);
                if (!isRoot)
                    missing.Add(current);
            }
        }

        Visit(root, isRoot: true);
        return new WorkshopDependencyPlan(ordered, missing, unresolved, cycleDetected, cycleIds);
    }

    internal static bool IsValidExtensionId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string id = raw.Trim();
        if (id.Length is < 2 or > 80)
            return false;
        if (!char.IsAsciiLetterOrDigit(id[0]) || id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (char c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Resolves a Mod's declared <c>companionPlugins</c> strictly against audited <c>kind == "plugin"</c>
    /// entries in the Workshop catalog (checked via <see cref="WorkshopItem.TryPackage"/>,
    /// <see cref="LauncherVersionRequirement.Allows"/>, and <see cref="LauncherWorkshopStore.IsBundledWidgetId"/>).
    /// </summary>
    internal static IReadOnlyList<ResolvedWorkshopCompanion> ResolveCompanionPlugins(
        WorkshopItem mod,
        IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyList<WorkshopInstalledRecord> installedRecords,
        IReadOnlySet<string>? builtInPluginIds = null,
        IReadOnlyDictionary<string, string>? loadedPluginVersions = null,
        Version? currentLauncherVersion = null)
    {
        if (!string.Equals(mod.Kind, "mod", StringComparison.OrdinalIgnoreCase) || mod.CompanionPlugins.Count == 0)
            return [];

        return ResolveCompanionDeclarations(
            mod.CompanionPlugins,
            mod.Id,
            catalog,
            installedRecords,
            builtInPluginIds,
            loadedPluginVersions,
            currentLauncherVersion);
    }

    internal static IReadOnlyList<ResolvedWorkshopCompanion> ResolveCompanionDeclarations(
        IReadOnlyList<WorkshopCompanionPlugin> declarations,
        string? excludeSelfId,
        IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyList<WorkshopInstalledRecord> installedRecords,
        IReadOnlySet<string>? builtInPluginIds = null,
        IReadOnlyDictionary<string, string>? loadedPluginVersions = null,
        Version? currentLauncherVersion = null)
    {
        if (declarations.Count == 0)
            return [];

        var pluginsById = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in catalog)
        {
            if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(item.Id) &&
                !pluginsById.ContainsKey(item.Id))
            {
                pluginsById[item.Id] = item;
            }
        }

        var installedPlugins = new Dictionary<string, WorkshopInstalledRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in installedRecords)
        {
            if (string.Equals(rec.Kind, "plugin", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(rec.Id) &&
                !string.IsNullOrWhiteSpace(rec.InstalledPath) &&
                Directory.Exists(rec.InstalledPath) &&
                !installedPlugins.ContainsKey(rec.Id))
            {
                installedPlugins[rec.Id] = rec;
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<ResolvedWorkshopCompanion>(declarations.Count);
        foreach (var decl in declarations)
        {
            if (!IsValidExtensionId(decl.Id))
                continue;
            if (!string.IsNullOrWhiteSpace(excludeSelfId) &&
                string.Equals(decl.Id, excludeSelfId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(decl.Id))
                continue;

            if (LauncherWorkshopStore.IsBundledWidgetId(decl.Id))
            {
                resolved.Add(new ResolvedWorkshopCompanion(decl, null, WorkshopCompanionState.Unavailable, UnavailableReason: "bundled"));
                continue;
            }

            if (!pluginsById.TryGetValue(decl.Id, out var pluginItem))
            {
                resolved.Add(new ResolvedWorkshopCompanion(decl, null, WorkshopCompanionState.Unavailable, UnavailableReason: "missing"));
                continue;
            }

            if (LauncherWorkshopStore.IsBundledWidgetId(pluginItem.Id) ||
                string.Equals(pluginItem.PackageMode, "builtin", StringComparison.OrdinalIgnoreCase) ||
                (builtInPluginIds is not null && builtInPluginIds.Contains(pluginItem.Id)))
            {
                resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Unavailable, UnavailableReason: "builtin"));
                continue;
            }

            bool hasRecord = installedPlugins.TryGetValue(pluginItem.Id, out var existingRecord);
            string? loadedVersion = null;
            bool isLoaded = loadedPluginVersions is not null && loadedPluginVersions.TryGetValue(pluginItem.Id, out loadedVersion);
            bool isInstalled = hasRecord || isLoaded;
            string? installedVersion = hasRecord ? existingRecord!.Version : loadedVersion;

            bool launcherAllowed = LauncherVersionRequirement.Allows(pluginItem.MinLauncherVersion, currentLauncherVersion);
            bool hasTrustedPackage = pluginItem.TryPackage(out _);

            if (isInstalled)
            {
                bool hasUpdate = LauncherWorkshopStore.HasPluginUpdate(installedVersion, pluginItem.Version);
                if (!hasUpdate)
                {
                    resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Installed, installedVersion));
                    continue;
                }
                if (!launcherAllowed)
                {
                    resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Unavailable, installedVersion, "launcher-version"));
                    continue;
                }
                if (!hasTrustedPackage)
                {
                    resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Unavailable, installedVersion, "package"));
                    continue;
                }
                resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.UpdateAvailable, installedVersion));
                continue;
            }

            if (!launcherAllowed)
            {
                resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Unavailable, UnavailableReason: "launcher-version"));
                continue;
            }
            if (!hasTrustedPackage)
            {
                resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.Unavailable, UnavailableReason: "package"));
                continue;
            }

            resolved.Add(new ResolvedWorkshopCompanion(decl, pluginItem, WorkshopCompanionState.NotInstalled));
        }

        return resolved;
    }

    internal static (IReadOnlyList<WorkshopItem> Items, IReadOnlyDictionary<string, int> ThemeDownloads, string UpdatedAt) ParseExtensionsJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Workshop catalog must be a JSON object.");

        string updatedAt = ReadString(root, "updatedAt");
        var themeDownloads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("themeDownloads", out var tdEl) && tdEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in tdEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int count) && count > 0)
                    themeDownloads[prop.Name] = count;
            }
        }

        var list = new List<WorkshopItem>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                string id = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                string kind = ReadString(item, "kind", "plugin").ToLowerInvariant();
                if (kind is not ("plugin" or "mod" or "theme"))
                    continue;

                string? pkgUrl = null;
                string? pkgSha = null;
                string hosting = "";
                long sizeBytes = 0;
                string minimum = LauncherVersionRequirement.Read(item);
                string installLayout = NormalizeInstallLayout(ReadString(item, "installLayout", LayoutModsDir));
                // Earlier clients default unknown layouts to mods/. Never expose VISE archives as generic packages.
                bool vise = kind == "mod" && installLayout == LayoutVisePlugins;
                if (item.TryGetProperty(vise ? "visePackage" : "package", out var pkg) && pkg.ValueKind == JsonValueKind.Object)
                {
                    string rawSha = ReadString(pkg, "sha256");
                    if (HostedDownloads.Digest(rawSha))
                        pkgSha = rawSha.ToLowerInvariant();
                    if (pkg.TryGetProperty("sizeBytes", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                        sizeEl.TryGetInt64(out sizeBytes);
                    string url = ReadString(pkg, "url");
                    string mode = ReadString(pkg, "hosting");
                    if (mode is "author" or "github")
                    {
                        hosting = mode;
                        if (kind is "mod" or "plugin" && Version.TryParse(minimum, out var required) &&
                            required >= new Version(1, 0, 3) && TryPackage(url, mode, sizeBytes, pkgSha, out _))
                            pkgUrl = url;
                    }
                    else if (IsAllowedPackageUrl(url, out var validUri))
                        pkgUrl = validUri!.AbsoluteUri;
                }

                WorkshopPack? pack = null;
                if (ReadString(item, "packageMode") == "mod-pack" || item.TryGetProperty("pack", out var rawPack) &&
                    rawPack.ValueKind != JsonValueKind.Null)
                {
                    pack = ReadPack(item, id, minimum);
                    if (pack == null) continue;
                    sizeBytes = pack.Components.Sum(c => c.SizeBytes);
                }
                if (kind == "theme" && sizeBytes > LauncherThemeCatalog.MaxPackBytes) continue;
                if (vise && !ValidPackageMetadata(sizeBytes, pkgSha))
                    pkgUrl = null;

                // Early v8 catalogues used the pre-VISE layout. Only reinterpret the
                // reviewed original archive, after normal download checks have run.
                if (kind == "mod" && id == "PandaMart" && ReadString(item, "version") == "8" &&
                    ReadString(item, "packageMode") == "mod-package" && installLayout == LayoutModsDir &&
                    pkgUrl != null && pkgSha == PandaMartV8Hash && sizeBytes == 297836225 &&
                    ReadStringArray(item, "targetRepos") is ["skuza-oss/vodka"])
                    installLayout = LayoutVisePlugins;

                int downloads = 0;
                if (item.TryGetProperty("downloads", out var dlEl) && dlEl.ValueKind == JsonValueKind.Number)
                    dlEl.TryGetInt32(out downloads);

                bool featured = item.TryGetProperty("featured", out var featEl) && featEl.ValueKind == JsonValueKind.True;

                var proxyFiles = ReadSafeFlatFileNames(item, "proxyFiles", MaxProxyFiles);
                string rawProxyMarker = ReadString(item, "proxyMarker").Trim();
                string proxyMarker = rawProxyMarker.Length > MaxProxyMarkerLength
                    ? rawProxyMarker[..MaxProxyMarkerLength]
                    : rawProxyMarker;
                string configPath = NormalizeSafeConfigPathToken(ReadString(item, "configPath"));
                var (backupNotice, backupNoticeTexts) = ReadBackupNotice(item, "backupNotice");
                var dependencies = ReadDependencies(item, "dependencies", id);
                var companionPlugins = ReadCompanionPlugins(item, "companionPlugins", id, kind);
                var changelogs = ReadLocalizedMap(item, "changelog");
                string defaultChangelog = WorkshopItem.PickLocalized(changelogs, "zh-CN", string.Empty);

                list.Add(new WorkshopItem(
                    Id: id,
                    Kind: kind,
                    PackageMode: ReadString(item, "packageMode", kind == "plugin" ? "code-plugin" : "mod-extra"),
                    Version: ReadString(item, "version", "1.0.0"),
                    MinLauncherVersion: minimum,
                    Author: ReadString(item, "author", "Community"),
                    Titles: ReadLocalizedMap(item, "title"),
                    Descriptions: ReadLocalizedMap(item, "description"),
                    Categories: ReadStringArray(item, "categories"),
                    TargetRepos: ReadStringArray(item, "targetRepos"),
                    Capabilities: ReadStringArray(item, "capabilities"),
                    Tags: ReadStringArray(item, "tags"),
                    SourceUrl: ReadHttpsUrl(item, "sourceUrl"),
                    PackageUrl: pkgUrl,
                    PackageSha256: pkgSha,
                    SizeBytes: Math.Max(0, sizeBytes),
                    Downloads: Math.Max(0, downloads),
                    Featured: featured,
                    PublishedAt: ReadString(item, "publishedAt"),
                    Changelog: defaultChangelog,
                    SubmittedBy: ReadString(item, "submittedBy"),
                    InstallLayout: installLayout,
                    ProxyFiles: proxyFiles,
                    ProxyMarker: proxyMarker,
                    ConfigPath: configPath,
                    BackupNotice: backupNotice,
                    BackupNoticeTexts: backupNoticeTexts,
                    Dependencies: dependencies,
                    Changelogs: changelogs,
                    PreviewImage: item.TryGetProperty("screenshots", out var shots) && shots.ValueKind == JsonValueKind.Array &&
                        shots.GetArrayLength() > 0 && shots[0].ValueKind == JsonValueKind.String
                            ? PreviewUri(shots[0].GetString(), theme: false) : null)
                {
                    EmptyModMapping = item.TryGetProperty("mods", out var mods) &&
                        mods.ValueKind == JsonValueKind.Array && mods.GetArrayLength() == 0 &&
                        (!item.TryGetProperty("package", out var package) || package.ValueKind == JsonValueKind.Null),
                    PackageHosting = hosting,
                    Pack = pack,
                    UpdatedAt = ReadString(item, "updatedAt"),
                    CompanionPlugins = companionPlugins,
                });
            }
        }

        return (list, themeDownloads, updatedAt);
    }

    internal static IReadOnlyList<WorkshopItem> MergeWithThemes(
        IReadOnlyList<WorkshopItem> extensions,
        IReadOnlyDictionary<string, int> themeDownloads,
        LauncherThemeCatalog? themeCatalog,
        LauncherThemeCatalog? skinCatalog = null)
    {
        var merged = new List<WorkshopItem>(extensions.Count + (themeCatalog?.Packs.Count ?? 0) + (skinCatalog?.Packs.Count ?? 0));
        var seenThemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The extensions feed can include a display-only copy for the website. Only
        // entries validated by a theme catalog carry the archive metadata for installs.
        foreach (var item in extensions)
            if (!string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
                merged.Add(item);

        // As on the site, existing classic IDs are reserved. An accidental duplicate must not
        // redirect a saved link or an installed classic pack to a different publisher.
        foreach (var catalog in new[] { themeCatalog, skinCatalog })
        {
            if (catalog is null) continue;
            foreach (var pack in catalog.Packs)
            {
                if (!seenThemeIds.Add(pack.Id))
                    continue;
                int downloads = themeDownloads.TryGetValue(pack.Id, out int dl) ? dl : 0;
                var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["zh-CN"] = pack.DisplayName,
                    ["en"] = pack.DisplayName,
                };
                var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in pack.Description)
                    descriptions[pair.Key] = pair.Value;

                merged.Add(new WorkshopItem(
                    Id: pack.Id,
                    Kind: "theme",
                    PackageMode: "theme-pack",
                    Version: pack.Version,
                    MinLauncherVersion: pack.MinLauncherVersion,
                    Author: pack.Author,
                    Titles: titles,
                    Descriptions: descriptions,
                    Categories: ["graphics"],
                    TargetRepos: [],
                    Capabilities: [],
                    Tags: pack.GameVariant == "custom" ? pack.Tags : [pack.GameVariant, .. pack.Tags],
                    SourceUrl: null,
                    PackageUrl: pack.Url.AbsoluteUri,
                    PackageSha256: pack.Sha256,
                    SizeBytes: pack.SizeBytes,
                    Downloads: downloads,
                    Featured: pack.Featured,
                    PublishedAt: pack.PublishedAt,
                    Changelog: string.Empty,
                    ThemeEntry: pack,
                    PreviewImage: PreviewUri(pack.PreviewImage, theme: true))
                {
                    PreviewImages = pack.PreviewImages.Select(image => PreviewUri(image, theme: true))
                        .OfType<Uri>().Distinct().Take(LauncherThemeCatalog.MaxScreenshots).ToArray(),
                    UpdatedAt = pack.PublishedAt,
                });
            }
        }

        return merged;
    }

    private static string ReadString(JsonElement obj, string prop, string fallback = "") =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback
            : fallback;

    private static string? ReadHttpsUrl(JsonElement obj, string prop)
    {
        string raw = ReadString(obj, prop);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
    }

    private static IReadOnlyDictionary<string, string> ReadLocalizedMap(JsonElement obj, string prop)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!obj.TryGetProperty(prop, out var el))
            return map;
        if (el.ValueKind == JsonValueKind.String)
        {
            string? val = el.GetString();
            if (!string.IsNullOrWhiteSpace(val))
                map["zh-CN"] = val;
            return map;
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
                    map[p.Name] = p.Value.GetString()!;
            }
        }
        return map;
    }

    private static (bool Enabled, IReadOnlyDictionary<string, string> Texts) ReadBackupNotice(JsonElement obj, string prop)
    {
        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!obj.TryGetProperty(prop, out var el))
            return (false, empty);
        if (el.ValueKind == JsonValueKind.True)
            return (true, empty);
        if (el.ValueKind == JsonValueKind.False || el.ValueKind == JsonValueKind.Null)
            return (false, empty);
        var map = ReadLocalizedMap(obj, prop);
        return (map.Count > 0, map);
    }

    private static IReadOnlyList<string> ReadSafeFlatFileNames(JsonElement obj, string prop, int maxCount)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        char[] invalid = Path.GetInvalidFileNameChars();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (list.Count >= maxCount)
                break;
            if (item.ValueKind != JsonValueKind.String)
                continue;
            string name = (item.GetString() ?? string.Empty).Trim();
            if (name.Length == 0 || name is "." or ".." ||
                name.Contains('/') || name.Contains('\\') || name.Contains(':') ||
                name.Contains("..", StringComparison.Ordinal) ||
                name.IndexOfAny(invalid) >= 0)
                continue;
            if (seen.Add(name))
                list.Add(name);
        }
        return list;
    }

    private static IReadOnlyList<string> ReadDependencies(JsonElement obj, string prop, string selfId)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;
            string dep = (item.GetString() ?? string.Empty).Trim();
            if (dep.Length == 0 || string.Equals(dep, selfId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen.Add(dep))
                list.Add(dep);
        }
        return list;
    }

    private static IReadOnlyList<WorkshopCompanionPlugin> ReadCompanionPlugins(
        JsonElement obj,
        string prop,
        string selfId,
        string kind)
    {
        if (!string.Equals(kind, "mod", StringComparison.OrdinalIgnoreCase))
            return [];
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<WorkshopCompanionPlugin>();
        foreach (var entry in el.EnumerateArray())
        {
            if (list.Count >= MaxCompanionPlugins)
                break;

            if (entry.ValueKind == JsonValueKind.String)
            {
                string id = (entry.GetString() ?? string.Empty).Trim();
                if (!IsValidExtensionId(id) || string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(id))
                    list.Add(new WorkshopCompanionPlugin(id, Required: false, Reasons: s_emptyLocalizedMap));
                continue;
            }

            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            bool hasDisallowedKey = false;
            foreach (var p in entry.EnumerateObject())
            {
                if (p.Name is not ("id" or "mode" or "reason"))
                {
                    hasDisallowedKey = true;
                    break;
                }
            }
            if (hasDisallowedKey)
                continue;

            string compId = ReadString(entry, "id").Trim();
            if (!IsValidExtensionId(compId) || string.Equals(compId, selfId, StringComparison.OrdinalIgnoreCase))
                continue;

            bool required = false;
            if (entry.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind != JsonValueKind.Null)
            {
                if (modeEl.ValueKind != JsonValueKind.String)
                    continue;
                string mode = (modeEl.GetString() ?? string.Empty).Trim();
                if (string.Equals(mode, "required", StringComparison.OrdinalIgnoreCase))
                    required = true;
                else if (string.Equals(mode, "recommended", StringComparison.OrdinalIgnoreCase))
                    required = false;
                else
                    continue;
            }

            IReadOnlyDictionary<string, string> reasons = s_emptyLocalizedMap;
            if (entry.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind != JsonValueKind.Null)
            {
                if (reasonEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
                    continue;
                reasons = ReadSanitizedSingleLineLocalizedMap(reasonEl, MaxCompanionReasonLength);
            }

            if (seen.Add(compId))
                list.Add(new WorkshopCompanionPlugin(compId, required, reasons));
        }

        return list;
    }

    private static IReadOnlyDictionary<string, string> ReadSanitizedSingleLineLocalizedMap(JsonElement el, int maxLength)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string CleanLine(string? raw, int limit)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;
            string trimmed = raw.Trim();
            var sb = new System.Text.StringBuilder(Math.Min(trimmed.Length, limit));
            foreach (char c in trimmed)
            {
                if (c is '\r' or '\n' or '\t')
                {
                    sb.Append(' ');
                    continue;
                }
                if (char.IsControl(c) || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069'))
                    continue;
                sb.Append(c);
                if (sb.Length >= limit)
                    break;
            }
            return sb.ToString().Trim();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string val = CleanLine(el.GetString(), maxLength);
            if (val.Length > 0)
                map["zh-CN"] = val;
            return map;
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String)
                    continue;
                string val = CleanLine(p.Value.GetString(), maxLength);
                if (val.Length > 0)
                    map[p.Name] = val;
            }
        }
        return map;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!);
        }
        return list;
    }
}

internal static class LauncherWorkshopCatalogTransport
{
    // Exception messages can include a request URL, a query string or a local path.
    internal static string DescribeFailure(Exception error)
    {
        var causes = new List<string>();
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            causes.Add(cause switch
            {
                HttpRequestException { StatusCode: { } status } => $"HttpRequestException(HTTP {(int)status})",
                HttpRequestException http => $"HttpRequestException({http.HttpRequestError})",
                SocketException socket => $"SocketException({socket.SocketErrorCode}/{socket.ErrorCode})",
                _ => cause.GetType().Name
            });
        }
        return string.Join(" -> ", causes);
    }

    internal static async Task<(IReadOnlyList<WorkshopItem> Items, IReadOnlyDictionary<string, int> ThemeDownloads, string UpdatedAt)>
        FetchExtensionsFromOriginsAsync(
            IReadOnlyList<Uri> origins,
            HttpClient client,
            TimeSpan perOriginTimeout,
            string? cacheFilePath,
            Action<string, Exception>? onAttemptFailed,
            CancellationToken cancellation,
            string? launcherVersion = null)
    {
        if (origins.Count == 0)
            throw new HttpRequestException("No Workshop catalog origins are configured.");

        Exception? lastError = null;
        var attempted = new List<string>(origins.Count);
        foreach (Uri origin in origins)
        {
            attempted.Add(origin.Host);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(perOriginTimeout);
            try
            {
                Uri url = new(origin, LauncherWorkshopCatalogParser.ExtensionsCatalogPath);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (launcherVersion is not null)
                    request.Headers.UserAgent.ParseAdd($"LauncherVI/{launcherVersion}");
                var (parsed, json, _) = await CatalogHttpClient.ReadAsync(client, request,
                    LauncherWorkshopCatalogParser.ParseExtensionsJson, sharePending: true, attempt.Token).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                TryWriteCatalogCache(cacheFilePath, json!);
                return parsed;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException
                                        or InvalidDataException or InvalidOperationException or JsonException)
            {
                lastError = ex;
                onAttemptFailed?.Invoke(origin.Host, ex);
            }
        }

        string summary = $"All Workshop catalog origins failed ({string.Join(", ", attempted)}): {DescribeFailure(lastError!)}";
        throw new HttpRequestException(summary, lastError);
    }

    private static string? ReadCatalogCache(string path, int maxBytes)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long length = input.Length;
        if (length <= 0 || length > maxBytes) return null;
        byte[] bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        // Earlier builds emitted the UTF-8 preamble for extension catalogues.
        return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    internal static bool TryReadExtensionsCache(
        string? cacheFilePath,
        out IReadOnlyList<WorkshopItem> items,
        out IReadOnlyDictionary<string, int> themeDownloads,
        out string updatedAt)
    {
        items = [];
        themeDownloads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        updatedAt = string.Empty;
        if (string.IsNullOrWhiteSpace(cacheFilePath) || !File.Exists(cacheFilePath))
            return false;
        try
        {
            string? json = ReadCatalogCache(cacheFilePath, 8 * 1024 * 1024);
            if (json is null) return false;
            (items, themeDownloads, updatedAt) = LauncherWorkshopCatalogParser.ParseExtensionsJson(json);
            return items.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static LauncherThemeCatalog? ReadThemePreview(string cacheFilePath, bool skins = false)
    {
        if (LauncherThemeCatalog.ResolveUrl() != LauncherThemeCatalog.DefaultUrl) return null;
        try
        {
            var json = ReadCatalogCache(cacheFilePath, LauncherThemeCatalog.MaxDocumentBytes);
            var origin = new Uri(skins ? LauncherCatalogRoutes.ThemeV2Url : LauncherThemeCatalog.DefaultUrl);
            return json is null ? null : LauncherThemeCatalog.Parse(json, origin);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static void TryWriteCatalogCache(string? cacheFilePath, string json)
    {
        if (string.IsNullOrWhiteSpace(cacheFilePath))
            return;
        string temp = $"{cacheFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(temp, json);
            File.Move(temp, cacheFilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Cache persistence is best effort.
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
