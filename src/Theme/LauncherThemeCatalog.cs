using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

/// <summary>Shared by the stand-alone theme store and the workshop, including dependency downloads.</summary>
internal static class LauncherVersionRequirement
{
    private static readonly Version Current = typeof(LauncherVersionRequirement).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    internal static string Read(JsonElement item)
    {
        if (!item.TryGetProperty("minLauncherVersion", out var field))
            return string.Empty;
        // Preserve malformed declarations as blocked instead of silently dropping a requirement.
        if (field.ValueKind != JsonValueKind.String) return "?";
        return NormalizeMinimum(field.GetString()!);
    }

    internal static string NormalizeMinimum(string value)
    {
        string version = value.Trim();
        return version.Length > 1 && (version[0] is 'v' or 'V') && char.IsAsciiDigit(version[1])
            ? version[1..] : version;
    }

    private static Version Normalize(Version value) =>
        new(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));

    internal static Version? Parse(string value) =>
        value.Length <= 32 && value.All(c => c == '.' || char.IsAsciiDigit(c)) &&
        Version.TryParse(value, out var parsed) ? Normalize(parsed) : null;

    internal static bool Allows(string minimum, Version? current = null) =>
        string.IsNullOrWhiteSpace(minimum) ||
        (Parse(minimum) is { } required && Normalize(current ?? Current) >= required);

    internal static string Label(string minimum, string language)
    {
        if (string.IsNullOrWhiteSpace(minimum))
            return string.Empty;
        if (Parse(minimum) is null)
            return language switch
            {
                "en" => "Invalid minimum Launcher VI version. Installation blocked.",
                "ja" => "Launcher VI の最低バージョンが不正なため、インストールできません。",
                "zh-Hant" or "zh-TW" => "最低啟動器版本格式錯誤，無法安裝。",
                _ => "最低启动器版本格式错误，无法安装。",
            };
        bool supported = Allows(minimum);
        return language switch
        {
            "en" => supported ? $"Requires Launcher VI {minimum}+" : $"Update Launcher VI to {minimum} or later to install. Current version {Current}.",
            "ja" => supported ? $"Launcher VI {minimum} 以上が必要" : $"インストールには Launcher VI {minimum} 以上が必要です。現在は {Current} です。",
            "zh-Hant" or "zh-TW" => supported ? $"需要 Launcher VI {minimum} 或更新版本" : $"安裝前請將 Launcher VI 更新至 {minimum} 或更新版本。目前版本為 {Current}。",
            _ => supported ? $"需要 Launcher VI {minimum} 或更高版本" : $"安装前请将 Launcher VI 更新至 {minimum} 或更高版本。当前版本为 {Current}。",
        };
    }
}

/// <summary>
/// One downloadable theme pack listed in the remote catalogue
/// (<c>https://dl.ramirinko.top/theme-packs/themes.json</c>).
/// </summary>
internal sealed class LauncherThemeCatalogEntry
{
    internal LauncherThemeCatalogEntry(
        string id,
        string displayName,
        string gameVariant,
        string version,
        long sizeBytes,
        string sha256,
        Uri url,
        string? previewImage,
        IReadOnlyDictionary<string, string> description,
        string author = "Launcher VI",
        string minLauncherVersion = "")
    {
        Id = id;
        DisplayName = displayName;
        GameVariant = gameVariant;
        Version = version;
        SizeBytes = sizeBytes;
        Sha256 = sha256;
        Url = url;
        PreviewImage = previewImage;
        Description = description;
        Author = string.IsNullOrWhiteSpace(author) ? "Launcher VI" : author;
        MinLauncherVersion = minLauncherVersion;
    }

    internal string Id { get; }
    internal string DisplayName { get; }
    internal string GameVariant { get; }
    internal string Version { get; }
    internal long SizeBytes { get; }
    internal string Sha256 { get; }
    internal Uri Url { get; }
    internal Uri? CatalogOrigin { get; init; }
    internal bool BelongsTo(string source) => CatalogOrigin is { } origin &&
        (origin.OriginalString == source || source == LauncherThemeCatalog.DefaultUrl &&
            origin.OriginalString == LauncherCatalogRoutes.ThemeV2Url) &&
        Url.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority);
    internal string Author { get; }
    internal string MinLauncherVersion { get; }

    /// <summary>Optional same-origin artwork displayed by the welcome theme picker.</summary>
    internal string? PreviewImage { get; }
    internal IReadOnlyList<string> PreviewImages { get; init; } = [];
    internal IReadOnlyList<string> Tags { get; init; } = [];
    internal int ThemeSchema { get; init; } = 1;
    internal bool Featured { get; init; }
    internal string PublishedAt { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Description { get; }

    /// <summary>Localized description, falling back to zh-CN and then to the first available locale.</summary>
    internal string? Label(string language)
    {
        if (Description.TryGetValue(language, out var text))
            return text;
        if (Description.TryGetValue("zh-CN", out var fallback))
            return fallback;
        foreach (var pair in Description)
            return pair.Value;
        return null;
    }
}

