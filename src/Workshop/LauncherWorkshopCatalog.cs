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
    string SubmittedBy = "")
{
    internal string DisplayAuthor =>
        !string.IsNullOrWhiteSpace(SubmittedBy) &&
        !string.Equals(SubmittedBy, Author, StringComparison.OrdinalIgnoreCase)
            ? $"{Author} (@{SubmittedBy})"
            : (string.IsNullOrWhiteSpace(Author) ? "Community" : Author);
    internal string LocalizedTitle(string language) =>
        PickLocalized(Titles, language, Id);

    internal string LocalizedDescription(string language) =>
        PickLocalized(Descriptions, language, string.Empty);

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

internal sealed record WorkshopCatalogSnapshot(
    IReadOnlyList<WorkshopItem> Items,
    string UpdatedAt,
    string? ExtensionsError = null,
    string? ThemesError = null);

/// <summary>
/// Pure parsing, URL allowlisting, and merging logic for the unified Workshop catalog
/// (website /api/launcher/extensions + R2 theme-packs/themes.json).
/// Kept WinUI-free so console unit checks can exercise it directly.
/// </summary>
internal static class LauncherWorkshopCatalogParser
{
    internal const string ExtensionsCatalogUrl = "https://vi.ramirinko.top/api/launcher/extensions";
    internal const string ExtensionsDownloadReportUrl = "https://vi.ramirinko.top/api/launcher/extensions/download";
    internal const string PublicAssetsBaseUrl = "https://dl.ramirinko.top/";
    internal const string WebWorkshopSubmitUrl = "https://vi.ramirinko.top/workshop/#submit";
    internal const string WebWorkshopDocsUrl = "https://vi.ramirinko.top/workshop/docs/";

    private static readonly HashSet<string> s_allowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "dl.ramirinko.top",
        "api.ramirinko.top",
    };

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
                long sizeBytes = 0;
                if (item.TryGetProperty("package", out var pkg) && pkg.ValueKind == JsonValueKind.Object)
                {
                    if (IsAllowedPackageUrl(ReadString(pkg, "url"), out var validUri))
                        pkgUrl = validUri!.AbsoluteUri;
                    string rawSha = ReadString(pkg, "sha256");
                    if (rawSha.Length == 64)
                        pkgSha = rawSha.ToLowerInvariant();
                    if (pkg.TryGetProperty("sizeBytes", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                        sizeEl.TryGetInt64(out sizeBytes);
                }

                int downloads = 0;
                if (item.TryGetProperty("downloads", out var dlEl) && dlEl.ValueKind == JsonValueKind.Number)
                    dlEl.TryGetInt32(out downloads);

                bool featured = item.TryGetProperty("featured", out var featEl) && featEl.ValueKind == JsonValueKind.True;

                list.Add(new WorkshopItem(
                    Id: id,
                    Kind: kind,
                    PackageMode: ReadString(item, "packageMode", kind == "plugin" ? "code-plugin" : "mod-extra"),
                    Version: ReadString(item, "version", "1.0.0"),
                    MinLauncherVersion: ReadString(item, "minLauncherVersion", "0.2.4"),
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
                    Changelog: ReadString(item, "changelog"),
                    SubmittedBy: ReadString(item, "submittedBy")));
            }
        }

        return (list, themeDownloads, updatedAt);
    }

    internal static IReadOnlyList<WorkshopItem> MergeWithThemes(
        IReadOnlyList<WorkshopItem> extensions,
        IReadOnlyDictionary<string, int> themeDownloads,
        LauncherThemeCatalog? themeCatalog)
    {
        var merged = new List<WorkshopItem>(extensions.Count + (themeCatalog?.Packs.Count ?? 0));
        var seenThemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in extensions)
        {
            merged.Add(item);
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
                seenThemeIds.Add(item.Id);
        }

        if (themeCatalog is not null)
        {
            foreach (var pack in themeCatalog.Packs)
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
                    MinLauncherVersion: "0.2.4",
                    Author: pack.Author,
                    Titles: titles,
                    Descriptions: descriptions,
                    Categories: ["graphics"],
                    TargetRepos: [],
                    Capabilities: [],
                    Tags: [pack.GameVariant],
                    SourceUrl: null,
                    PackageUrl: pack.Url.AbsoluteUri,
                    PackageSha256: pack.Sha256,
                    SizeBytes: pack.SizeBytes,
                    Downloads: downloads,
                    Featured: false,
                    PublishedAt: string.Empty,
                    Changelog: string.Empty,
                    ThemeEntry: pack));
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
