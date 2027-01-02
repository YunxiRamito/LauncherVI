using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

// A process uses one data directory. Keep its signed revision floor outside the disposable cache.
internal static class WorkshopCompatibility
{
    private static readonly Lazy<WorkshopCompatibilityStore> Store = new(() =>
        new WorkshopCompatibilityStore(Path.Combine(LauncherPaths.DataDir, "workshop-compatibility-v1.json"),
            WorkshopCompatibilityManifest.PublicKeyPem, TimeProvider.System, message => LauncherLog.Write("workshop", message)));

    internal static WorkshopCompatibilityEntry? Find(string id, string version, string sha256) =>
        Store.Value.Find(id, version, sha256);

    internal static Task RefreshAsync(Func<TimeSpan, HttpClient> createClient, CancellationToken cancellation) =>
        Store.Value.RefreshAsync(createClient, cancellation);
}