/// <summary>
/// Parsed theme catalogue. Parsing is deliberately forgiving per entry and strict per document:
/// a malformed pack is skipped (and counted) instead of taking the whole list down, while a
/// document that is not a catalogue at all is refused.
/// </summary>
internal sealed class LauncherThemeCatalog
{
    internal const int CurrentSchemaVersion = 1;
    internal const string DefaultUrl = LauncherCatalogRoutes.ThemeUrl;
    internal const string CatalogUrlVariable = "LAUNCHER_THEME_CATALOG_URL";
    internal const string ObjectKeyPrefix = "theme-packs/";
    internal const int MaxPacks = 256;
    internal const int MaxDocumentBytes = 1024 * 1024;

    // Same ceiling the store enforces on a .vitheme archive; anything larger could never install.
    internal const long MaxPackBytes = 128L * 1024 * 1024;
    internal const int MaxScreenshots = 6;

    private static readonly HashSet<string> SupportedVariants = new(StringComparer.Ordinal)
    {
        "iv", "v", "v-legacy", "v-new", "ol", "vi", "minecraft"
    };

    private static readonly string[] PreviewExtensions = [".webp", ".png", ".jpg", ".jpeg"];

    private LauncherThemeCatalog(IReadOnlyList<LauncherThemeCatalogEntry> packs, int skipped)
    {
        Packs = packs;
        Skipped = skipped;
    }

    internal bool Partial { get; private init; }

    // Classic IDs are reserved. Never redirect an installed theme to another publisher.
    internal static LauncherThemeCatalog Merge(LauncherThemeCatalog? classic, LauncherThemeCatalog? modern)
    {
        var packs = (classic?.Packs ?? []).Concat(modern?.Packs ?? [])
            .DistinctBy(pack => pack.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        return new LauncherThemeCatalog(packs, (classic?.Skipped ?? 0) + (modern?.Skipped ?? 0))
        {
            Partial = classic is null || modern is null
        };
    }

    /// <summary>Entries that passed validation, ordered by display name within each directory.</summary>
    internal IReadOnlyList<LauncherThemeCatalogEntry> Packs { get; }

    /// <summary>How many entries the document contained but validation rejected.</summary>
    internal int Skipped { get; }

    /// <summary>Catalogue URL: the LAUNCHER_THEME_CATALOG_URL override, else the public R2 domain.</summary>
    internal static string ResolveUrl()
    {
        var configured = Environment.GetEnvironmentVariable(CatalogUrlVariable);
        return string.IsNullOrWhiteSpace(configured) ? DefaultUrl : configured.Trim();
    }

    /// <summary>
    /// Parses a catalogue document. Relative pack URLs are resolved against
    /// <paramref name="origin"/> and must stay on that same origin.
    /// </summary>
    /// <exception cref="ArgumentException">The origin is not a plain absolute http(s) URI.</exception>
    /// <exception cref="InvalidDataException">The document is not a compatible theme catalogue.</exception>
    internal static LauncherThemeCatalog Parse(string json, Uri origin)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(origin);
        if (!origin.IsAbsoluteUri || origin.UserInfo.Length > 0 ||
            (origin.Scheme != Uri.UriSchemeHttps && origin.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The catalogue origin must be an absolute http(s) URI without user info.",
                nameof(origin));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The theme catalogue is not valid JSON.", error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The theme catalogue must be a JSON object.");

            if (root.TryGetProperty("schemaVersion", out var schemaElement))
            {
                if (schemaElement.ValueKind != JsonValueKind.Number || !schemaElement.TryGetInt32(out int schemaVersion))
                    throw new InvalidDataException("The theme catalogue schemaVersion must be an integer.");
                if (schemaVersion != CurrentSchemaVersion)
                    throw new InvalidDataException(
                        $"Unsupported theme catalogue schemaVersion {schemaVersion}; this launcher understands {CurrentSchemaVersion}.");
            }

            if (!root.TryGetProperty("packs", out var packsElement) || packsElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The theme catalogue must contain a packs array.");

            var entries = new List<LauncherThemeCatalogEntry>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            int skipped = 0;
            foreach (var item in packsElement.EnumerateArray())
            {
                if (entries.Count >= MaxPacks)
                {
                    skipped += 1;
                    continue;
                }

                var entry = ReadEntry(item, origin);
                if (entry is null || !seenIds.Add(entry.Id))
                {
                    skipped += 1;
                    continue;
                }

                entries.Add(entry);
            }

            entries.Sort(static (left, right) =>
            {
                int byName = StringComparer.OrdinalIgnoreCase.Compare(left.DisplayName, right.DisplayName);
                return byName != 0 ? byName : StringComparer.Ordinal.Compare(left.Id, right.Id);
            });
            return new LauncherThemeCatalog(entries.AsReadOnly(), skipped);
        }
    }

