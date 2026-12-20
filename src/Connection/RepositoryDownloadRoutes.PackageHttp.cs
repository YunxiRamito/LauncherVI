using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class HostedDownloads
{
    static partial void ConfigureClient(bool github, ref HttpClient? client)
    {
        // The configured anonymous proxy may serve GitHub. Author connections
        // must resolve and pin public IPs locally without delegating DNS to it.
        var handler = github
            ? LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download)
            : CreateHandler(false);
        client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = Timeout.InfiniteTimeSpan };
    }
}

internal static partial class RepositoryDownloadRoutes
{
    // Stand-alone tests and tools use their injected HTTP transport. Desktop requests
    // use the download proxy and online-session guard, without cross-origin redirects.
    static partial void SelectPackageClient(ref HttpClient client) => client = LauncherHttpAccess.PackageClient;
}
