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

    private static HttpClient CreateWebsiteClient(TimeSpan timeout)
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
        return client;
    }

    internal static IReadOnlyList<Uri> OrderedWorkshopOrigins()
    {
        var primary = LauncherData.ServiceOrigin("LAUNCHER_SITE_ORIGIN", "https://vi.ramirinko.top");
        var origins = LauncherSiteRoutes.OrderedSiteOrigins(primary)
            .Where(origin => !string.Equals(origin.Host, LauncherConnectionHttp.DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (origins.Count == 0)
            origins.Add(new Uri("https://vi.ramirinko.top"));
        return origins;
    }

    internal static string ResolveWebsiteUrl(string relativePath)
    {
        Uri origin = OrderedWorkshopOrigins()[0];
        return new Uri(origin, relativePath).AbsoluteUri;
    }

    internal static async Task<(IReadOnlyList<WorkshopItem> Items, IReadOnlyDictionary<string, int> ThemeDownloads, string UpdatedAt)>
        FetchExtensionsAsync(CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
        return await LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
            OrderedWorkshopOrigins(),
            CreateWebsiteClient,
            PerOriginCatalogTimeout,
            ExtensionsCacheFile,
            (host, ex) => LauncherLog.Write("workshop", $"Extensions catalog attempt failed ({host}): {ex.Message}"),
            cancellation).ConfigureAwait(false);
    }

    internal static async Task<WorkshopCatalogSnapshot> FetchCatalogAsync(CancellationToken cancellation)
    {
        IReadOnlyList<WorkshopItem> extensions = [];
        IReadOnlyDictionary<string, int> themeDownloads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string updatedAt = string.Empty;
        string? extError = null;
        string? themeError = null;
        bool extensionsFromCache = false;
        LauncherThemeCatalog? themeCatalog = null;

        var extTask = Task.Run(() => FetchExtensionsAsync(cancellation), cancellation);

        var themeTask = Task.Run(async () =>
        {
            var themeClient = new LauncherThemeCatalogClient(LauncherHttpAccess.Client);
            return await themeClient.FetchAsync(cancellation).ConfigureAwait(false);
        }, cancellation);

        try
        {
            (extensions, themeDownloads, updatedAt) = await extTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            extError = ex.Message;
            LauncherLog.Write("workshop", $"Extensions catalog fetch failed: {ex.Message}");
            if (LauncherWorkshopCatalogTransport.TryReadExtensionsCache(ExtensionsCacheFile, out var cachedItems, out var cachedDownloads, out var cachedUpdatedAt))
            {
                extensions = cachedItems;
                themeDownloads = cachedDownloads;
                updatedAt = cachedUpdatedAt;
                extensionsFromCache = true;
                LauncherLog.Write("workshop", $"Extensions catalog loaded from local cache ({cachedItems.Count} items).");
            }
        }

        try
        {
            themeCatalog = await themeTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            themeError = ex.Message;
            LauncherLog.Write("workshop", $"Themes catalog fetch failed: {ex.Message}");
        }

        var merged = LauncherWorkshopCatalogParser.MergeWithThemes(extensions, themeDownloads, themeCatalog);
        return new WorkshopCatalogSnapshot(merged, updatedAt, extError, themeError, extensionsFromCache);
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
        foreach (Uri origin in OrderedWorkshopOrigins())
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