    private static LauncherThemeCatalogEntry? ReadEntry(JsonElement item, Uri origin)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        if (!TryString(item, "id", out var id) || !IsSlug(id, maxLength: 64))
            return null;
        if (!TryString(item, "displayName", out var displayName) || !IsDisplayText(displayName, maxLength: 128))
            return null;
        int themeSchema = 1;
        if (item.TryGetProperty("themeSchema", out var schema) &&
            (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out themeSchema) || themeSchema is not (1 or 2)))
            return null;
        if (origin.OriginalString == LauncherCatalogRoutes.ThemeV2Url && themeSchema != 2)
            return null;
        if (!TryString(item, "gameVariant", out var gameVariant) && themeSchema == 2)
            gameVariant = "custom";
        if (!SupportedVariants.Contains(gameVariant) && !(themeSchema == 2 && gameVariant == "custom"))
            return null;
        if (!TryString(item, "version", out var version) || !IsVersionName(version))
            return null;
        if (!item.TryGetProperty("sizeBytes", out var sizeElement) || sizeElement.ValueKind != JsonValueKind.Number ||
            !sizeElement.TryGetInt64(out long sizeBytes) || sizeBytes <= 0 || sizeBytes > MaxPackBytes)
            return null;
        if (!TryString(item, "sha256", out var sha256) || !IsSha256Hex(sha256))
            return null;
        if (!TryString(item, "url", out var urlText) ||
            !TryResolveObjectKey(urlText, origin, out string objectKey, out var url))
            return null;
        if (!ObjectKeyMatchesEntry(objectKey, id, version))
            return null;

        var previews = new List<string>(MaxScreenshots);
        void AddPreview(string? text)
        {
            if (previews.Count == MaxScreenshots || string.IsNullOrEmpty(text) ||
                !TryResolveObjectKey(text, origin, out var key, out var resolved) ||
                !PreviewExtensions.Any(ext => key.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) ||
                previews.Contains(resolved.AbsoluteUri, StringComparer.Ordinal)) return;
            previews.Add(resolved.AbsoluteUri);
        }
        if (TryString(item, "previewImage", out var preview)) AddPreview(preview);
        if (item.TryGetProperty("screenshots", out var shots) && shots.ValueKind == JsonValueKind.Array)
            foreach (var shot in shots.EnumerateArray().Take(MaxScreenshots))
                if (shot.ValueKind == JsonValueKind.String) AddPreview(shot.GetString());

        var tags = new List<string>(3);
        if (themeSchema == 2 && item.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array)
            foreach (var tag in tagArray.EnumerateArray())
                if (tag.ValueKind == JsonValueKind.String && tag.GetString() is { } value &&
                    (value is "animation" or "sound" or "dualMode") && !tags.Contains(value)) tags.Add(value);

        string author = TryString(item, "author", out var rawAuthor) && IsDisplayText(rawAuthor, maxLength: 64)
            ? rawAuthor
            : "Launcher VI";

        return new LauncherThemeCatalogEntry(id, displayName, gameVariant, version, sizeBytes,
            sha256.ToLowerInvariant(), url, previews.FirstOrDefault(), ReadDescription(item), author, LauncherVersionRequirement.Read(item))
        {
            CatalogOrigin = origin,
            ThemeSchema = themeSchema,
            Featured = item.TryGetProperty("featured", out var featured) && featured.ValueKind == JsonValueKind.True,
            PublishedAt = TryString(item, "publishedAt", out var published) && published.Length <= 40 &&
                DateTimeOffset.TryParse(published, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out _) ? published : string.Empty,
            Tags = tags.AsReadOnly(),
            PreviewImages = previews.AsReadOnly(),
        };
    }

    private static IReadOnlyDictionary<string, string> ReadDescription(JsonElement item)
    {
        var description = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!item.TryGetProperty("description", out var element) || element.ValueKind != JsonValueKind.Object)
            return description;

        foreach (var property in element.EnumerateObject())
        {
            if (description.Count >= 16)
                break;
            if (string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > 16 ||
                property.Value.ValueKind != JsonValueKind.String)
                continue;

            string? text = property.Value.GetString();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 512 || text.Any(char.IsControl))
                continue;
            description[property.Name] = text;
        }

        return description;
    }

    private static bool TryString(JsonElement item, string name, out string value)
    {
        value = string.Empty;
        if (!item.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    /// <summary>
    /// Resolves a catalogue-relative object key, or an absolute URI that shares the catalogue
    /// origin (scheme, host, port). Anything else — another host, a query string, a traversal
    /// segment, a key outside theme-packs/ — is rejected.
    /// </summary>
    private static bool TryResolveObjectKey(string candidate, Uri origin, out string objectKey, out Uri url)
    {
        objectKey = string.Empty;
        url = origin;

        string text = candidate.Trim();
        if (text.Length == 0 || text.Length > 512 || text.Contains('\\') || text.Contains('%') ||
            text.Contains("/../", StringComparison.Ordinal) || text.Contains("/./", StringComparison.Ordinal))
            return false;

        if (Uri.TryCreate(text, UriKind.Absolute, out var absolute))
        {
            if (!SameOrigin(absolute, origin) || absolute.UserInfo.Length > 0 ||
                absolute.Query.Length > 0 || absolute.Fragment.Length > 0)
                return false;
            text = absolute.AbsolutePath.TrimStart('/');
        }
        else if (text.Contains(':', StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (!text.StartsWith(ObjectKeyPrefix, StringComparison.Ordinal))
            return false;

        var segments = text.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length is 0 or > 128 || segment is "." or "..")
                return false;
            foreach (var character in segment)
            {
                bool safe = character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                    or '.' or '-' or '_';
                if (!safe)
                    return false;
            }
        }

        objectKey = text;
        url = BuildUrl(text, origin);
        return true;
    }

    // Object keys are bucket-root relative, so they must not inherit the catalogue's directory.
    private static Uri BuildUrl(string objectKey, Uri origin) =>
        new(origin.GetLeftPart(UriPartial.Authority) + "/" + objectKey);

    private static bool SameOrigin(Uri candidate, Uri origin) =>
        string.Equals(candidate.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(candidate.Host, origin.Host, StringComparison.OrdinalIgnoreCase) &&
        candidate.Port == origin.Port;

    /// <summary>A pack must live at theme-packs/&lt;id&gt;/&lt;version&gt;/&lt;file&gt;.vitheme on the catalogue host.</summary>
    private static bool ObjectKeyMatchesEntry(string objectKey, string id, string version)
    {
        var segments = objectKey.Split('/');
        return segments.Length == 4 &&
               string.Equals(segments[1], id, StringComparison.Ordinal) &&
               string.Equals(segments[2], version, StringComparison.Ordinal) &&
               segments[3].EndsWith(".vitheme", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSlug(string value, int maxLength)
    {
        if (value.Length is 0 || value.Length > maxLength || value[0] == '-' || value[^1] == '-')
            return false;

        if (value is "con" or "prn" or "aux" or "nul" ||
            (value.Length == 4 && (value[..3] is "com" or "lpt") && value[3] is >= '1' and <= '9'))
            return false;

        var previousWasHyphen = false;
        foreach (var character in value)
        {
            bool isHyphen = character == '-';
            bool isLowerOrDigit = character is >= 'a' and <= 'z' or >= '0' and <= '9';
            if ((!isHyphen && !isLowerOrDigit) || (isHyphen && previousWasHyphen))
                return false;
            previousWasHyphen = isHyphen;
        }

        return true;
    }

    /// <summary>Release names such as <c>20261203_1</c>: path-safe, no traversal, no separators.</summary>
    private static bool IsVersionName(string value)
    {
        if (value.Length is 0 or > 64 || value[0] == '.' || value.EndsWith('.'))
            return false;

        foreach (var character in value)
        {
            bool safe = character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                or '.' or '-' or '_';
            if (!safe)
                return false;
        }

        return value is not "." and not "..";
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
            return false;

        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f') and not (>= 'A' and <= 'F'))
                return false;
        }

        return true;
    }

    private static bool IsDisplayText(string value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}

/// <summary>The catalogue could not be fetched or does not describe a usable theme list.</summary>
internal sealed class LauncherThemeCatalogException : Exception
{
    internal LauncherThemeCatalogException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal enum LauncherThemeDownloadFailure
{
    Network,
    SizeMismatch,
    HashMismatch,
    Storage,
    IncompatibleLauncher,
}

/// <summary>A download failed after the catalogue entry was accepted.</summary>
internal sealed class LauncherThemeDownloadException : Exception
{
    internal LauncherThemeDownloadException(LauncherThemeDownloadFailure failure, string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    internal LauncherThemeDownloadFailure Failure { get; }
}

internal readonly record struct LauncherThemeDownloadProgress(long Received, long Total);

/// <summary>
/// Fetches the theme catalogue and materialises one entry as a verified local <c>.vitheme</c> file.
/// </summary>
/// <remarks>
/// Nothing here installs anything: the caller hands the returned path to
/// <see cref="LauncherThemePackStore"/> so the store keeps its own archive, manifest and
/// "every file is referenced" rules. A partial download stays on disk as <c>.part</c> only
/// while it is running and is removed on cancel or on any failure, so a broken file can
/// never be picked up as a package.
/// </remarks>
internal sealed class LauncherThemeCatalogClient
{
    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(30);
    private const int ProgressStepBytes = 256 * 1024;
    private const int ParallelConnections = 4;
    private const long ParallelThreshold = 6L * 1024 * 1024;

    private readonly HttpClient _client;
    private readonly Uri _catalogUrl;

    internal LauncherThemeCatalogClient(HttpClient client, string? catalogUrl = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        string url = string.IsNullOrWhiteSpace(catalogUrl) ? LauncherThemeCatalog.ResolveUrl() : catalogUrl!.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The theme catalogue URL must be an absolute http(s) URI.", nameof(catalogUrl));
        }

        _catalogUrl = uri;
    }

    internal string CatalogUrl => _catalogUrl.AbsoluteUri;
    internal bool Owns(LauncherThemeCatalogEntry entry) => entry.BelongsTo(_catalogUrl.OriginalString);

    internal async Task<LauncherThemeCatalog> FetchCombinedAsync(CancellationToken cancellation,
        Action<bool, string>? cache = null, Action<bool, Exception>? reportFailure = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_catalogUrl.OriginalString != LauncherThemeCatalog.DefaultUrl)
            return await FetchAsync(cancellation).ConfigureAwait(false);

        using var online = new OnlineOperation(OnlineFeature.Themes, cancellation);
        var session = OnlineOperation.SessionToken;
        async Task<(LauncherThemeCatalog? Catalog, string? Text, Exception? Error)> ReadAsync(LauncherThemeCatalogClient client)
        {
            try
            {
                var document = await client.FetchDocumentAsync(cancellation, session).ConfigureAwait(false);
                return (document.Catalog, document.Text, null);
            }
            catch (Exception error) when (error is LauncherThemeCatalogException or HttpRequestException
                or IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                return (null, null, error);
            }
        }

        var catalogs = await Task.WhenAll(ReadAsync(this),
            ReadAsync(new LauncherThemeCatalogClient(_client, LauncherCatalogRoutes.ThemeV2Url)))
            .ConfigureAwait(false);
        // One logical request owns both reads. Never publish half of a cancelled refresh,
        // or let cache and diagnostic failures change the network result.
        for (int i = 0; i < catalogs.Length; i++)
        {
            CheckCurrent(cancellation, session);
            if (catalogs[i].Error is { } error && reportFailure != null) Notify(() => reportFailure(i == 1, error));
            else if (catalogs[i].Text is { } text && cache != null) Notify(() => cache(i == 1, text));
        }
        CheckCurrent(cancellation, session);
        bool available = catalogs.Any(result => result.Catalog != null);
        online.Complete(available);
        if (!available)
            throw new LauncherThemeCatalogException("Both theme directories are unavailable.");
        return LauncherThemeCatalog.Merge(catalogs[0].Catalog, catalogs[1].Catalog);
    }

    private static void Notify(Action observer)
    {
        try { observer(); }
        catch (Exception) { /* Optional observers cannot invalidate a verified catalogue. */ }
    }

    private static void CheckCurrent(CancellationToken cancellation, CancellationToken session)
    {
        cancellation.ThrowIfCancellationRequested();
        if (session.IsCancellationRequested || session != OnlineOperation.SessionToken)
            throw new LauncherThemeCatalogException("The theme catalogue session has ended.");
    }

    /// <exception cref="LauncherThemeCatalogException">The request, the status or the document is unusable.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the request.</exception>
    internal async Task<LauncherThemeCatalog> FetchAsync(CancellationToken cancellation, Action<string>? rememberOfficialCatalog = null)
    {
        using var online = new OnlineOperation(OnlineFeature.Themes, cancellation);
        var session = OnlineOperation.SessionToken;
        try
        {
            var document = await FetchDocumentAsync(cancellation, session).ConfigureAwait(false);
            CheckCurrent(cancellation, session);
            if (rememberOfficialCatalog != null && document.Text is { } text)
                Notify(() => rememberOfficialCatalog(text));
            CheckCurrent(cancellation, session);
            online.Complete(true);
            return document.Catalog;
        }
        catch (LauncherThemeCatalogException)
        {
            online.Complete(false);
            throw;
        }
    }

    private async Task<(LauncherThemeCatalog Catalog, string? Text)> FetchDocumentAsync(
        CancellationToken cancellation, CancellationToken session)
    {
        var routes = LauncherCatalogRoutes.Themes(_catalogUrl);
        bool official = _catalogUrl.OriginalString is LauncherThemeCatalog.DefaultUrl or LauncherCatalogRoutes.ThemeV2Url;
        var client = official ? RepositoryDownloadRoutes.PackageClient(_client) : _client;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(CatalogTimeout);
        LauncherThemeCatalogException? failure = null;
        foreach (var route in routes)
        {
            cancellation.ThrowIfCancellationRequested();
            if (session.IsCancellationRequested || deadline.IsCancellationRequested) break;
            // Give a slow first response room to complete, with a shared cap for all retries.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            if (routes.Count > 1) attempt.CancelAfter(CatalogTimeout / 2);
            try
            {
                using var response = await client.GetAsync(route, HttpCompletionOption.ResponseHeadersRead, attempt.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                byte[] bytes = await ReadCappedAsync(response, LauncherThemeCatalog.MaxDocumentBytes, attempt.Token)
                    .ConfigureAwait(false);
                string text = DecodeText(bytes, response.Content.Headers.ContentType?.CharSet);
                // Mirrors relay the original document. Only the catalogue origin can own its pack keys.
                var catalog = LauncherThemeCatalog.Parse(text, _catalogUrl);
                if (official && catalog.Packs.Count == 0 && catalog.Skipped > 0)
                    throw new InvalidDataException("The theme catalogue contained no valid entries.");
                cancellation.ThrowIfCancellationRequested();
                return (catalog, official ? text : null);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                failure = new LauncherThemeCatalogException("The theme catalogue request timed out.");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                               or LauncherThemeCatalogException)
            {
                failure = error as LauncherThemeCatalogException ??
                    new LauncherThemeCatalogException($"The theme catalogue request failed: {error.Message}", error);
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw failure ?? new LauncherThemeCatalogException("The theme catalogue is offline.");
    }

    /// <summary>
    /// Downloads one pack into <paramref name="directory"/>, verifies its length and SHA-256,
    /// then renames it to <c>&lt;id&gt;-&lt;version&gt;.vitheme</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The directory is empty.</exception>
    /// <exception cref="LauncherThemeDownloadException">Network, size, hash or storage failure.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled; the partial file is removed.</exception>
    internal async Task<string> DownloadAsync(LauncherThemeCatalogEntry entry, string directory,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Themes, cancellation);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellation.ThrowIfCancellationRequested();
        if (entry.SizeBytes is <= 0 or > LauncherThemeCatalog.MaxPackBytes)
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch, "Invalid theme package size.");
        if (!LauncherVersionRequirement.Allows(entry.MinLauncherVersion))
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.IncompatibleLauncher,
                LauncherVersionRequirement.Label(entry.MinLauncherVersion, "en"));

        string directoryPath;
        try
        {
            directoryPath = Path.GetFullPath(directory);
            Directory.CreateDirectory(directoryPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Storage,
                $"Could not prepare the download directory: {error.Message}", error);
        }

        string partialPath = Path.Combine(directoryPath, $"{entry.Id}-{entry.Version}.vitheme.part");
        string finalPath = Path.Combine(directoryPath, $"{entry.Id}-{entry.Version}.vitheme");
        progress?.Report(new LauncherThemeDownloadProgress(0, entry.SizeBytes));

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Task-center downloads have a cancellation control and a per-read idle timer.
        // A wall-clock deadline would also count time spent paused or rate limited.
        if (!Engine.LauncherDownloadGate.IsBound) attempt.CancelAfter(DownloadTimeout);
        try
        {
            async Task<string> FromOrigin()
            {
                long received = await DownloadBodyAsync(entry, partialPath, progress, attempt.Token).ConfigureAwait(false);
                if (received != entry.SizeBytes)
                    throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch,
                        $"Received {received} bytes but the catalogue says {entry.SizeBytes}.");
                progress?.Report(new LauncherThemeDownloadProgress(received, entry.SizeBytes));
                await VerifyAsync(partialPath, entry.SizeBytes, entry.Sha256, attempt.Token).ConfigureAwait(false);
                return entry.Sha256;
            }
            await RepositoryDownloadRoutes.DownloadPackageAsync(entry.Url, partialPath, entry.SizeBytes, entry.SizeBytes,
                entry.Sha256, (received, total) => progress?.Report(new LauncherThemeDownloadProgress(received, total)),
                attempt.Token, FromOrigin, error => error is LauncherThemeDownloadException
                    { Failure: LauncherThemeDownloadFailure.Network or LauncherThemeDownloadFailure.SizeMismatch or LauncherThemeDownloadFailure.HashMismatch })
                .ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            File.Move(partialPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            TryDelete(partialPath);
            throw;
        }
        catch (OperationCanceledException error)
        {
            TryDelete(partialPath);
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Network,
                "The theme pack download timed out.", error);
        }
        catch (HttpRequestException error)
        {
            TryDelete(partialPath);
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Network,
                $"The theme pack download failed: {error.Message}", error);
        }
        catch (LauncherThemeDownloadException)
        {
            TryDelete(partialPath);
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDelete(partialPath);
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Storage,
                $"Could not write the theme pack: {error.Message}", error);
        }
    }
    /// <summary>取文件体：支持 Range 且够大时多连接分块，否则单流。</summary>
    private async Task<long> DownloadBodyAsync(LauncherThemeCatalogEntry entry, string partialPath,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken token)
    {
        if (entry.SizeBytes >= ParallelThreshold &&
            await SupportsRangesAsync(entry.Url, entry.SizeBytes, token).ConfigureAwait(false))
        {
            return await DownloadParallelAsync(entry, partialPath, progress, token).ConfigureAwait(false);
        }

        return await DownloadStreamAsync(entry, partialPath, progress, token).ConfigureAwait(false);
    }

    /// <summary>探一下服务端认不认 Range（R2 认，回 206 + Content-Range）。</summary>
    private async Task<bool> SupportsRangesAsync(Uri url, long total, CancellationToken token)
    {
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(DownloadIdleTimeout);
            using var probe = new HttpRequestMessage(HttpMethod.Get, url);
            probe.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var response = await RepositoryDownloadRoutes.PackageClient(_client).SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                return false;

            var range = response.Content.Headers.ContentRange;
            return range is { HasLength: true, Length: > 0 } && range.Length == total;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>单流下载（Range 不可用或文件不大时）。</summary>
    private async Task<long> DownloadStreamAsync(LauncherThemeCatalogEntry entry, string partialPath,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken token)
    {
        // A stalled origin must not consume the entire download budget before CC gets its turn.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(DownloadIdleTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
        using var response = await RepositoryDownloadRoutes.PackageClient(_client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Network,
                $"The theme pack returned HTTP {(int)response.StatusCode}.");
        }

        if (response.Content.Headers.ContentLength is long declared && declared != entry.SizeBytes)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch,
                $"The server declared {declared} bytes but the catalogue says {entry.SizeBytes}.");
        }

        long received = 0;
        long reported = -1;
        await using (var target = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None,
                         81920, useAsync: true))
        {
            await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var body = new Engine.LauncherDownloadGate.Body(idle, DownloadIdleTimeout);
            byte[] buffer = new byte[81920];
            while (true)
            {
                int read = await body.ReadAsync(source, buffer).ConfigureAwait(false);
                if (read == 0) break;
                received += read;
                if (received > entry.SizeBytes)
                {
                    throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch,
                        $"The download exceeded the {entry.SizeBytes} bytes the catalogue declares.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                if (received - reported >= ProgressStepBytes)
                {
                    reported = received;
                    progress?.Report(new LauncherThemeDownloadProgress(received, entry.SizeBytes));
                }
            }
        }

        return received;
    }

    /// <summary>
    /// 多连接分块下载：每块一个 Range 请求，写进同一个文件句柄的不同偏移。
    /// 单连接被限速时（这台机器就是这样）多路通常能叠加。
    /// </summary>
    private async Task<long> DownloadParallelAsync(LauncherThemeCatalogEntry entry, string partialPath,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken token)
    {
        int connections = (int)Math.Clamp(entry.SizeBytes / (4L * 1024 * 1024), 2, ParallelConnections);
        long chunk = entry.SizeBytes / connections;
        using var handle = File.OpenHandle(partialPath, FileMode.Create, FileAccess.Write, FileShare.None,
            FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, entry.SizeBytes);
        long received = 0;
        long reported = -1;
        object gate = new();

        async Task OneAsync(long start, long end)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(DownloadIdleTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
            using var response = await RepositoryDownloadRoutes.PackageClient(_client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            {
                throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Network,
                    $"A ranged request returned HTTP {(int)response.StatusCode}.");
            }

            await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var body = new Engine.LauncherDownloadGate.Body(idle, DownloadIdleTimeout);
            byte[] buffer = new byte[81920];
            long offset = start;
            while (true)
            {
                int read = await body.ReadAsync(source, buffer).ConfigureAwait(false);
                if (read == 0) break;
                if (offset + read - 1 > end)
                    read = (int)(end - offset + 1);

                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), offset, token).ConfigureAwait(false);
                offset += read;
                long total;
                lock (gate)
                {
                    received += read;
                    total = received;
                    if (total - reported < ProgressStepBytes && total != entry.SizeBytes)
                        continue;

                    reported = total;
                }

                progress?.Report(new LauncherThemeDownloadProgress(total, entry.SizeBytes));
            }

            if (offset != end + 1)
            {
                throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch,
                    $"A chunk ended at {offset} instead of {end + 1}.");
            }
        }

        var tasks = new List<Task>(connections);
        for (int index = 0; index < connections; index++)
        {
            long start = index * chunk;
            long end = index == connections - 1 ? entry.SizeBytes - 1 : start + chunk - 1;
            tasks.Add(OneAsync(start, end));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        progress?.Report(new LauncherThemeDownloadProgress(entry.SizeBytes, entry.SizeBytes));
        return received;
    }


    /// <summary>
    /// Checks a downloaded file against the catalogue's size and SHA-256. Used by the downloader
    /// and by callers that already have a file on disk (for example a resumed or cached one).
    /// </summary>
    /// <exception cref="LauncherThemeDownloadException">Length or hash does not match.</exception>
    internal static async Task VerifyAsync(string file, long expectedBytes, string expectedSha256,
        CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        long length;
        try
        {
            length = new FileInfo(file).Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Storage,
                $"Could not read the downloaded theme pack: {error.Message}", error);
        }

        if (length != expectedBytes)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.SizeMismatch,
                $"The downloaded theme pack is {length} bytes; the catalogue declares {expectedBytes}.");
        }

        string actual;
        try
        {
            await using var stream = File.OpenRead(file);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
            actual = Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.Storage,
                $"Could not hash the downloaded theme pack: {error.Message}", error);
        }

        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new LauncherThemeDownloadException(LauncherThemeDownloadFailure.HashMismatch,
                $"The downloaded theme pack hashes to {actual}; the catalogue declares {expectedSha256}.");
        }
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, int maxBytes,
        CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
            throw new LauncherThemeCatalogException($"The theme catalogue exceeds {maxBytes} bytes.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes)
                throw new LauncherThemeCatalogException($"The theme catalogue exceeds {maxBytes} bytes.");
            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private static string DecodeText(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return new StreamReader(new MemoryStream(bytes), Encoding.GetEncoding(charset.Trim('"'))).ReadToEnd();
            }
            catch (ArgumentException)
            {
                // Unknown charset: UTF-8 is the only encoding the catalogue is served with.
            }
        }

        return new UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF');
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Leaving one stale .part file behind is harmless: it is never offered as a package.
        }
    }
}

