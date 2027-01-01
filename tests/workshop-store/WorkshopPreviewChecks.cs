using System.Net;
using LauncherVI;

internal sealed class WorkshopPreviewChecks : HttpMessageHandler
{
    public HttpStatusCode Status = HttpStatusCode.OK;
    public byte[] Data = [0xff, 0xd8, 0xff, 0xd9];
    public int Calls;
    public bool Chunked;
    public bool FailFirst;
    public Uri? LastRequest;
    private string? _etag, _ifNoneMatch;
    private DateTimeOffset? _modified, _ifModifiedSince;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        LastRequest = request.RequestUri;
        _ifNoneMatch = request.Headers.IfNoneMatch.SingleOrDefault()?.ToString();
        _ifModifiedSince = request.Headers.IfModifiedSince;
        var status = FailFirst && Calls == 1 ? HttpStatusCode.ServiceUnavailable : Status;
        var result = new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(status == HttpStatusCode.NotModified ? [] : Data),
        };
        if (_etag != null) result.Headers.ETag = new(_etag);
        result.Content.Headers.LastModified = _modified;
        if (Chunked) result.Content.Headers.ContentLength = null;
        if (Status == HttpStatusCode.Redirect) result.Headers.Location = new Uri("https://example.org/cover.jpg");
        return Task.FromResult(result);
    }

    internal static async Task CheckImagesAsync(string directory)
    {
        var files = Directory.GetFiles(directory);
        if (files.Length == 0) throw new InvalidOperationException("No preview fixtures.");
        foreach (var path in files)
        {
            byte[] data = await File.ReadAllBytesAsync(path);
            if (!WorkshopPreview.MatchesType(path, data)) throw new InvalidDataException(Path.GetFileName(path));
            using var image = await WorkshopPreview.DecodeAsync(data, default);
            if (image is null || image.PixelWidth > 960 || image.PixelHeight > 540)
                throw new InvalidDataException(Path.GetFileName(path));
            Console.WriteLine($"{Path.GetFileName(path)} {data.Length} bytes -> {image.PixelWidth} x {image.PixelHeight}");
        }
    }

    internal static async Task CheckThemesAsync(string testRoot)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        const long limit = 128L * 1024 * 1024;
        var current = new Uri(LauncherCatalogRoutes.ThemeV2Url);
        var legacy = new Uri(LauncherThemeCatalog.DefaultUrl);
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string image = "theme-packs/coast/2/cover.jpg";
        static string Catalog(params object[] packs) =>
            System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, packs });
        static object Pack(string id, int schema = 2, long size = limit) => new
        {
            id, displayName = id, version = "2", sizeBytes = size, sha256 = hash,
            url = $"theme-packs/{id}/2/{id}.vitheme", themeSchema = schema, gameVariant = "vi"
        };

        string body = Catalog(
            new
            {
                id = "coast", displayName = "Coast", version = "2", sizeBytes = limit, sha256 = hash,
                themeSchema = 2, url = "theme-packs/coast/2/coast.vitheme", featured = true, publishedAt = "2026-12-20T12:00:00Z",
                tags = new[] { "animation", "animation", "sound", "dualMode", "dualMode", "script" },
                previewImage = image, screenshots = new[] { image, "theme-packs/coast/2/side.png",
                    "theme-packs/coast/2/three.jpg", "theme-packs/coast/2/four.jpg", "theme-packs/coast/2/five.jpg",
                    "theme-packs/coast/2/six.webp", "theme-packs/coast/2/seven.jpg" },
            },
            Pack("plain"), Pack("oversize", size: limit + 1), Pack("old", 1), Pack("bad", 77), Pack("com1"),
            new
            {
                id = "sound", displayName = "Sound", version = "2", sizeBytes = 1, sha256 = hash,
                themeSchema = 2, url = "theme-packs/sound/2/sound.vitheme", tags = new[] { "sound" },
                previewImage = "https://example.org/theme-packs/a.png", screenshots = new[] {
                    "https://dl.ramirinko.top/theme-packs/../theme-packs/injected.png", "theme-packs/x.gif",
                    "theme-packs/x.svg", "theme-packs/x.html", "theme-packs/x.wav", "theme-packs/sound/2/safe.jpg" },
            });
        var skins = LauncherThemeCatalog.Parse(body, current);
        var old = LauncherThemeCatalog.Parse(Catalog(Pack("legacy", 1)), legacy);
        var collision = LauncherThemeCatalog.Parse(Catalog(Pack("coast", 1)), legacy);
        var reserved = LauncherWorkshopCatalogParser.MergeWithThemes([], new Dictionary<string, int>(), collision, skins);
        Require(reserved.Single(item => item.Id == "coast").ThemeEntry?.ThemeSchema == 1,
            "classic IDs are reserved even if a second catalog accidentally publishes the same ID");
        Require(LauncherThemeCatalog.MaxPackBytes == limit && LauncherThemePackStore.MaxExpandedBytes == 2 * limit,
            "theme archive and expansion limits");
        Require(skins.Packs.Count == 3 && skins.Skipped == 4, "optional fields, device ids, schema and size validation");
        var (items, _, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"theme","id":"coast"},{"kind":"plugin","id":"other"}]}
            """);
        var merged = LauncherWorkshopCatalogParser.MergeWithThemes(items, new Dictionary<string, int> { ["coast"] = 41 }, old, skins);
        var coast = merged.Single(item => item.Id == "coast");
        Require(merged.Count == 5 && coast.ThemeEntry?.ThemeSchema == 2 && coast.ThemeEntry.GameVariant == "custom" &&
            coast.Downloads == 41 && coast.SizeBytes == limit, "v2 listing keeps its download count and stable id");
        Require(coast.Featured && coast.PublishedAt == "2026-12-20T12:00:00Z", "preserve recommendation and release time");
        Require(!coast.IsThemeBlocked(false) && merged.Single(item => item.Id == "legacy").IsThemeBlocked(false),
            "native 2.0 skins can be installed without legacy playback");
        Require(coast.PreviewImages.Count == 6 && coast.PreviewImages[0] == coast.PreviewImage &&
            coast.PreviewImages[5].AbsolutePath.EndsWith("/six.webp"), "ordered unique static gallery with cover");
        Require(coast.Tags.SequenceEqual(new[] { "animation", "sound", "dualMode" }) &&
            coast.MatchesThemeTags(true, true, true) && coast.MatchesThemeTags(false, false, true),
            "all three opt-in tags, no duplicate or unrecognized labels");
        var plain = merged.Single(item => item.Id == "plain");
        var sound = merged.Single(item => item.Id == "sound");
        Require(plain.MatchesThemeTags(false, false, false) && !plain.MatchesThemeTags(false, true, false) &&
            !plain.MatchesThemeTags(false, false, true) && sound.MatchesThemeTags(false, true, false) &&
            !sound.MatchesThemeTags(true, true, false) && !sound.MatchesThemeTags(false, true, true),
            "theme filters are independent and intersect when combined");
        Require(sound.PreviewImages.Single().AbsolutePath.EndsWith("/safe.jpg") && sound.PreviewImage == sound.PreviewImages[0],
            "off-origin, traversal and executable or animated artwork rejected");
        Require(LauncherCatalogRoutes.Themes(current).Any(u => u.AbsolutePath == "/api/launcher/catalog/themes-v2.json") &&
            LauncherCatalogRoutes.Themes(legacy).All(u => !u.AbsolutePath.Contains("themes-v2")) &&
            LauncherCatalogRoutes.Themes(new Uri("https://example.org/custom.json")).Count == 1,
            "separate official mirrors and private catalog isolation");

        string cache = Path.Combine(testRoot, "cache", "themes-v2.json");
        string? source = Environment.GetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable);
        try
        {
            Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, null);
            LauncherWorkshopCatalogTransport.TryWriteCatalogCache(cache, body);
            Require(LauncherWorkshopCatalogTransport.ReadThemePreview(cache, skins: true)?.Packs.Count == 3, "v2 disk preview");
            Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, "https://example.org/custom.json");
            Require(LauncherWorkshopCatalogTransport.ReadThemePreview(cache, skins: true) == null, "custom source does not mix caches");
        }
        finally { Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, source); }

        var records = new LauncherThemeInstallRecords(Path.Combine(testRoot, "cache", "installed-themes.json"));
        records.Record("plain", "1", DateTimeOffset.UtcNow);
        records.Record("coast", "2", DateTimeOffset.UtcNow);
        records.Forget("plain");
        Require(records.Version("plain") is null && records.Version("coast") == "2",
            "removed local theme must not leave stale update metadata or prune other themes");

        using var handler = new WorkshopPreviewChecks();
        using var client = new HttpClient(handler);
        var oversized = new LauncherThemeCatalogEntry("oversize", "Too large", "custom", "2", limit + 1, hash,
            new Uri("https://dl.ramirinko.top/theme-packs/oversize/2/oversize.vitheme"), null, new Dictionary<string, string>());
        try
        {
            await new LauncherThemeCatalogClient(client).DownloadAsync(oversized, testRoot, null, default);
            throw new InvalidOperationException("oversized theme accepted");
        }
        catch (LauncherThemeDownloadException error) when (error.Failure == LauncherThemeDownloadFailure.SizeMismatch) { }
        Require(handler.Calls == 0, "oversized manual download rejected before transport");

        handler.Data = System.Text.Encoding.UTF8.GetBytes(body);
        handler.FailFirst = true;
        string? remembered = null;
        var relayed = await new LauncherThemeCatalogClient(client, current.AbsoluteUri)
            .FetchAsync(default, text => remembered = text);
        Require(handler.Calls == 2 && handler.LastRequest?.AbsolutePath == "/api/launcher/catalog/themes-v2.json" &&
            remembered == body && relayed.Packs.Single(entry => entry.Id == "coast").Url.Host == current.Host,
            "the v2 mirror must relay a verified public catalog without changing its archive origin");
    }

    internal static async Task RunAsync()
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        var (items, counts, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[
              {"kind":"mod","id":"demo.mod","screenshots":["https://dl.ramirinko.top/workshop/thumb.jpg"]},
              {"kind":"plugin","id":"demo.plugin","screenshots":["https://dl.ramirinko.top/workshop/cover.webp"]},
              {"kind":"mod","id":"demo.bad","screenshots":["https://example.org/a.png","https://dl.ramirinko.top/workshop/b.png"]},
              {"kind":"plugin","id":"demo.empty","screenshots":[]}
            ]}
            """);
        Require(items[0].PreviewImage?.AbsolutePath == "/workshop/thumb.jpg" &&
            items[1].PreviewImage?.AbsolutePath == "/workshop/cover.webp", "first screenshot");
        Require(items.Skip(2).All(i => i.PreviewImage is null), "bad first image must not fall through");
        var themes = LauncherThemeCatalog.Parse("""
            {"schemaVersion":1,"packs":[{"id":"demo","displayName":"Demo","gameVariant":"vi","version":"1",
            "sizeBytes":1,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url":"theme-packs/demo/1/demo.vitheme","previewImage":"theme-packs/demo/preview.png"}]}
            """, new Uri(LauncherThemeCatalog.DefaultUrl));
        var theme = LauncherWorkshopCatalogParser.MergeWithThemes(items, counts, themes).Single(i => i.Kind == "theme");
        Require(theme.PreviewImage?.AbsoluteUri == "https://dl.ramirinko.top/theme-packs/demo/preview.png", "theme preview");
        foreach (string raw in new[] { "http://dl.ramirinko.top/workshop/a.jpg", "https://dl.ramirinko.top.example/workshop/a.jpg",
            "https://user@dl.ramirinko.top/workshop/a.jpg", "https://dl.ramirinko.top:8443/workshop/a.jpg",
            "https://dl.ramirinko.top/theme-packs/a.jpg", "https://dl.ramirinko.top/workshop/a.jpg?secret=x",
            "https://dl.ramirinko.top/workshop/%2f/a.jpg", "https://dl.ramirinko.top/workshop/../a.jpg",
            "https://dl.ramirinko.top/workshop/a.svg", "https://dl.ramirinko.top/workshop/a.gif" })
            Require(LauncherWorkshopCatalogParser.PreviewUri(raw, false) is null, "rejected preview URL");
        var handler = new WorkshopPreviewChecks();
        using var client = new HttpClient(handler);
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is not null, "JPEG header");
        Require(await WorkshopPreview.FetchAsync(items[1], client, default) is null, "wrong content type");
        Require(!WorkshopPreview.MatchesType("a.webp", "RIFF1234WEBPANIM"u8), "animated WebP");
        Require(WorkshopPreview.MatchesType("a.webp", "RIFF1234WEBPVP8 "u8), "WebP");
        handler.Status = HttpStatusCode.Redirect;
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is null && handler.Calls == 3, "redirect refusal");
        handler.Status = HttpStatusCode.OK;
        handler.Data = new byte[WorkshopPreview.MaxBytes + 1];
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is null, "size cap");
        handler.Chunked = true;
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is null, "chunked size cap");

        string directory = Path.Combine(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")!, "previews");
        var cache = new WorkshopPreviewCache(directory);
        var server = new WorkshopPreviewChecks
        {
            _etag = "\"first\"",
            _modified = DateTimeOffset.UnixEpoch.AddDays(1),
            Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAADUlEQVR4AQECAP3/AIAAggCBw24l4AAAAABJRU5ErkJggg=="),
        };
        using var online = new HttpClient(server);
        async Task<int?> WidthAsync(HttpClient? connection)
        {
            using var image = await cache.LoadAsync(theme, connection, default);
            return image?.PixelWidth;
        }

        var widths = await Task.WhenAll(WidthAsync(online), WidthAsync(online));
        Require(widths.All(width => width == 1) && server.Calls == 1,
            "concurrent views share the verified preview");
        cache = new WorkshopPreviewCache(directory);
        server.Status = HttpStatusCode.NotModified;
        Require(await WidthAsync(online) == 1 && server.Calls == 2 && server._ifNoneMatch == server._etag,
            "reopen validates the ETag and decodes the cached PNG on 304");

        theme = theme with { UpdatedAt = "2027-01-02T00:00:00Z" };
        server.Status = HttpStatusCode.OK;
        server._etag = null;
        server.Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAAAAADRSSBWAAAADklEQVR4AQEDAPz/AICAAYMBAUXDDBAAAAAASUVORK5CYII=");
        Require(await WidthAsync(online) == 2 && server.Calls == 3 && server._ifNoneMatch == "\"first\"",
            "changed artwork at the same URL and package version replaces the cached image");
        cache = new WorkshopPreviewCache(directory);
        server.Status = HttpStatusCode.NotModified;
        Require(await WidthAsync(online) == 2 && server._ifNoneMatch == null && server._ifModifiedSince == server._modified,
            "Last-Modified validates artwork without an ETag");

        cache = new WorkshopPreviewCache(directory);
        server.Status = HttpStatusCode.OK;
        byte[] png = server.Data;
        server.Data = [0xff, 0xd8, 0xff];
        await WidthAsync(online);
        cache = new WorkshopPreviewCache(directory);
        Require(await WidthAsync(null) == 2 && server.Calls == 5, "invalid replacement preserves the offline preview");
        string file = Directory.GetFiles(directory, "*.preview").Single();
        byte[] damaged = await File.ReadAllBytesAsync(file);
        damaged[^1] ^= 1;
        await File.WriteAllBytesAsync(file, damaged);
        server.Data = png;
        Require(await WidthAsync(online) == 2 && server.Calls == 6 && server._ifNoneMatch == null && server._ifModifiedSince == null,
            "corrupt cache must be downloaded unconditionally");

        static Uri Artwork(string digest) => new($"https://dl.ramirinko.top/workshop/previews/{digest}.png");
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();
        var mod = items[0] with { PreviewImage = Artwork(hash), Version = "1" };
        using var first = await cache.LoadAsync(mod, online, default);
        Require(first?.PixelWidth == 2 && server.Calls == 7, "download and verify a content-addressed preview");
        cache = new WorkshopPreviewCache(directory);
        using var reused = await cache.LoadAsync(mod with { Version = "2" }, online, default);
        Require(reused?.PixelWidth == 2 && server.Calls == 7,
            "matching image digest skips HTTP even after restart and a package update");
        var changed = mod with { PreviewImage = Artwork(new string('a', 64)) };
        using var rejected = await cache.LoadAsync(changed, online, default);
        Require(rejected == null && server.Calls == 8, "reject valid PNG bytes with the wrong image digest");
        string pinnedFile = Directory.GetFiles(directory, "*.preview").Single(path => path != file);
        await File.WriteAllBytesAsync(pinnedFile, [1, 2, 3]);
        using var restored = await cache.LoadAsync(mod, online, default);
        Require(restored?.PixelWidth == 2 && server.Calls == 9 && server._ifModifiedSince == null,
            "a short local file cannot satisfy an image digest");
        var wrongOrigin = mod with { PreviewImage = new Uri($"https://example.org/workshop/previews/{hash}.png") };
        using var blocked = await cache.LoadAsync(wrongOrigin, online, default);
        Require(blocked == null && server.Calls == 9, "cache hits still require an approved image origin");

        // Only a bounded set of unpinned URLs can skip HTTP revalidation in one gallery.
        const int limit = WorkshopPreviewCache.ValidationLimit;
        var gallery = Enumerable.Range(0, limit + 1).Select(i =>
            theme with { PreviewImage = new Uri(theme.PreviewImage!, $"gallery-{i}.png") }).ToArray();
        int calls = server.Calls;
        foreach (var entry in gallery)
        {
            using var image = await cache.LoadAsync(entry, online, default);
            Require(image?.PixelWidth == 2, "gallery preview loads");
        }
        calls += gallery.Length;
        Require(server.Calls == calls, "each new gallery URL fetched once");
        server.Status = HttpStatusCode.NotModified;
        using var recent = await cache.LoadAsync(gallery[^1], online, default);
        Require(recent?.PixelWidth == 2 && server.Calls == calls, "recent URL skips revalidation");
        using var oldest = await cache.LoadAsync(gallery[0], online, default);
        Require(oldest?.PixelWidth == 2 && server.Calls == calls + 1 && server._ifModifiedSince == server._modified,
            "oldest URL revalidates without discarding the cached image");
    }
}
