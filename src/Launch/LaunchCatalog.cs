using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchCatalog(Func<bool> offline, Func<CancellationToken, Task<RepositoryCatalog?>> disk,
    Func<RepositoryCatalog?, CancellationToken, Task<(CatalogRefreshResult, PortProfileCatalogRefreshResult)>> cloud)
{
    /// <summary>每次启动前并发轻量对比云端仓库目录与端口专项配置档：有变更就刷新本地快照，304 零开销复用，404/断网沿用本地。</summary>
    internal async Task RefreshAsync(PublishedSnapshot<RepositoryCatalog> catalog,
        LauncherJob job, CancellationToken token, bool alreadyInstalled)
    {
        token.ThrowIfCancellationRequested();
        var current = catalog.Current;

        // Only an installed, selected version can skip the two cloud probes. Reuse
        // the normal fallback and keep the compatibility and ownership checks below.
        if (alreadyInstalled && offline())
        {
            current ??= await disk(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The engine reads the shared catalog directly. A concurrent online
            // refresh always wins over an older disk snapshot.
            catalog.TryPublish(null, current);
            return;
        }

        var (result, profileResult) = await cloud(current, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Catalog is not null && !catalog.TryPublish(current, result.Catalog))
            job.Log("仓库目录已更新，保留较新的目录");

        else if (result.Updated && current is not null)
            job.Log("检测到云端仓库契约更新，已同步最新配置");
        else if (result.UsedFallback && !string.IsNullOrWhiteSpace(result.Error))
            job.Log(result.Catalog is not null
                ? $"云端契约对比未成功（{result.Error}），继续使用本地契约"
                : $"云端契约读取失败（{result.Error}），且无本地契约快照", "warn");

        if (profileResult.Updated)
            job.Log($"检测到云端端口专项配置档更新，已同步 {profileResult.ProfileCount} 套配置");
    }

    internal static async Task<(CatalogRefreshResult, PortProfileCatalogRefreshResult)> FetchAsync(
        System.Net.Http.HttpClient client, RepositoryCatalog? current, CancellationToken token)
    {
        var downloader = new RepositoryDownloader(client);
        Task<CatalogRefreshResult> repoTask = downloader.RefreshCatalogIfChangedAsync(
            current, token, RepositoryDownloader.DefaultLaunchRefreshTimeout);
        Task<PortProfileCatalogRefreshResult> profileTask = LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
            client, token, LauncherPortProfiles.DefaultCloudRefreshTimeout, markAutoRefresh: true);
        await Task.WhenAll(repoTask, profileTask).ConfigureAwait(false);

        CatalogRefreshResult result = await repoTask.ConfigureAwait(false);
        PortProfileCatalogRefreshResult profileResult = await profileTask.ConfigureAwait(false);
        return (result, profileResult);
    }
}
