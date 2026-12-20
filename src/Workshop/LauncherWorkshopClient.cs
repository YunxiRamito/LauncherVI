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
    private static HttpClient CreateWebsiteClient(TimeSpan timeout)
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
        return client;
    }

    internal static async Task<(IReadOnlyList<WorkshopItem> Items, IReadOnlyDictionary<string, int> ThemeDownloads, string UpdatedAt)>
        FetchExtensionsAsync(CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
        using var client = CreateWebsiteClient(TimeSpan.FromSeconds(12));
        using var response = await client.GetAsync(LauncherWorkshopCatalogParser.ExtensionsCatalogUrl, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        return LauncherWorkshopCatalogParser.ParseExtensionsJson(json);
    }

    internal static async Task<WorkshopCatalogSnapshot> FetchCatalogAsync(CancellationToken cancellation)
    {
        IReadOnlyList<WorkshopItem> extensions = [];
        IReadOnlyDictionary<string, int> themeDownloads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string updatedAt = string.Empty;
        string? extError = null;
        string? themeError = null;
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
        return new WorkshopCatalogSnapshot(merged, updatedAt, extError, themeError);
    }

    internal static async Task ReportDownloadAsync(string id, string kind, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;
        try
        {
            using var client = CreateWebsiteClient(TimeSpan.FromSeconds(5));
            string payload = JsonSerializer.Serialize(new
            {
                id,
                kind,
                machineHash = LauncherTelemetryClient.MachineHash,
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(LauncherWorkshopCatalogParser.ExtensionsDownloadReportUrl, content, cancellation)
                .ConfigureAwait(false);
            _ = response.StatusCode;
        }
        catch
        {
            // Best-effort telemetry; never block or fail installation.
        }
    }
}
