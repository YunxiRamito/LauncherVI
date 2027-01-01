using System.Net.Http;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Runtime HTTP client that loads the merged Workshop catalog and reports installs/downloads.
/// </summary>
internal static class LauncherWorkshopClient
{
    private static readonly TimeSpan PerOriginCatalogTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PerOriginReportTimeout = TimeSpan.FromSeconds(5);

    private static string ExtensionsCacheFile => Path.Combine(LauncherPaths.CacheDir, "workshop-extensions.json");
    private static string ThemePreviewFile => Path.Combine(LauncherPaths.CacheDir, "workshop-themes.json");
    private static string SkinPreviewFile => Path.Combine(LauncherPaths.CacheDir, "workshop-themes-v2.json");
    private static readonly WorkshopPreviewCache Previews = new(Path.Combine(LauncherPaths.CacheDir, "workshop-previews"));

    internal static async Task<Windows.Graphics.Imaging.SoftwareBitmap?> LoadPreviewAsync(WorkshopItem item, CancellationToken token)
    {
        if (LauncherOnlineStatus.Current.Mode == OnlineMode.Offline)
            return await Previews.LoadAsync(item, null, token).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, LauncherOnlineStatus.NetworkToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        handler.AllowAutoRedirect = false;
        using var client = new HttpClient(OnlineOperation.Guard(handler)) { MaxResponseContentBufferSize = WorkshopPreview.MaxBytes };
        return await Previews.LoadAsync(item, client, timeout.Token).ConfigureAwait(false);
    }

    internal static IReadOnlyList<WorkshopItem>? ReadCachedCatalogPreview()
    {
        LauncherWorkshopCatalogTransport.TryReadExtensionsCache(ExtensionsCacheFile, out var items, out var downloads, out _);
        var themes = LauncherWorkshopCatalogTransport.ReadThemePreview(ThemePreviewFile);
        var skins = LauncherWorkshopCatalogTransport.ReadThemePreview(SkinPreviewFile, skins: true);
        var preview = LauncherWorkshopCatalogParser.MergeWithThemes(items, downloads, themes, skins);
        return preview.Count == 0 ? null : preview;
    }

    private static HttpClient CreateWebsiteClient(TimeSpan timeout)
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
        return client;
    }

    private static Uri PrimaryOrigin => LauncherData.ServiceOrigin("LAUNCHER_SITE_ORIGIN", "https://vi.ramirinko.top");

    internal static string ResolveWebsiteUrl(string relativePath)
    {
        Uri origin = LauncherSiteRoutes.OrderedWorkshopOrigins(PrimaryOrigin)[0];
        return new Uri(origin, relativePath).AbsoluteUri;
    }

    internal static async Task<(IReadOnlyList<WorkshopItem> Items, IReadOnlyDictionary<string, int> ThemeDownloads, string UpdatedAt)>
        FetchExtensionsAsync(CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
        var primary = PrimaryOrigin;
        var origins = LauncherSiteRoutes.OrderedWorkshopOrigins(primary, anonymousCatalog: true);
        var result = await LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
            origins,
            LauncherConnectionHttp.GetWorkshopCatalogClient(LauncherConnectionRuntime.Settings),
            PerOriginCatalogTimeout,
            ExtensionsCacheFile,
            (host, ex) => LauncherLog.Write("workshop", $"Extensions catalog attempt failed ({host}): {LauncherWorkshopCatalogTransport.DescribeFailure(ex)}"),
            cancellation, LauncherBuildInfo.DisplayVersion).ConfigureAwait(false);
        // The optional compatibility feed must not mark a healthy catalog offline.
        if (result.Items.Any(LauncherWorkshopStore.NeedsCompatibility))
            await WorkshopCompatibility.RefreshAsync(CreateWebsiteClient, cancellation).ConfigureAwait(false);
        online.Complete(true);
        return result;
    }

    internal static async Task<WorkshopCatalogSnapshot> FetchCatalogAsync(CancellationToken cancellation, bool allowPreview = false, bool themesOnly = false)
    {
        IReadOnlyList<WorkshopItem> extensions = [];
        IReadOnlyDictionary<string, int> themeDownloads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string updatedAt = string.Empty;
        string? extError = null;
        bool extensionsFromCache = false;

        var extTask = themesOnly ? null : Task.Run(() => FetchExtensionsAsync(cancellation), cancellation);

        string source = LauncherThemeCatalog.ResolveUrl();
        bool official = source == LauncherThemeCatalog.DefaultUrl;
        var themeTask = ReadThemesAsync();

        async Task<LauncherThemeCatalog?> ReadThemesAsync()
        {
            try
            {
                var client = new LauncherThemeCatalogClient(LauncherHttpAccess.Client, source);
                return await client.FetchCombinedAsync(cancellation,
                    (modern, text) => LauncherWorkshopCatalogTransport.TryWriteCatalogCache(
                        modern ? SkinPreviewFile : ThemePreviewFile, text),
                    (modern, error) => LauncherLog.Write("workshop",
                        $"Theme directory {Path.GetFileName(modern ? SkinPreviewFile : ThemePreviewFile)} failed: {LauncherWorkshopCatalogTransport.DescribeFailure(error)}"))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                LauncherLog.Write("workshop", $"Theme catalog fetch failed: {LauncherWorkshopCatalogTransport.DescribeFailure(ex)}");
                return null;
            }
        }

        try
        {
            if (extTask is not null) (extensions, themeDownloads, updatedAt) = await extTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            extError = ex.Message;
            LauncherLog.Write("workshop", $"Extensions catalog fetch failed: {LauncherWorkshopCatalogTransport.DescribeFailure(ex)}");
            if (allowPreview && LauncherWorkshopCatalogTransport.TryReadExtensionsCache(ExtensionsCacheFile, out var cachedItems, out var cachedDownloads, out var cachedUpdatedAt))
            {
                extensions = cachedItems;
                themeDownloads = cachedDownloads;
                updatedAt = cachedUpdatedAt;
                extensionsFromCache = true;
                LauncherLog.Write("workshop", $"Extensions catalog loaded from local cache ({cachedItems.Count} items).");
            }
        }

        var themes = await themeTask.ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        bool unavailable = themes is null;
        // Never merge cached entries into a live, installable snapshot. A missing legacy
        // directory must not block downloads from the independent 2.0 directory or vice versa.
        if (unavailable && allowPreview && official)
        {
            themes = LauncherThemeCatalog.Merge(LauncherWorkshopCatalogTransport.ReadThemePreview(ThemePreviewFile),
                LauncherWorkshopCatalogTransport.ReadThemePreview(SkinPreviewFile, skins: true));
        }
        var merged = LauncherWorkshopCatalogParser.MergeWithThemes(extensions, themeDownloads, themes);
        return new WorkshopCatalogSnapshot(merged, updatedAt, extError, unavailable ? "themes-unavailable" : null,
            extensionsFromCache, !unavailable && themes?.Partial == true);
    }

    internal static async Task ReportDownloadAsync(string id, string kind, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;
        string payload = JsonSerializer.Serialize(new
        {
            id,
            kind,
            machineHash = LauncherTelemetryClient.MachineHash,
        });
        foreach (Uri origin in LauncherSiteRoutes.OrderedWorkshopOrigins(PrimaryOrigin))
        {
            try
            {
                using var client = CreateWebsiteClient(PerOriginReportTimeout);
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                Uri url = new(origin, LauncherWorkshopCatalogParser.ExtensionsDownloadReportPath);
                using var response = await client.PostAsync(url, content, cancellation).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Best-effort telemetry; try next origin and never block or fail installation.
            }
        }
    }
}
