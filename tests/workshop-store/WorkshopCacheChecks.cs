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
        CheckRetentionAsync(root, cache).GetAwaiter().GetResult();
        Require(!Directory.EnumerateFiles(cache, "*.part").Any(), "part file leaked");
    }

    private static async Task CheckRetentionAsync(string root, string cache)
    {
        var now = DateTime.UtcNow;
        var source = Path.Combine(root, "import.zip");
        var names = new List<string>();
        for (byte index = 10; index < 40; index++)
        {
            byte[] bytes = Package(index);
            await File.WriteAllBytesAsync(source, bytes);
            string hash = Hash(bytes);
            await WorkshopPackageCache.RememberAsync(source, hash, bytes.Length, default);
            names.Add(Path.Combine(cache, hash + ".bin"));
        }
        Require(names.All(File.Exists), "30 newly stored packages must survive the former 20-item threshold");
        File.SetLastWriteTimeUtc(names[0], now.AddDays(-30));
        File.SetLastWriteTimeUtc(names[1], now.AddDays(-30).AddMinutes(1));
        File.SetLastWriteTimeUtc(names[2], now.AddDays(-29));
        string unused = Path.Combine(cache, "other.bin");
        string partial = names[3] + ".part";
        foreach (var file in new[] { unused, partial })
        {
            File.WriteAllText(file, "unowned");
            File.SetLastWriteTimeUtc(file, now.AddDays(-60));
        }
        string legacy = Directory.CreateDirectory(LauncherPaths.ExtrasCacheDir).FullName;
        byte[] archive = Package(60);
        string zip = Path.Combine(legacy, Hash(archive) + ".zip");
        File.WriteAllBytes(zip, archive);
        File.SetLastWriteTimeUtc(zip, now.AddDays(-50));
        string meta = Path.ChangeExtension(zip, ".json");
        File.WriteAllText(meta, JsonSerializer.Serialize(new { lastUsedAt = now.AddDays(-5) }));
        using (DownloadPackageCache.BeginBatch())
        {
            Require(!DownloadPackageCache.Clean(all: true) && !await DownloadPackageCache.MoveAsync(root),
                "in-flight batch must block removal and relocation");
            Require(File.Exists(names[0]), "batch must keep even upcoming expired files");
        }

        var count = DownloadPackageCache.Measure().Count;
        Require(DownloadPackageCache.Contains(Path.GetFileNameWithoutExtension(names[0])), "display lookup");
        Require(DownloadPackageCache.Clean(now: now) && !File.Exists(names[0]) && File.Exists(names[1]) &&
            File.Exists(zip) && DownloadPackageCache.Measure().Count == count - 1,
            "30 day boundary, passive browse and recent legacy metadata");
        Task<string> Offline() => throw new InvalidOperationException("unexpected network");
        string recovered = Path.Combine(root, "reused.zip");
        await WorkshopPackageCache.FetchAsync(recovered, Hash(archive), archive.Length, Offline, default);
        Require(File.ReadAllBytes(recovered).SequenceEqual(archive), "workshop must reuse legacy extras");
        await WorkshopPackageCache.FetchAsync(Path.Combine(root, "renewed.zip"),
            Path.GetFileNameWithoutExtension(names[2]), new FileInfo(names[2]).Length, Offline, default);
        Require(DownloadPackageCache.Clean(now: now.AddDays(2)) && File.Exists(names[2]) && !File.Exists(names[1]),
            "reuse renews retention, unrelated packages expire independently");

        var parent = Path.Combine(root, "disk2");
        string foreign = Path.Combine(Directory.CreateDirectory(Path.Combine(parent, "LauncherVI-Downloads")).FullName, "foreign.bin");
        File.WriteAllText(foreign, "third-party");
        Require(!await DownloadPackageCache.MoveAsync(parent) && File.Exists(foreign), "do not adopt unrelated folders");
        File.Delete(foreign);
        var before = DownloadPackageCache.Measure();
        Require(await DownloadPackageCache.MoveAsync(parent) && LauncherPaths.IsInside(parent, DownloadPackageCache.Location) &&
            DownloadPackageCache.Measure().Count == before.Count && !File.Exists(zip) && !File.Exists(meta),
            "move verifies packages, preserves use dates and retires legacy sidecars");
        await WorkshopPackageCache.FetchAsync(Path.Combine(root, "moved-reuse.zip"), Hash(archive), archive.Length, Offline, default);
        Require(await DownloadPackageCache.MoveAsync(null) && DownloadPackageCache.Location == cache &&
            DownloadPackageCache.Clean(all: true) && DownloadPackageCache.Measure().Count == 0 &&
            File.Exists(recovered) && File.Exists(source) && File.Exists(unused) && File.Exists(partial),
            "reset and clear affect package copies only");
        File.Delete(partial);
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
        foreach (string? hash in new[] { null, "", new string('z', 64) })
        {
            try
            {
                await Get("invalid-hash.zip", hash);
                throw new InvalidOperationException("invalid digest accepted");
            }
            catch (InvalidDataException) { }
        }
        foreach (long size in new[] { -1L, 0L, LauncherWorkshopStore.MaxPackageBytes + 1 })
        {
            try
            {
                await WorkshopPackageCache.FetchAsync(Path.Combine(root, "invalid-size.zip"), digest, size,
                    () => throw new InvalidOperationException("invalid size reached download"), default);
                throw new InvalidOperationException("invalid size restored from cache");
            }
            catch (InvalidDataException) { }
        }
        Require(downloads == 1 && File.Exists(Path.Combine(cache, digest + ".bin")), "invalid metadata used download or evicted cache");
        string wrong = Hash("another package"u8.ToArray());
        try
        {
            await Get("mismatch.zip", wrong);
            throw new InvalidOperationException("wrong download digest accepted");
        }
        catch (InvalidDataException) { }
        // A successful transport result cannot vouch for different bytes left in staging.
        byte[] truncated = data[..^1];
        foreach (var (payload, declaredHash) in new[] { (truncated, Hash(truncated)), (data, wrong) })
        {
            string path = Path.Combine(root, "wrong-file.zip");
            try
            {
                await WorkshopPackageCache.FetchAsync(path, declaredHash, data.Length, async () =>
                {
                    await File.WriteAllBytesAsync(path, payload);
                    return declaredHash;
                }, default);
                throw new InvalidOperationException("staged package mismatch accepted");
            }
            catch (InvalidDataException) { }
        }
        Require(!File.Exists(Path.Combine(cache, wrong + ".bin")) &&
            !File.Exists(Path.Combine(cache, Hash(truncated) + ".bin")), "mismatch entered cache");
    }
}
