namespace LauncherVI;

internal sealed record WorkshopExtensionSummary(
    string Id,
    string Kind,
    string PackageMode,
    string Version,
    string Author,
    string Title,
    string Description,
    string? PackageUrl,
    string? PackageSha256,
    IReadOnlyList<string> TargetRepos,
    IReadOnlyList<string> Capabilities,
    string MinLauncherVersion = "",
    string InstallLayout = LauncherWorkshopCatalogParser.LayoutModsDir);

internal sealed record WorkshopThemeSummary(
    string Id,
    string Name,
    string Author,
    string Description,
    string? DownloadUrl,
    LauncherThemeCatalogEntry? Entry = null);

internal sealed record WorkshopImportOutcome(bool Ok, string Message, string? InstalledPath = null);

/// <summary>
/// Compatibility facade for ramirinkovi:// deep links, delegating all catalog fetching,
/// URL allowlisting, tracked installation, and download reporting to
/// <see cref="LauncherWorkshopClient"/> and <see cref="LauncherWorkshopStore"/>.
/// </summary>
internal static class LauncherWorkshopImport
{
    internal static bool IsAllowedPackageUrl(string? raw, out Uri? uri) =>
        LauncherWorkshopCatalogParser.IsAllowedPackageUrl(raw, out uri);

    internal static async Task<WorkshopItem?> FetchItemAsync(string kind, string id, CancellationToken cancellation)
    {
        var snapshot = await LauncherWorkshopClient.FetchCatalogAsync(cancellation).ConfigureAwait(false);
        return snapshot.Items.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(kind) || string.Equals(item.Kind, kind, StringComparison.OrdinalIgnoreCase)));
    }

    internal static async Task<WorkshopExtensionSummary?> FetchExtensionAsync(string id, CancellationToken cancellation, string language = "zh-CN")
    {
        var item = await FetchItemAsync(string.Empty, id, cancellation).ConfigureAwait(false);
        if (item is null || string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            return null;

        return new WorkshopExtensionSummary(
            Id: item.Id,
            Kind: item.Kind,
            PackageMode: item.PackageMode,
            Version: item.Version,
            Author: item.Author,
            Title: item.LocalizedTitle(language),
            Description: item.LocalizedDescription(language),
            PackageUrl: item.PackageUrl,
            PackageSha256: item.PackageSha256,
            TargetRepos: item.TargetRepos,
            Capabilities: item.Capabilities,
            MinLauncherVersion: item.MinLauncherVersion,
            InstallLayout: item.InstallLayout);
    }

    internal static async Task<WorkshopThemeSummary?> FetchThemeAsync(string id, CancellationToken cancellation, string language = "zh-CN")
    {
        var item = await FetchItemAsync("theme", id, cancellation).ConfigureAwait(false);
        if (item is null)
            return null;

        return new WorkshopThemeSummary(
            Id: item.Id,
            Name: item.LocalizedTitle(language),
            Author: item.Author,
            Description: item.LocalizedDescription(language),
            DownloadUrl: item.PackageUrl,
            Entry: item.ThemeEntry);
    }

    internal static async Task<WorkshopImportOutcome> DownloadAndInstallExtensionAsync(
        WorkshopExtensionSummary ext,
        string? requestedRepo,
        CancellationToken cancellation)
    {
        var item = new WorkshopItem(
            Id: ext.Id,
            Kind: ext.Kind,
            PackageMode: ext.PackageMode,
            Version: ext.Version,
            MinLauncherVersion: ext.MinLauncherVersion,
            Author: ext.Author,
            Titles: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["zh-CN"] = ext.Title },
            Descriptions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["zh-CN"] = ext.Description },
            Categories: [],
            TargetRepos: ext.TargetRepos,
            Capabilities: ext.Capabilities,
            Tags: [],
            SourceUrl: null,
            PackageUrl: ext.PackageUrl,
            PackageSha256: ext.PackageSha256,
            SizeBytes: 0,
            Downloads: 0,
            Featured: false,
            PublishedAt: string.Empty,
            Changelog: string.Empty,
            InstallLayout: ext.InstallLayout);

        var result = await LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            item,
            requestedRepo,
            progress: null,
            cancellation).ConfigureAwait(false);

        if (result.Ok)
            _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, item.Kind, CancellationToken.None);

        return new WorkshopImportOutcome(result.Ok, result.Message, result.InstalledPath);
    }
}