/// <summary>
/// Remembers which catalogue version produced each installed theme directory.
/// </summary>
/// <remarks>
/// The store rejects unreferenced files inside a theme directory, so this hint cannot live
/// next to the manifest. It only feeds the "update available" badge: an unknown, corrupt or
/// stale record downgrades the row to plain "installed" and nothing else.
/// </remarks>
internal sealed class LauncherThemeInstallRecords
{
    private const int RecordSchemaVersion = 1;
    // The welcome flow and workshop can finish transfers on different workers.
    // Atomic file replacement alone does not serialize their read-modify-write cycles.
    private static readonly object WriteLock = new();
    private readonly string _path;

    internal LauncherThemeInstallRecords(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WebIndentedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal string RecordPath => _path;

    /// <summary>Recorded catalogue version for an installed theme ID, or null when unknown.</summary>
    internal string? Version(string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        return ReadAll().TryGetValue(id, out var entry) ? entry.Version : null;
    }

    internal IReadOnlyDictionary<string, RecordedInstall> ReadAll()
    {
        try
        {
            if (!File.Exists(_path))
                return Empty;
            var document = JsonSerializer.Deserialize<RecordDocument>(File.ReadAllText(_path),
                WebJson);
            if (document?.Installed is null)
                return Empty;

            var result = new Dictionary<string, RecordedInstall>(StringComparer.Ordinal);
            foreach (var pair in document.Installed)
            {
                if (result.Count >= 256 || string.IsNullOrEmpty(pair.Key) || pair.Key.Length > 64 ||
                    pair.Value is null || string.IsNullOrEmpty(pair.Value.Version) || pair.Value.Version.Length > 64)
                {
                    continue;
                }

                result[pair.Key] = pair.Value;
            }

            return result;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
        {
            return Empty;
        }
    }

    internal void Record(string id, string version, DateTimeOffset installedAt)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version))
            return;

