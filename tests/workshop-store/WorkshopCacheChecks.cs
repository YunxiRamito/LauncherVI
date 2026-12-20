using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

internal static class WorkshopCacheChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] Package(byte value)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry("cache-test.dll").Open()) entry.WriteByte(value);
        return bytes.ToArray();
    }

    internal static void Run(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "cache-checks")).FullName;
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "records.json"));
        string cache = Path.Combine(LauncherPaths.CacheDir, "workshop-packages");
        Require(LauncherPaths.IsInside(testRoot, cache), "cache must be in the sandbox");
        string Cached(byte[] data) => Path.Combine(cache, Hash(data) + ".bin");
        ModTargetBuild Build(string name)
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "game.exe"), "fixture");
            return new("test/" + name, "v1", "default", dir, "game.exe");
        }

        int requests = 0;
        byte[] origin = Package(1);
        var template = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
        {
            items = new[] { new { id = "community.cache-test", kind = "mod", packageMode = "mod-package",
                version = "1.0", installLayout = "mods-dir", package = new { url = "workshop/cache-test.zip",
                    sha256 = Hash(origin), sizeBytes = origin.Length } } }
        })).Items.Single();
        using var http = new HttpClient(new MockZipHandler(() => { requests++; return origin; }));
        void Install(string name, byte value, int expectedRequests)
        {
            var target = Build(name);
            var item = template with { PackageSha256 = Hash(origin), SizeBytes = origin.Length };
            var result = LauncherWorkshopStore.SyncModAcrossReposAsync(item, [target], [], null, default,
                registry, http, _ => null).GetAwaiter().GetResult();
            Require(result.Ok && result.InstalledCount == 1, name + ": " + result.Summary);
            Require(File.ReadAllBytes(Path.Combine(target.Directory, "mods", "cache-test.dll")).SequenceEqual(new[] { value }),
                "wrong target bytes: " + name);
            Require(requests == expectedRequests, $"HTTP requests after {name}: {requests}, expected {expectedRequests}");
        }

        Install("a", 1, 1);
        Require(File.ReadAllBytes(Cached(origin)).SequenceEqual(origin), "cache missing after A");
        Install("b", 1, 1);
        var corrupted = origin.ToArray();
        corrupted[^1] ^= 1;
        File.WriteAllBytes(Cached(origin), corrupted);
        Install("same-length-corruption", 1, 2);
        Require(File.ReadAllBytes(Cached(origin)).SequenceEqual(origin), "bad hash not repaired");
        File.WriteAllBytes(Cached(origin), [1]);
        Install("truncated", 1, 3);
        string first = Cached(origin);
        origin = Package(2);
        Install("different-hash", 2, 4);
        Require(File.Exists(first) && File.Exists(Cached(origin)), "different digests should coexist");

        origin = Package(3);
        string local = Path.Combine(root, "local.zip");
        File.WriteAllBytes(local, origin);
        var imported = LauncherWorkshopStore.ImportLocalModToRepos(local, [Build("local")], registry: registry,
            runningProcessChecker: _ => null);
        Require(imported.Ok, imported.Summary);
        File.Delete(local);
        Install("local-reuse", 3, 4);

        CheckFetchAsync(root, cache).GetAwaiter().GetResult();
        Require(!Directory.EnumerateFiles(cache, "*.part").Any(), "part file leaked");
    }

    private static async Task CheckFetchAsync(string root, string cache)
    {
        byte[] data = Package(4);
        string digest = Hash(data);
        int downloads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Get(string name, string? hash, CancellationToken token = default)
        {
            string destination = Path.Combine(root, name);
            return WorkshopPackageCache.FetchAsync(destination, hash, data.Length, async () =>
            {
                Interlocked.Increment(ref downloads);
                started.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await File.WriteAllBytesAsync(destination, data, token);
                return digest;
            }, token);
        }

        Task<string> leader = Get("leader.zip", digest);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        Task<string> waiter = Get("cancelled.zip", digest, cancel.Token);
        Task<string> follower = Get("follower.zip", digest.ToUpperInvariant());
        try
        {
            cancel.Cancel();
            try
            {
                await waiter.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("cancelled waiter succeeded");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(leader, follower).WaitAsync(TimeSpan.FromSeconds(10));
        Require(downloads == 1 && !File.Exists(Path.Combine(root, "cancelled.zip")), "waiter affected shared download");
        File.Delete(Path.Combine(root, "leader.zip"));
        Require(File.ReadAllBytes(Path.Combine(root, "follower.zip")).SequenceEqual(data), "staging copies not isolated");
        await Get("missing-hash.zip", null);
        await Get("empty-hash.zip", "");
        await Get("invalid-hash.zip", new string('z', 64));
        Require(downloads == 4, "unverified request used cache");
        string wrong = Hash("another package"u8.ToArray());
        try
        {
            await Get("mismatch.zip", wrong);
            throw new InvalidOperationException("wrong download digest accepted");
        }
        catch (InvalidDataException) { }
        Require(!File.Exists(Path.Combine(cache, wrong + ".bin")), "mismatch entered cache");
    }
}
