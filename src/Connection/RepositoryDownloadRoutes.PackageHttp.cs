using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class RepositoryDownloadRoutes
{
    // Stand-alone tests and tools use their injected HTTP transport. Desktop requests
    // use the download proxy and online-session guard, without cross-origin redirects.
    static partial void SelectPackageClient(ref HttpClient client) => client = LauncherHttpAccess.PackageClient;
}
