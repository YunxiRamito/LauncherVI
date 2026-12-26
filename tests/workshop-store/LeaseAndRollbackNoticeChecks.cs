using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

internal static class LeaseAndRollbackNoticeChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class ReleaseProbe(List<string> released, string key) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            released.Add(key);
        }
    }

    private sealed class PayloadHandler(Func<byte[]> payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload()) });
    }

    internal static void Run(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "lease-and-rollback")).FullName;
        var previousLock = LauncherWorkshopStore.AcquireRepoWriteLock;
        var previousCapture = LauncherWorkshopStore.CaptureRollbackSnapshot;
        try
        {
            try
            {
                CheckOrderedRepoLocksAsync().GetAwaiter().GetResult();
            }
            finally
            {
                LauncherWorkshopStore.AcquireRepoWriteLock = previousLock;
            }
            CheckRollbackUnavailableAsync(root).GetAwaiter().GetResult();
        }
        finally
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = previousLock;
            LauncherWorkshopStore.CaptureRollbackSnapshot = previousCapture;
        }
    }

    private static async Task CheckOrderedRepoLocksAsync()
    {
        var acquired = new List<string>();
        var released = new List<string>();
        LauncherWorkshopStore.AcquireRepoWriteLock = (repo, _) =>
        {
            acquired.Add(repo);
            return Task.FromResult<IDisposable>(new ReleaseProbe(released, repo));
        };

        using (var scope = await LauncherWorkshopStore.AcquireOrderedRepoWriteLocksAsync(
                   [" Repo-B ", "repo-a", "REPO-A", "", "repo-b"]))
        {
            Require(acquired.SequenceEqual(["repo-a", "repo-b"]),
                "repo locks were not normalized, deduplicated and sorted: " + string.Join(",", acquired));
            scope.Dispose();
            Require(released.SequenceEqual(["repo-b", "repo-a"]),
                "repo locks were not released in reverse order: " + string.Join(",", released));
        }
        Require(released.Count == 2 && acquired.Count == 2, "repo lock scope released twice or acquired twice");

        var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        released.Clear();
        LauncherWorkshopStore.AcquireRepoWriteLock = async (repo, token) =>
        {
            if (repo == "repo-a") return new ReleaseProbe(released, repo);
            secondEntered.TrySetResult(true);
            await blockers.Task.WaitAsync(token).ConfigureAwait(false);
            return new ReleaseProbe(released, repo);
        };

        using var cts = new CancellationTokenSource();
        var pending = LauncherWorkshopStore.AcquireOrderedRepoWriteLocksAsync(["repo-b", "repo-a"], cts.Token);
        Require(await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)), "ordered lock waiter did not start");
        cts.Cancel();
        blockers.TrySetCanceled();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("cancelled repo lock acquisition slipped through");
        }
        catch (OperationCanceledException)
        {
        }
        Require(released.SequenceEqual(["repo-a"]), "cancelled repo lock acquisition leaked the first lease");
    }

    private static async Task CheckRollbackUnavailableAsync(string root)
    {
        string targetDir = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
        File.WriteAllText(Path.Combine(targetDir, "game.exe"), "test");
        var build = LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "lease/rollback",
            Version = "1.0",
            BuildId = "default",
            Directory = targetDir,
            FileName = "game.exe",
            SizeBytes = 4,
        });
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "records.json"));
        byte[] payload = Zip("lease-rollback.dll", "v1");
        using var http = new HttpClient(new PayloadHandler(() => payload));

        WorkshopItem Item(string version, byte[] bytes) => LauncherWorkshopCatalogParser.ParseExtensionsJson(
            JsonSerializer.Serialize(new
            {
                items = new[]
                {
                    new
                    {
                        id = "lease.rollback",
                        kind = "mod",
                        packageMode = "mod-package",
                        version,
                        installLayout = "mods-dir",
                        package = new
                        {
                            url = "workshop/lease-rollback-" + version + ".zip",
                            sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                            sizeBytes = bytes.Length,
                        },
                    },
                },
            })).Items.Single();

        var first = Item("1.0", payload);
        var installed = await LauncherWorkshopStore.SyncModAcrossReposAsync(first, [target], [], null, default,
            registry, http, _ => null).ConfigureAwait(false);
        Require(installed.Ok && installed.InstalledCount == 1 && !installed.RollbackUnavailable,
            "fixture install failed or reported rollback failure: " + installed.Summary);
        var previous = registry.Load().Single(r =>
            r.Id == "lease.rollback" && LauncherWorkshopStore.MatchesTargetBuild(r, target));

        byte[] nextPayload = Zip("lease-rollback.dll", "v2");
        payload = nextPayload;
        var updateItem = Item("1.1", nextPayload);
        LauncherWorkshopStore.CaptureRollbackSnapshot = (_, _) => false;
        var updated = await LauncherWorkshopStore.SyncModAcrossReposAsync(updateItem, [target], [], null, default,
            registry, http, _ => null,
            update: new WorkshopModUpdate(updateItem, previous, target)).ConfigureAwait(false);
        Require(updated.Ok && updated.InstalledCount == 1, "update failed: " + updated.Summary);
        Require(updated.RollbackUnavailable && updated.Summary.Contains("回滚", StringComparison.Ordinal),
            "missing explicit no-rollback notice: " + updated.Summary);
    }

    private static byte[] Zip(string name, string content)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(archive.CreateEntry(name).Open()))
            writer.Write(content);
        return stream.ToArray();
    }
}