        lock (WriteLock)
        {
            var records = new Dictionary<string, RecordedInstall>(ReadAll(), StringComparer.Ordinal);
            records[id] = new RecordedInstall { Version = version, InstalledAt = installedAt.ToUniversalTime().ToString("o") };
            Write(records);
        }
    }

    internal void Forget(string id)
    {
        lock (WriteLock)
        {
            var records = new Dictionary<string, RecordedInstall>(ReadAll(), StringComparer.Ordinal);
            if (records.Remove(id)) Write(records);
        }
    }

    /// <summary>Drops records whose theme directory no longer exists.</summary>
    internal void Prune(IEnumerable<string> installedIds)
    {
        var keep = new HashSet<string>(installedIds, StringComparer.Ordinal);
        lock (WriteLock)
        {
            var records = new Dictionary<string, RecordedInstall>(ReadAll(), StringComparer.Ordinal);
            if (records.Keys.All(keep.Contains))
                return;

            foreach (var id in records.Keys.Where(id => !keep.Contains(id)).ToArray())
                records.Remove(id);
            Write(records);
        }
    }

    private void Write(IReadOnlyDictionary<string, RecordedInstall> records)
    {
        string? temporaryPath = null;
        try
        {
            string? directory = Path.GetDirectoryName(_path);
            if (string.IsNullOrEmpty(directory))
                return;

            Directory.CreateDirectory(directory);
            var document = new RecordDocument
            {
                SchemaVersion = RecordSchemaVersion,
                Installed = records.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            };
            temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporaryPath,
                JsonSerializer.Serialize(document, WebIndentedJson));
            File.Move(temporaryPath, _path, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            // The record is a UI hint; losing it must never fail an install that already succeeded.
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static readonly IReadOnlyDictionary<string, RecordedInstall> Empty =
        new Dictionary<string, RecordedInstall>(StringComparer.Ordinal);

    private sealed class RecordDocument
    {
        public int SchemaVersion { get; init; }
        public Dictionary<string, RecordedInstall>? Installed { get; init; }
    }
}

/// <summary>One <see cref="LauncherThemeInstallRecords"/> row.</summary>
internal sealed class RecordedInstall
{
    public string Version { get; init; } = string.Empty;
    public string InstalledAt { get; init; } = string.Empty;
}
