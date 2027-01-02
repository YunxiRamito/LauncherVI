using System.Diagnostics;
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
        string staging = Path.Combine(root, "not-enough-space.zip");
        foreach (var (language, expected) in new[] { ("zh-CN", "暂存空间不足"), ("zh-Hant", "暫存空間不足"),
            ("en", "Not enough space"), ("ja", "空き容量が不足") })
        {
            try
            {
                WorkshopPackageCache.RequireStagingSpace(staging, long.MaxValue, language);
                throw new InvalidOperationException("insufficient staging capacity was accepted");
            }
            catch (InvalidDataException error)
            {
                Require(error.Message.Contains(expected) && error.Message.Contains(Path.GetPathRoot(staging)!) &&
                    !File.Exists(staging), "missing localized staging error for " + language);
            }
        }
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

        DownloadPackageCache.SetWorkshopPackages([Hash(origin)]);
        Require(!DownloadPackageCache.Contains(Hash(origin)) && requests == 0,
            "browsing a catalog must not prefetch missing packages");
        Install("a", 1, 1);
        Require(File.ReadAllBytes(Cached(origin)).SequenceEqual(origin), "cache missing after A");
        Install("b", 1, 1);
        var cleared = DownloadPackageCache.CleanAll();
        Require(cleared.Completed && cleared.Count == 1 && cleared.Bytes == origin.Length &&
            !File.Exists(Cached(origin)) && registry.Load().Count == 2 && requests == 1 &&
            File.ReadAllBytes(Path.Combine(root, "a", "mods", "cache-test.dll")).SequenceEqual(new byte[] { 1 }),
            $"clearing must leave installed files and records intact without refetching: {cleared} eligible={DownloadPackageCache.Recoverable().Count} cached={File.Exists(Cached(origin))} installed={registry.Load().Count} requests={requests}");
        Install("after-clear", 1, 2);
        var corrupted = origin.ToArray();
        corrupted[^1] ^= 1;
        File.WriteAllBytes(Cached(origin), corrupted);
        Install("same-length-corruption", 1, 3);
        Require(File.ReadAllBytes(Cached(origin)).SequenceEqual(origin), "bad hash not repaired");
        File.WriteAllBytes(Cached(origin), [1]);
        Install("truncated", 1, 4);
        string first = Cached(origin);
        origin = Package(2);
        Install("different-hash", 2, 5);
        Require(File.Exists(first) && File.Exists(Cached(origin)), "different digests should coexist");

        origin = Package(3);
        string local = Path.Combine(root, "local.zip");
        File.WriteAllBytes(local, origin);
        var imported = LauncherWorkshopStore.ImportLocalModToRepos(local, [Build("local")], registry: registry,
            runningProcessChecker: _ => null);
        Require(imported.Ok, imported.Summary);
        File.Delete(local);
        Install("local-reuse", 3, 5);

        CheckFetchAsync(root, cache).GetAwaiter().GetResult();
        CheckRetentionAsync(root, cache).GetAwaiter().GetResult();
        Require(!Directory.EnumerateFiles(cache, "*.part").Any(), "part file leaked");
        CheckBudgetAsync(root, cache).GetAwaiter().GetResult();
        if (OperatingSystem.IsWindows()) CheckLongPathAsync(root).GetAwaiter().GetResult();
    }

    private static async Task CheckLongPathAsync(string root)
    {
        string parent = Path.Combine(root, new string('a', 110), new string('b', 110));
        Require(await DownloadPackageCache.MoveAsync(parent), "relocate to a long cache path");
        byte[] bytes = Package(42);
        string digest = Hash(bytes);
        string file = Path.Combine(DownloadPackageCache.Location, digest + ".bin");
        Require(file.Length > 260 && DownloadPackageCache.HasSpace(file, bytes.Length), "long path space check");
        await File.WriteAllBytesAsync(file, bytes);
        DownloadPackageCache.SetWorkshopPackages([digest]);
        var result = DownloadPackageCache.CleanAll();
        Require(result.Count == 1 && result.Bytes == bytes.Length && !File.Exists(file),
            $"long cache path must remain cleanable: {result}");
        Require(await DownloadPackageCache.MoveAsync(null), "restore default cache path");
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
        DownloadPackageCache.SetWorkshopPackages(DownloadPackageCache.Inventory()
            .Select(p => Path.GetFileNameWithoutExtension(p.Path)).ToArray());
        using (DownloadPackageCache.BeginBatch())
        {
            Require(!DownloadPackageCache.CleanAll().Completed && !await DownloadPackageCache.MoveAsync(root),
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
            DownloadPackageCache.CleanAll().Completed && DownloadPackageCache.Measure().Count == 0 &&
            File.Exists(recovered) && File.Exists(source) && File.Exists(unused) && File.Exists(partial),
            "reset and clear affect package copies only");
        File.Delete(partial);
    }

    // Scale the 1 GiB / 768 MiB policy to 1024 / 768 bytes. Seed old files directly,
    // without relying on a cache write or in-memory history in this process.
    private static async Task CheckBudgetAsync(string root, string cache)
    {
        var now = DateTime.UtcNow;
        string Seed(byte value, int age, int length = 256)
        {
            byte[] bytes = new byte[length];
            bytes[0] = value;
            string file = Path.Combine(cache, Hash(bytes) + ".bin");
            File.WriteAllBytes(file, bytes);
            File.SetLastWriteTimeUtc(file, now.AddDays(-age));
            return file;
        }
        static string Key(string path) => Path.GetFileNameWithoutExtension(path);
        var files = new[] { Seed(1, 6), Seed(2, 5), Seed(3, 4), Seed(4, 3) };
        DownloadPackageCache.SetWorkshopPackages(files.Select(Key));
        Require(DownloadPackageCache.Trim(1024, 768, now).Count == 0 && files.All(File.Exists),
            "exactly at the limit must not evict");
        Task<string> Offline() => throw new InvalidOperationException("unexpected network");
        await WorkshopPackageCache.FetchAsync(Path.Combine(root, "lru-hit.bin"), Key(files[0]), 256, Offline, default);
        string fifth = Seed(5, 2);
        DownloadPackageCache.SetWorkshopPackages(files.Append(fifth).Select(Key));
        Require(DownloadPackageCache.Contains(Key(files[1])), "passive lookup of oldest package");
        var trim = DownloadPackageCache.Trim(1024, 768, now);
        Require(trim.Completed && trim.Count == 2 && trim.Bytes == 512 && trim.Skipped == 0 &&
            DownloadPackageCache.Measure().Bytes == 768 && File.Exists(files[0]) &&
            !File.Exists(files[1]) && !File.Exists(files[2]) && File.Exists(files[3]) && File.Exists(fifth),
            "verified reuse renews recency, browsing does not, and trimming reaches the low-water mark");
        Require(DownloadPackageCache.CleanAll().Count == 3, "clear surviving packages");

        string huge = Seed(6, 0, 1025);
        DownloadPackageCache.SetWorkshopPackages([Key(huge)]);
        using (DownloadPackageCache.BeginBatch())
        {
            await WorkshopPackageCache.FetchAsync(Path.Combine(root, "oversize.bin"), Key(huge), 1025, Offline, default);
            Require(!DownloadPackageCache.Trim(1024, 768).Completed && File.Exists(huge),
                "oversized package must be usable throughout installation");
        }
        foreach (string scope in new[] { "batch", "lease" })
            await CheckOtherProcessAsync(huge, scope);
        trim = DownloadPackageCache.Trim(1024, 768);
        Require(trim.Completed && trim.Count == 1 && trim.Bytes == 1025 && !File.Exists(huge) &&
            new FileInfo(Path.Combine(root, "oversize.bin")).Length == 1025, "oversized package not reclaimed after release");

        string local = Seed(7, 40), withdrawn = Seed(8, 40), busy = Seed(9, 40), eligible = Seed(10, 40);
        string extra = Path.Combine(LauncherPaths.ExtrasCacheDir, Key(eligible) + ".zip");
        File.Move(eligible, extra);
        string sidecar = Path.ChangeExtension(extra, ".json");
        var keep = new[] { sidecar, Path.ChangeExtension(sidecar, ".part"), eligible + ".part",
            Path.Combine(cache, "unrecognized.bin"), Path.Combine(cache, "metadata.json"),
            Path.Combine(LauncherPaths.CacheDir, "mod-rollback", Key(eligible) + ".bin"),
            Path.Combine(LauncherPaths.CacheDir, "workshop-staging", Key(eligible) + ".bin") };
        foreach (var path in keep)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }
        DownloadPackageCache.SetWorkshopPackages([]);
        Require(DownloadPackageCache.Trim(128, 96, now).Count == 0 && DownloadPackageCache.CleanAll().Count == 0,
            "an empty catalog cannot authorize eviction");
        var staleResponse = DownloadPackageCache.BeginWorkshopCatalog();
        DownloadPackageCache.SetWorkshopPackages([Key(local), Key(busy)]);
        staleResponse([Key(withdrawn)]); // A delayed earlier request must not make this removable again.
        DownloadPackageCache.BeginRepositoryCatalog()([Key(eligible)]);
        try
        {
            DownloadPackageCache.ProtectedPackages = () => [Key(local)];
            DownloadPackageCache.AllowCleanup = () => false;
            Require(DownloadPackageCache.Trim(128, 96, now).Count == 0 && DownloadPackageCache.CleanAll().Count == 0,
                "offline must retain cached packages");
            DownloadPackageCache.AllowCleanup = () => true;
            using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var result = DownloadPackageCache.CleanAll();
                Require(result.Count == 1 && result.Bytes == 256 && result.Skipped == 3 &&
                    File.Exists(busy) && File.Exists(withdrawn) && File.Exists(local) && !File.Exists(extra),
                    $"manual cleanup must skip locked, unavailable and locally protected files: {result}");
            }
            trim = DownloadPackageCache.Trim(128, 96, now);
            Require(trim.Count == 1 && trim.Bytes == 256 && trim.Skipped == 2 &&
                !File.Exists(busy) && File.Exists(local) && File.Exists(withdrawn),
                $"automatic cleanup must share manual eligibility and retry unlocked packages: {trim}");
            Require(keep.All(p => File.ReadAllText(p) == "{}"), "metadata, partial, staging, rollback or unrelated file changed");
        }
        finally
        {
            DownloadPackageCache.AllowCleanup = null;
            DownloadPackageCache.ProtectedPackages = null;
            DownloadPackageCache.BeginRepositoryCatalog()([]);
        }
        DownloadPackageCache.SetWorkshopPackages([Key(local), Key(withdrawn)]);
        Require(DownloadPackageCache.CleanAll().Count == 2, "newly available packages should become removable");
        DownloadPackageCache.SetWorkshopPackages([]);
        foreach (var path in keep) File.Delete(path);
    }

    internal static async Task<int> HoldAsync(string scope, string digest)
    {
        string data = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA") ?? "";
        Require(Path.IsPathFullyQualified(data) && LauncherPaths.IsInside(Path.GetTempPath(), data) &&
            Path.GetFileName(data) == "data" &&
            Directory.GetParent(data)?.Name.StartsWith("launchervi-workshop-checks-", StringComparison.Ordinal) == true,
            "only hold a test cache");
        using IDisposable held = scope switch
        {
            "batch" => DownloadPackageCache.BeginBatch(),
            "lease" => await DownloadPackageCache.AcquireAsync(digest, default) ?? throw new InvalidOperationException("no lease"),
            _ => throw new ArgumentException("unexpected scope")
        };
        Console.WriteLine("ready");
        return await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(20)) == "release" ? 0 : 1;
    }

    private static async Task CheckOtherProcessAsync(string path, string scope)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("missing host");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(WorkshopCacheChecks).Assembly.Location);
        start.ArgumentList.Add("--hold-package-cache");
        start.ArgumentList.Add(scope);
        start.ArgumentList.Add(Path.GetFileNameWithoutExtension(path));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("child did not start");
        try
        {
            Require(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready", scope + " not ready");
            var clear = DownloadPackageCache.CleanAll();
            var trim = DownloadPackageCache.Trim(1024, 768);
            Require(!clear.Completed && !trim.Completed && clear.Count == 0 && trim.Count == 0 &&
                File.Exists(path) && !child.HasExited, "cleanup bypassed another process's " + scope);
            if (scope == "lease")
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    using var duplicate = await DownloadPackageCache.AcquireAsync(Path.GetFileNameWithoutExtension(path), stop.Token);
                    throw new InvalidOperationException("a concurrent process acquired the same digest");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally
        {
            if (!child.HasExited) child.StandardInput.WriteLine("release");
            if (!child.WaitForExit(5000))
            {
                child.Kill();
                child.WaitForExit();
            }
        }
        Require(child.ExitCode == 0, scope + " lease holder failed");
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

        var fresh = Package(89);
        string interrupted = Path.Combine(root, "interrupted.zip"), hash89 = Hash(fresh);
        try
        {
            await WorkshopPackageCache.FetchAsync(interrupted, hash89, fresh.Length, async () =>
            {
                await File.WriteAllBytesAsync(interrupted, fresh[..^1]);
                throw new IOException("simulated disconnect");
            }, default);
            throw new InvalidOperationException("interrupted transfer succeeded");
        }
        catch (IOException ex) when (ex.Message == "simulated disconnect") { }
        Require(!DownloadPackageCache.Contains(hash89), "interrupted transfer published an incomplete package");
        await WorkshopPackageCache.FetchAsync(interrupted, hash89, fresh.Length, async () =>
        {
            await File.WriteAllBytesAsync(interrupted, fresh);
            return hash89;
        }, default);
        Require(File.ReadAllBytes(Path.Combine(cache, hash89 + ".bin")).SequenceEqual(fresh),
            "retry must publish only verified bytes");
    }
}
