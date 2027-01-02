using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Mcp;

if (args is ["--hold-package-cache", var cacheScope, var cacheLeaseDigest])
    return await WorkshopCacheChecks.HoldAsync(cacheScope, cacheLeaseDigest);

string testRoot = Path.Combine(Path.GetTempPath(), $"launchervi-workshop-checks-{Guid.NewGuid():N}");
Directory.CreateDirectory(testRoot);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(testRoot, "data"));

int passed = 0;
int failed = 0;

void Check(string name, Action body)
{
    if (args is ["--offline-catalog"] && !name.StartsWith("MergeWithThemes ", StringComparison.Ordinal)
        && !name.StartsWith("workshop catalog transport:", StringComparison.Ordinal)) return;
    if (args is ["--vise"] && !name.StartsWith("VISE ", StringComparison.Ordinal)) return;
    if (args is ["--danmaku-widget"] && !name.StartsWith("Danmaku widget ", StringComparison.Ordinal)) return;
    if (args is ["--inventory"] && !new[] { "Mod inventory", "Repo-upgrade", "Running process lock",
        "Per-repo enable", "winmm.dll", "Multi-repo install", "appdata-mods install" }
        .Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) return;
    try
    {
        body();
        Console.WriteLine($"PASS  {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL  {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool cond, string message)
{
    if (!cond)
        throw new InvalidOperationException(message);
}

static byte[] CreateZipBytes(params (string EntryName, byte[] Content)[] entries)
{
    using var ms = new MemoryStream();
    using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var (name, content) in entries)
        {
            var e = archive.CreateEntry(name);
            using var s = e.Open();
            s.Write(content, 0, content.Length);
        }
    }
    return ms.ToArray();
}

static string Sha256Hex(byte[] data) =>
    Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

try
{
    if (args is ["--pack-fixture", var draft, var directory])
    {
        await WorkshopPackChecks.VerifyFixtureAsync(testRoot, draft, directory);
        return 0;
    }
    if (args is ["--pack-upgrade-fixture", var oldDraft, var oldDir, var newDraft, var newDir])
    {
        await WorkshopPackChecks.VerifyFixtureAsync(testRoot, oldDraft, oldDir, newDraft, newDir);
        return 0;
    }
    if (args is ["--pack-profile-fixture", var profileDraft, var profileDir])
    {
        await WorkshopPackChecks.VerifyProfilesAsync(testRoot, profileDraft, profileDir);
        return 0;
    }
    if (args is ["--pack-parse"])
    {
        WorkshopPackChecks.Run();
        return 0;
    }
    if (args is ["--pack-deployment"])
    {
        await PackDeploymentChecks.RunAsync(testRoot);
        Console.WriteLine("PASS  Workshop pack selection and deployment");
        return 0;
    }
    if (args is ["--packs"] || args.Length == 0)
    {
        WorkshopPackChecks.Run();
        await WorkshopActivationChecks.RunAsync();
        await UrsaActivatorChecks.RunAsync();
        await PackDeploymentChecks.RunAsync(testRoot);
        Console.WriteLine("PASS  Workshop packs, deployment and activation");
        if (args is ["--packs"]) return 0;
    }
    if (args.Length == 0 || args is ["--zip-layout"])
    {
        ZipLayoutChecks.Run(testRoot, Check);
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--file-preview"])
    {
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
        {
            items = new[] { new { id = "community.preview", kind = "mod", packageMode = "mod-package",
                version = "1.0", installLayout = "mods-dir", package = new { url = "workshop/preview.zip",
                    sha256 = new string('a', 64), sizeBytes = 100 } } }
        })).Items.Single();
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "preview-build")).FullName;
        var build = new ModTargetBuild("test/preview", "v1", "default", root);
        byte[] data = CreateZipBytes(("mods/demo.dll", [1]), ("mods/settings.ini", [2]), ("proxy/skipped.dll", [3]));
        int downloads = 0;
        using var client = new HttpClient(new MockZipHandler(() => { downloads++; return data; }));
        LauncherWorkshopStore.ModFilePreview Preview(string? digest = null, CancellationToken token = default) =>
            LauncherWorkshopStore.PreviewModFilesAsync(item with
            {
                PackageSha256 = digest ?? Sha256Hex(data), SizeBytes = data.Length
            }, [build], "en", token, client).GetAwaiter().GetResult().Single();
        Check("File preview respects cancellation before downloading", () =>
        {
            try { Preview(token: new CancellationToken(true)); throw new Exception("ignored cancellation"); }
            catch (OperationCanceledException) { Assert(downloads == 0, "unexpected download"); }
        });
        Check("File preview reports additions without creating a target folder", () =>
        {
            var p = Preview();
            Assert(p.Added is ["mods/demo.dll", "mods/settings.ini"] && p.Existing.Length == 0, "incorrect plan");
            Assert(!Directory.EnumerateFileSystemEntries(root).Any(), "preview wrote to the build");
        });
        Check("File preview distinguishes collisions and reuses a verified download", () =>
        {
            Directory.CreateDirectory(Path.Combine(root, "mods"));
            string ini = Path.Combine(root, "mods", "settings.ini");
            File.WriteAllText(ini, "personal");
            var p = Preview();
            Assert(p.Added is ["mods/demo.dll"] && p.Existing is ["mods/settings.ini"], "missed existing file");
            Assert(downloads == 1 && File.ReadAllText(ini) == "personal", "redownload or write");
        });
        Check("File preview follows the loader, proxy and app-data mappings", () =>
        {
            LauncherWorkshopStore.ModFilePreview Map(string layout) =>
                LauncherWorkshopStore.PreviewModFilesAsync(item with
                {
                    PackageSha256 = Sha256Hex(data), SizeBytes = data.Length, InstallLayout = layout
                }, [build], "en", default, client).GetAwaiter().GetResult().Single();
            Directory.CreateDirectory(Path.Combine(root, "DLL_Loader"));
            Assert(Map("auto-larp").Added is ["DLL_Loader/dlls/demo.dll", "DLL_Loader/dlls/settings.ini"], "loader");
            Assert(Map("proxy-root").Added is ["skipped.dll"], "proxy");
            var local = Map("appdata-mods");
            Assert(local.Added is ["demo.dll", "settings.ini"] && !Directory.Exists(local.Root), "app-data");
            Assert(downloads == 1, "preview downloaded the same payload more than once");
        });
        Check("File preview follows the VISE prefix without extracting scripts", () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "bin", "vise")).FullName;
            File.WriteAllText(Path.Combine(dir, "vise_core.dll"), "test");
            data = CreateZipBytes(("plugins/test.asi", [5]), ("scripts/readme.luau", [6]));
            var plan = LauncherWorkshopStore.PreviewModFilesAsync(item with
            {
                PackageSha256 = Sha256Hex(data), SizeBytes = data.Length, InstallLayout = "vise-plugins"
            }, [build], "en", default, client).GetAwaiter().GetResult().Single();
            Assert(plan.Added is ["bin/vise/plugins/test.asi", "bin/vise/scripts/readme.luau"], "VISE prefix");
            Assert(!Directory.EnumerateDirectories(dir).Any(), "extracted during preview");
        });
        Check("File preview rejects mismatched packages and escaping paths", () =>
        {
            try { Preview(new string('b', 64)); throw new Exception("ignored hash"); }
            catch (InvalidDataException) { }
            data = CreateZipBytes(("mods/../../escape.dll", [4]));
            try { Preview(); throw new Exception("unsafe entry"); }
            catch (InvalidDataException) { }
            Assert(!File.Exists(Path.Combine(testRoot, "escape.dll")), "extracted an unsafe entry");
        });
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args is ["--pandamart-v8", var archivePath])
    {
        Check("PandaMart v8 original archive, legacy layout and player settings", () =>
        {
            var target = new ModTargetBuild("skuza-oss/vodka", "0.9.2.1", "universal",
                Directory.CreateDirectory(Path.Combine(testRoot, "vodka")).FullName);
            string At(string rel) => Path.Combine(target.Directory, rel);
            var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "panda.json"));
            var bytes = File.ReadAllBytes(archivePath);
            Assert(Sha256Hex(bytes) == LauncherWorkshopCatalogParser.PandaMartV8Hash, "use the original PandaMart-v8.zip");
            using var http = new HttpClient(new MockZipHandler(() => bytes));
            var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
            {
                items = new[] { new { kind = "mod", id = "PandaMart", version = "8", packageMode = "mod-package",
                    installLayout = "mods-dir", targetRepos = new[] { target.Repo }, minLauncherVersion = "1.0.3",
                    package = new { url = "workshop/mods/PandaMart/PandaMart-v8.zip", sha256 = Sha256Hex(bytes), sizeBytes = bytes.Length } } }
            })).Items.Single() with { MinLauncherVersion = "" };
            Assert(item.InstallLayout == "vise-plugins" && item.EffectiveDependencies is ["community.vise"], "catalog layout");
            ModBatchOperationResult Apply(WorkshopItem package, WorkshopModUpdate? update = null) =>
                LauncherWorkshopStore.SyncModAcrossReposAsync(package, [target], [], null, default, registry, http,
                    _ => null, update: update).GetAwaiter().GetResult();
            var legacy = Apply(item with { InstallLayout = "mods-dir" });
            Assert(legacy.Ok && File.Exists(At("mods/plugins/phonemod.asi")), "reproduce old layout: " + legacy.Summary);
            var old = registry.Load().Single();
            Assert(LauncherWorkshopStore.FindModUpdates([item], [old], [target]).Count == 0, "missing VISE");
            Directory.CreateDirectory(At("bin/vise/plugins"));
            File.WriteAllText(At("bin/vise/vise_core.dll"), "test");
            Assert(LauncherWorkshopStore.SetModEnabled(old, false, registry, _ => null).Ok, "disable legacy installation");
            old = registry.Load().Single();
            var update = LauncherWorkshopStore.FindModUpdates([item], [old], [target]).Single();
            Assert(LauncherWorkshopStore.InspectModInstalls(item, [old]).HasUpdate, "show correction");
            Assert(!LauncherWorkshopStore.IsPandaMartLayoutFix(old, item with { PackageSha256 = new string('0', 64) }), "reject repack");
            File.WriteAllText(At("mods/plugins/pandamart.ini"), "custom=42");
            Directory.CreateDirectory(At("mods/phonemod-saves"));
            File.WriteAllText(At("mods/phonemod-saves/test"), "save");
            var ini = At("bin/vise/plugins/pandamart.ini");
            File.WriteAllText(ini, "foreign");
            Assert(!Apply(item, update).Ok && File.ReadAllText(ini) == "foreign" &&
                registry.Load().Single().InstallLayout == "mods-dir", "must not overwrite an occupied destination");
            File.Delete(ini);
            var result = Apply(item, update);
            Assert(result.Ok, "correct layout: " + result.Summary + string.Join(" ", result.Details));
            var current = registry.Load().Single();
            Assert(!current.Enabled && current.Files.Count == 274 && current.DisabledFiles.Count == 1 &&
                current.Files.All(f => f.StartsWith("bin/vise/plugins/")) &&
                current.Dependencies is ["community.vise"], "disabled payload and dependency");
            Assert(File.ReadAllText(ini) == "custom=42" && File.ReadAllText(At("mods/phonemod-saves/test")) == "save" &&
                current.PlayerConfigs is ["bin/vise/plugins/pandamart.ini"], "preserve personal files");
            Assert(LauncherWorkshopStore.GetModHealth(current, verifyHashes: true) == ModHealth.Ready &&
                !old.DisabledFiles.Any(f => File.Exists(At(f))) &&
                LauncherWorkshopStore.FindModUpdates([item], [current], [target]).Count == 0, "verified and idempotent");
        });
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--inventory-records", var originalData, var recoveryOutput])
    {
        Check("Verified inventory candidates", () => InventoryChecks.Preview(testRoot, originalData, recoveryOutput));
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--inventory-preview", var inventorySource])
    {
        Check("Isolated mod inventory preview", () => InventoryChecks.Preview(testRoot, inventorySource));
        return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--companions"])
    {
        Check("Companion plugin parsing, resolution, deduplication, uninstall protection and safe replace",
            () => CompanionPluginChecks.Run(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--custom-target"])
    {
        Check("Manual custom EXE target discovery and mod lifecycle", () => CustomModTargetChecks.Run(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-sync"])
    {
        Check("Mod sync preview, protection, repair and cache", () => ModSyncChecks.Run(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--inventory"])
    {
        Check("Mod inventory bridge conflict, repair and stale file checks", () =>
        {
            using var stop = new CancellationTokenSource();
            var work = new Queue<Action>();
            int changes = 0;
            string dir = Directory.CreateDirectory(Path.Combine(testRoot, "query")).FullName;
            var build = new ModTargetBuild("repo", "v1", "b1", dir);
            var record = new WorkshopInstalledRecord
            {
                Id = "sample", Kind = "mod", TargetRepo = "repo", TargetVersion = "v1",
                TargetBuildId = "b1", InstalledPath = dir, Files = ["sample.asi"], Enabled = true
            };
            var query = new ModStatusQuery(() => [build, build with { Version = "v2" }],
                () => [record], work.Enqueue, stop.Token, () => changes++);
            LauncherVI.Plugins.ModBridgeSnapshot Read(string version = "v1") =>
                query.Read("sample", "repo", version, false, false, _ => null);
            Assert(Read("") is { HealthStatus: "conflict", CanRepair: false }, "ambiguous");
            Assert(Read() is { HealthStatus: "missing", CanRepair: true }, "missing entry");
            foreach (bool repair in new[] { true, false })
            {
                using var ended = new CancellationTokenSource();
                using var caller = new CancellationTokenSource();
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var done = new ManualResetEventSlim();
                int count = 0;
                var blocked = new ModStatusQuery(() => [build], () =>
                {
                    if (Interlocked.Increment(ref count) == 1)
                    {
                        entered.Set();
                        release.Wait(TimeSpan.FromSeconds(10));
                        done.Set();
                    }
                    return [record];
                }, work.Enqueue, ended.Token, () => changes++);
                Task Status() => blocked.ReadAsync("sample", () => ("repo", "v1", false, false, 1), (_, _) => null, caller.Token);
                Task Repair() => blocked.RepairTargetAsync("sample", () => ("repo", "v1", false), caller.Token);
                var pendingRead = repair ? Repair() : Status();
                try
                {
                    Assert(entered.Wait(TimeSpan.FromSeconds(3)), "inventory entered");
                    (repair ? Status() : Repair()).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                    if (repair) ended.Cancel(); else caller.Cancel();
                    try
                    {
                        pendingRead.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                        throw new Exception("blocked query escaped cancellation");
                    }
                    catch (OperationCanceledException) { Assert(!done.IsSet, "caller released before inventory"); }
                }
                finally { release.Set(); done.Wait(TimeSpan.FromSeconds(3)); }
            }
            int generation = 0;
            var changedTarget = query.ReadAsync("sample", () => ("repo", "v1", false, false, ++generation),
                (_, _) => null, default).GetAwaiter().GetResult();
            Assert(changedTarget is { Busy: true, HealthStatus: "conflict" }, "late process snapshot discarded");
            var expected = Read();
            var target = query.RepairTargetAsync("sample", () => ("repo", "v1", false), stop.Token)
                .GetAwaiter().GetResult();
            Assert(ModStatusQuery.SameRepairTarget(expected, target), "stable target");
            foreach (var scenario in new[] { "reject", "changed", "service", "cancel", "ok" })
            {
                int repairs = 0, notifications = 0;
                using var caller = new CancellationTokenSource();
                var repairQuery = new ModStatusQuery(() => [build], () => [record], work.Enqueue, stop.Token, () => notifications++);
                bool replaced = false;
                var result = repairQuery.RepairAsync("sample", () => ("repo", "v1", false),
                    () => replaced ? null : (_, _) => { repairs++; return Task.FromResult((true, "done")); },
                    _ =>
                    {
                        if (scenario == "changed") record.Version = "changed";
                        if (scenario == "service") replaced = true;
                        if (scenario == "cancel") caller.Cancel();
                        return Task.FromResult(scenario != "reject");
                    }, new(false, "stale"), new(false, "cancel"), new(false, "missing"), caller.Token)
                    .GetAwaiter().GetResult();
                record.Version = expected.InstalledVersion;
                Assert(result.Message == (scenario switch { "ok" => "done", "reject" or "cancel" => "cancel", _ => "stale" })
                    && repairs == (scenario == "ok" ? 1 : 0) && notifications == repairs, "repair confirmation " + scenario);
            }
            record.Version = "changed";
            Assert(!ModStatusQuery.SameRepairTarget(expected, Read()), "different install version");
            int reads = 0;
            Assert(query.RepairTargetAsync("sample", () => ("repo", ++reads == 1 ? "v1" : "v2", false),
                stop.Token).GetAwaiter().GetResult() is null, "selection changed");
            reads = 0;
            Assert(query.RepairTargetAsync("sample", () => ("repo", "v1", ++reads > 1),
                stop.Token).GetAwaiter().GetResult() is null, "busy during read");
            using var request = new CancellationTokenSource();
            var cancelling = new ModStatusQuery(() => [build], () => { request.Cancel(); return [record]; },
                work.Enqueue, stop.Token, () => changes++);
            try
            {
                cancelling.RepairTargetAsync("sample", () => ("repo", "v1", false), request.Token)
                    .GetAwaiter().GetResult();
                throw new Exception("cancelled read returned a target");
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            var failed = new ModStatusQuery(() => [build], () => throw new IOException(),
                work.Enqueue, stop.Token, () => changes++);
            Assert(failed.Read("sample", "repo", "v1", false, false, _ => null)
                is { Busy: true, HealthStatus: "conflict", CanRepair: false }, "unreadable");
            string file = Path.Combine(dir, "sample.asi");
            File.WriteAllText(file, "fixture");
            record.FileHashes["sample.asi"] = new string('a', 64);
            Assert(Read().HealthStatus == "ready", "pending");
            var stale = work.Dequeue();
            record.FileHashes["sample.asi"] = new string('b', 64);
            Read();
            work.Dequeue()();
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) stale();
            Assert(changes == 1 && Read().HealthStatus == "missing" && work.Count == 0, "late failure");
            record.FileHashes["sample.asi"] = new string('c', 64);
            Read();
            stop.Cancel();
            work.Dequeue()();
            Assert(changes == 1, "closed");
        });
        Check("Mod inventory ownership, recovery, repair and batch removal", () => InventoryChecks.Run(testRoot));
    }
    if (args.Length == 0 || args is ["--package-metadata"])
    {
        Check("Workshop listings remain visible but invalid remote packages never reach HTTP", () =>
        {
            var items = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
                {"items":[
                  {"id":"community.digest","kind":"mod","packageMode":"mod-package","title":{"en":"Digest test"},
                   "package":{"url":"workshop/mods/digest.zip"}},
                  {"id":"community.plugin","kind":"plugin","package":{"url":"extensions/demo.zip","sizeBytes":12}},
                  {"id":"community.vise-demo","kind":"mod","installLayout":"vise-plugins","packageMode":"mod-package",
                   "visePackage":{"url":"workshop/mods/extra.zip","sizeBytes":1,"sha256":"invalid"}}
                ]}
                """).Items;
            Assert(items.Count == 3 && items[0].LocalizedTitle("en") == "Digest test" &&
                items.All(i => !i.TryPackage(out _)), "invalid package hidden or installable");
            var mod = items[0];
            string root = Directory.CreateDirectory(Path.Combine(testRoot, "metadata")).FullName;
            var target = new ModTargetBuild("demo/meta", "1", "default", root, "game.exe");
            var registry = new LauncherWorkshopRegistry(Path.Combine(root, "ledger.json"));
            byte[] bytes = CreateZipBytes(("digest.dll", [5]));
            string digest = Sha256Hex(bytes);
            int requests = 0;
            using var http = new HttpClient(new MockZipHandler(() => { requests++; return bytes; }));
            ModBatchOperationResult Install(string? hash, long size) =>
                LauncherWorkshopStore.SyncModAcrossReposAsync(mod with { PackageSha256 = hash, SizeBytes = size },
                    [target], [], null, default, registry, http, _ => null, "en").GetAwaiter().GetResult();

            foreach (var invalid in new (string? Hash, long Size)[] {
                (null, bytes.Length), ("", bytes.Length), (digest[..63], bytes.Length), (new string('g', 64), bytes.Length),
                (digest, -1), (digest, 0), (digest, LauncherWorkshopStore.MaxPackageBytes + 1) })
            {
                var result = Install(invalid.Hash, invalid.Size);
                Assert(!result.Ok && result.FailedCount == 1 && result.Summary.Contains("SHA-256"),
                    "invalid batch metadata accepted or misreported");
            }
            foreach (var item in items)
            {
                var result = LauncherWorkshopStore.InstallOrUpdateExtensionAsync(item, null, null, default, registry,
                    Path.Combine(root, "plugins"), _ => root, http, _ => null, "en").GetAwaiter().GetResult();
                Assert(!result.Ok && result.Message.Contains("SHA-256"), "direct install accepted invalid metadata");
            }
            Assert(requests == 0 && !Directory.EnumerateFileSystemEntries(root).Any(), "invalid metadata caused IO");
            Assert((mod with { PackageSha256 = digest, SizeBytes = LauncherWorkshopStore.MaxPackageBytes })
                .TryPackage(out _), "exact package limit rejected");
            Assert(!Install(new string('0', 64), bytes.Length).Ok && !Install(digest, bytes.Length + 1).Ok &&
                !Install(digest, bytes.Length - 1).Ok && requests == 3 && registry.Load().Count == 0 &&
                !Directory.Exists(Path.Combine(root, "mods")), "wrong content deployed or reused");
            var installed = Install(digest.ToUpperInvariant(), bytes.Length);
            Assert(installed.Ok && requests == 4 && registry.Load().Single().Sha256 == digest, installed.Summary);
            Assert(!Install(digest, 0).Ok && requests == 4 && registry.Load().Single().Sha256 == digest,
                "cached package bypassed metadata validation");
        });
        Check("Supplemental workshop packages require valid metadata before any request", () =>
            LauncherWorkshopStore.CheckSupplementalMetadataAsync(testRoot, CreateZipBytes(("plugins/test.asi", [1])))
                .GetAwaiter().GetResult());
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--package-cache"])
    {
        Check("Workshop verified package cache", () => WorkshopCacheChecks.Run(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--dependencies"] or ["--vise"])
    {
        Check("VISE legacy extra ownership transfer", () => LegacyExtraChecks.Run(testRoot));
        Check("VISE dependency protection, approvals and rollback", () => WorkshopDependencyChecks.Run(testRoot));
        Check("VISE entry conflicts, local Luau and legacy dependencies", () => WorkshopAlphaReadinessChecks.Run(testRoot));
        if (args is ["--dependencies"]) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-menu"] or ["--mod-config-session"])
    {
        Check("Mod configuration session rechecks grouped installations before writing", () => ModConfigSessionChecks.Run(testRoot));
        if (args is ["--mod-config-session"]) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-menu"])
    {
        Check("Mod menu native configuration profiles, conflict detection and lifecycle", () => ModBindingChecks.Run(testRoot));
        Check("Mod menu keeps reviewed releases and packaged declarations visible on separate builds", () =>
        {
            const string id = "community.jf-pc-native-controls";
            const string dll = "mods/native_input.dll", declaration = "mods/" + id + ".vi-menu.json";
            const string config = "mods/native-input/native-input.ini";
            const string digest = "6a787a9edae77730aaa9171e72025d92412f0c1dc2e7607bcc5ae86bc786ecaa";
            WorkshopInstalledRecord Install(string version, string sha, string time, string? json = null)
            {
                var root = Path.Combine(testRoot, "mixed-menus", version);
                Directory.CreateDirectory(Path.Combine(root, "mods"));
                File.WriteAllText(Path.Combine(root, dll), "fixture");
                var record = new WorkshopInstalledRecord { Kind = "mod", Id = id, Version = version, Sha256 = sha,
                    InstalledAt = time, SourceType = "workshop", InstalledPath = root, Files = [dll] };
                if (json != null)
                {
                    File.WriteAllText(Path.Combine(root, declaration), json);
                    record.Files.Add(declaration);
                    record.FileHashes[declaration] = Sha256Hex(Encoding.UTF8.GetBytes(json));
                }
                return record;
            }

            var old = Install("1.3.1", "730fca105a4c375c8a686dbdb078503b06b57169cf756cc7c8b33de8dad95492", "03");
            var current = Install("1.7.0-rc.4", digest, "02", """
                {"schema":1,"fields":[{"key":"Language","type":"choice","choices":["auto","en"],
                 "default":"auto","label":{"en":"Language"},"binding":{"file":"mods/native-input.ini","format":"ini","key":"Language"}}]}
                """);
            var packaged = Install("fixture", new string('b', 64), "01", """
                {"schema":1,"fields":[{"key":"example","type":"toggle","default":true,"label":{"en":"Example"}}]}
                """);
            var other = Install("unknown", digest, "04");
            var rows = ModMenu.ResolveRows([old, current, packaged, other]);
            Assert(rows.Count == 3 && !rows.ContainsKey(other) && rows[packaged].Inputs.Single().Key == "example" &&
                rows[old].Inputs.Count() == 2 && rows[current].Inputs.Count() == 3, "another release hid a verified menu");
            var menu = rows[current];
            var path = Path.Combine(current.InstalledPath, config);
            menu.Read();
            Assert(menu.MissingConfig && !File.Exists(path), "first run must not create the mod's INI");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "Language=auto\nMenuKey=F21\nPhoneOnly=0\nUnrelated=keep");
            var values = menu.Read();
            Assert(!menu.MissingConfig && values["Language"].GetString() == "auto", "read JF runtime options");
            values["Language"] = JsonSerializer.SerializeToElement("zh-Hans");
            values["MenuKey"] = JsonSerializer.SerializeToElement("F24");
            values["PhoneOnly"] = JsonSerializer.SerializeToElement(true);
            menu.Save(values);
            Assert(File.ReadAllText(path) == "Language=zh-Hans\nMenuKey=F24\nPhoneOnly=1\nUnrelated=keep" &&
                !File.Exists(Path.Combine(current.InstalledPath, "mods/native-input.ini")) &&
                !File.Exists(Path.Combine(old.InstalledPath, config)), "JF wrote to a different build or the stale declared path");
            current.Sha256 = new string('f', 64);
            Assert(!ModMenu.ResolveRows([current, old]).ContainsKey(current), "unreviewed JF archive accepted");
        });
        Check("Mod menu follows each verified VISE install root", () =>
        {
            const string id = "demo.vise";
            const string binding = """
                {"schema":1,"fields":[{"key":"active","type":"toggle","label":{"en":"Active"},"default":false,
                 "binding":{"format":"ini","file":"plugins/demo.ini","key":"flag","trueValue":"on","falseValue":"off"}}]}
                """;
            byte[] zip = CreateZipBytes(("plugins/demo.asi", [1]), ("plugins/demo.ini", "flag=on"u8.ToArray()),
                ($"plugins/{id}.vi-menu.json", Encoding.UTF8.GetBytes(binding)));
            var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
            {
                items = new[] { new { id, kind = "mod", version = "1.0", packageMode = "mod-package",
                    installLayout = "vise-plugins", minLauncherVersion = "1.0.5",
                    visePackage = new { url = "workshop/mods/demo.vise/demo.zip", sha256 = Sha256Hex(zip), sizeBytes = zip.Length } } }
            })).Items.Single() with { MinLauncherVersion = "" };
            using var client = new HttpClient(new MockZipHandler(() => zip));
            var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-menu.json"));
            WorkshopInstalledRecord Install(string folder, string prefix)
            {
                string root = Path.Combine(testRoot, "vise-menu", folder);
                Directory.CreateDirectory(Path.Combine(root, prefix));
                File.WriteAllText(Path.Combine(root, prefix, "vise_core.dll"), "loader");
                var build = new ModTargetBuild("sample/" + folder, "1", "fixture", root, "game.exe");
                var op = LauncherWorkshopStore.SyncModAcrossReposAsync(item, [build], [], null, default, registry, client,
                    _ => null).GetAwaiter().GetResult();
                Assert(op.Ok, op.Summary);
                return registry.FindForTarget("mod", id, build.Repo, root)!;
            }

            var direct = Install("direct", "");
            var bin = Install("nested", "bin");
            var deep = Install("deep", "bin/vise");
            var records = new[] { direct, bin, deep };
            var rows = ModMenu.ResolveRows(records);
            Assert(rows.Count == 3, $"expected three VISE menus, got {rows.Count}");
            string decoy = Path.Combine(deep.InstalledPath, "plugins/demo.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(decoy)!);
            File.WriteAllText(decoy, "flag=on");
            var menu = rows[deep];
            var values = menu.Read();
            Assert(!menu.MissingConfig && values["active"].GetBoolean(), "did not read installed VISE config");
            values["active"] = JsonSerializer.SerializeToElement(false);
            menu.Save(values);
            foreach (var record in records)
            {
                string rel = record.Files.Single(f => f.EndsWith("demo.ini"));
                Assert(File.ReadAllText(Path.Combine(record.InstalledPath, rel)) == "flag=off" &&
                    ModMenu.ModifiedConfigs(record).Contains(rel), "missed VISE edit " + rel);
            }
            Assert(File.ReadAllText(decoy) == "flag=on", "edited unregistered root file");
            var next = Install("later", "bin/vise");
            Assert(File.ReadAllText(Path.Combine(next.InstalledPath, "bin/vise/plugins/demo.ini")) == "flag=off",
                "deployment did not restore VISE preference");

            const string ini = "bin/vise/plugins/demo.ini";
            string declarationPath = next.Files.Single(f => f.EndsWith(".vi-menu.json"));
            byte[] legacy = Encoding.UTF8.GetBytes(binding.Replace("plugins/demo.ini", ini));
            File.WriteAllBytes(Path.Combine(next.InstalledPath, declarationPath), legacy);
            next.FileHashes[declarationPath] = Sha256Hex(legacy);
            Assert(ModMenu.Resolve([next])?.Read()["active"].GetBoolean() == false, "lost build-relative binding");
            Assert(LauncherWorkshopStore.ViseMenuPrefix(deep.InstalledPath, declarationPath, [ini, "plugins/demo.ini"]) == null,
                "mixed build-relative and VISE-relative paths");
            Assert(LauncherWorkshopStore.ViseMenuPrefix(deep.InstalledPath, "plugins/demo.vise.vi-menu.json", [ini]) == null,
                "accepted menu from another root");
            deep.Files.Remove(ini);
            foreach (string wrong in new[] { "other/plugins/demo.ini", "bin/plugins/demo.ini", "plugins/demo.ini" })
            {
                deep.Files.Add(wrong);
                Assert(ModMenu.Resolve([deep]) == null, "cross-root binding " + wrong);
                deep.Files.Remove(wrong);
            }
            deep.Files.Add(ini);
            deep.InstallLayout = "mods-dir";
            Assert(ModMenu.Resolve([deep]) == null, "mapped non-VISE layout");
            deep.InstallLayout = "vise-plugins";
            File.WriteAllText(Path.Combine(deep.InstalledPath, "vise_core.dll"), "another loader");
            Assert(ModMenu.Resolve([deep]) == null, "mapped ambiguous VISE root");
            File.Delete(Path.Combine(bin.InstalledPath, "bin/vise_core.dll"));
            Assert(ModMenu.Resolve([bin]) == null, "mapped missing VISE root");
        });
        const string declaration = """
            {"schema":1,"fields":[
              {"key":"active","type":"toggle","label":{"en":"Active"},"default":true},
              {"key":"level","type":"slider","label":{"en":"Level"},"default":2,"min":-5,"max":8},
              {"key":"mode","type":"choice","label":{"en":"Mode"},"default":"low","choices":["low","high"]}
            ]}
            """;
        WorkshopInstalledRecord InstallMenu(string id, string build, string json = declaration)
        {
            string root = Path.Combine(testRoot, "menus", build);
            string file = $"mods/{id}.vi-menu.json";
            Directory.CreateDirectory(Path.Combine(root, "mods"));
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(Path.Combine(root, file), bytes);
            return new WorkshopInstalledRecord
            {
                Kind = "mod", Id = id, SourceType = "workshop", InstalledPath = root,
                TargetRepo = $"demo/{build}", TargetVersion = build, TargetBuildId = build,
                InstalledAt = $"2026-12-20T12:00:{build}Z", Files = [file], FileHashes = new() { [file] = Sha256Hex(bytes) },
            };
        }
        ModMenu ResolveMenu(params WorkshopInstalledRecord[] records) =>
            ModMenu.Resolve(records) ?? throw new InvalidDataException("Expected a verified menu.");
        Dictionary<string, JsonElement> Defaults(ModMenu menu) => menu.Inputs.ToDictionary(f => f.Key, f => f.Default);

        Check("Mod menu appearance and action examples save only preferences without invoking buttons", () =>
        {
            foreach (string id in new[] { "community.appearance", "community.actions" })
            {
                using var stream = System.Reflection.Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream(id + ".vi-menu.json") ?? throw new InvalidDataException(id);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var menu = ResolveMenu(InstallMenu(id, id, reader.ReadToEnd()));
                menu.Save(Defaults(menu));
                var saved = menu.Read();
                Assert(id == "community.actions"
                    ? saved.Count == 2 && !saved["enabled"].GetBoolean() && saved["volume"].GetInt32() == 40
                    : saved.Count == 6 && saved["toggleKey"].GetString() == "Space" && saved["fontSize"].GetDouble() == 24,
                    "unexpected preferences from " + id);
            }
        });
        Check("Mod menu key descriptions use localized labels and do not become preferences", () =>
        {
            const string binding = """
                {"schema":1,"fields":[{"key":"play","type":"hotkey","label":{"en":"Play"},"description":{"en":"Resume audio"},"default":"Space"}]}
                """;
            var menu = ResolveMenu(InstallMenu("demo.description", "desc", binding));
            Assert(menu.Fields.Single().Description?["en"] == "Resume audio" && Defaults(menu).Count == 1, "bad key hint");
            foreach (string json in new[] { binding.Replace("hotkey", "text"), binding.Replace("Resume audio", " ") })
                Assert(ModMenu.Resolve([InstallMenu("demo.description", "desc", json)]) == null, "invalid key description");
        });
        Check("Mod menu basic controls round-trip through the launcher", () =>
        {
            using var example = System.Reflection.Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("community.example.vi-menu.json") ?? throw new InvalidDataException("Missing example.");
            using var reader = new StreamReader(example, Encoding.UTF8);
            var menu = ResolveMenu(InstallMenu("community.example", "08", reader.ReadToEnd()));
            Assert(menu.Fields.Count(f => f.Type == "group") == 2 &&
                menu.Inputs.Select(f => f.Type).ToHashSet().SetEquals(
                    ["toggle", "slider", "choice", "number", "text", "color", "hotkey", "file", "folder"]),
                "example lacks controls");
            Assert(menu.Inputs.Concat(menu.Fields).All(f => new[] { "zh-CN", "zh-Hant", "en", "ja" }.All(f.Label.ContainsKey)),
                "missing example translation");
            menu.Save(Defaults(menu));
            var saved = menu.Read();
            Assert(saved.Count == 9 && saved["scale"].GetDouble() == 1.25 &&
                saved["tint"].GetString() == "#FF2478D4" && saved["art"].GetString() == "", "unexpected sample settings");
        });

        Check("Mod menu shares one settings file across repositories and builds, with separate IDs isolated", () =>
        {
            var first = InstallMenu("demo.shared", "01");
            var second = InstallMenu("Demo.Shared", "02", declaration.Replace("\"default\":2", "\"default\":5"));
            var menu = ResolveMenu(first, second);
            var values = Defaults(menu);
            Assert(menu.Id == "demo.shared" && values["level"].GetInt32() == 5, "latest verified declaration wins");
            Assert(menu.Read().Count == 0, "defaults were persisted without confirmation");
            values["level"] = JsonSerializer.SerializeToElement(-3);
            menu.Save(values);
            Assert(ResolveMenu(first).Read()["level"].GetInt32() == -3, "first build missed shared settings");
            var other = ResolveMenu(InstallMenu("demo.other", "03"));
            Assert(other.Read().Count == 0, "preferences leaked across IDs");
            other.Save(Defaults(other));
            Assert(ResolveMenu(second).Read()["level"].GetInt32() == -3, "second ID overwrote the first");
            Assert(Directory.GetFiles(Path.Combine(LauncherPaths.DataDir, "mod-menus"), "mod-demo.shared.json").Length == 1,
                "settings should be keyed by canonical Mod ID");
        });

        Check("Mod menu enforces typed defaults, slider bounds and allowed choices before writing", () =>
        {
            var menu = ResolveMenu(InstallMenu("demo.types", "04"));
            var values = Defaults(menu);
            Assert(values["active"].GetBoolean() && values["level"].GetInt32() == 2 &&
                values["mode"].GetString() == "low", "incorrect defaults");
            values["active"] = JsonSerializer.SerializeToElement(false);
            values["mode"] = JsonSerializer.SerializeToElement("high");
            foreach (int limit in new[] { -5, 8 })
            {
                values["level"] = JsonSerializer.SerializeToElement(limit);
                menu.Save(values);
                Assert(menu.Read()["level"].GetInt32() == limit, "inclusive bound rejected");
            }
            foreach (var (key, bad) in new (string, object)[] {
                ("level", 9), ("level", -6), ("level", 1.5), ("level", "1"), ("active", 1), ("mode", "auto")
            })
            {
                var invalid = Defaults(menu);
                invalid[key] = JsonSerializer.SerializeToElement(bad);
                try { menu.Save(invalid); throw new Exception($"accepted {key}={bad}"); }
                catch (InvalidDataException) { }
            }
            var saved = menu.Read();
            Assert(!saved["active"].GetBoolean() && saved["level"].GetInt32() == 8 &&
                saved["mode"].GetString() == "high", "failed save partially replaced earlier preferences");
        });

        Check("Mod menu reads legacy values without rewriting on cancel and preserves unrelated preferences on save", () =>
        {
            var menu = ResolveMenu(InstallMenu("demo.legacy", "05"));
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, "mod-menus")).FullName,
                "mod-demo.legacy.json");
            const string original = """{ "level": 999, "mode": "high", "old": { "value": 17 } }""";
            File.WriteAllText(path, original);
            var draft = menu.Read();
            Assert(!menu.Fields.Single(f => f.Key == "level").Accepts(draft["level"]), "stale value accepted");
            draft["mode"] = JsonSerializer.SerializeToElement("low");
            Assert(File.ReadAllText(path) == original && menu.Read()["mode"].GetString() == "high",
                "reading or abandoning edits changed settings");
            var confirmed = Defaults(menu);
            confirmed["extra"] = JsonSerializer.SerializeToElement(true);
            menu.Save(confirmed);
            var saved = menu.Read();
            Assert(saved["old"].GetProperty("value").GetInt32() == 17 && !saved.ContainsKey("extra"),
                "save removed old keys or added undeclared input");
        });

        Check("Mod menu requires one registered workshop file with a matching digest and owner", () =>
        {
            var record = InstallMenu("demo.trust", "06");
            string file = record.Files.Single();
            string hash = record.FileHashes[file];
            Assert(ModMenu.Resolve([]) is null, "empty inventory offered a menu");
            record.Files.Clear();
            Assert(ModMenu.Resolve([record]) is null, "loose file became a menu");
            record.Files.Add(file);
            record.SourceType = "local";
            Assert(ModMenu.Resolve([record]) is null, "local Mod offered workshop menu");
            record.SourceType = "workshop";
            record.FileHashes.Clear();
            Assert(ModMenu.Resolve([record]) is null, "unhashed menu");
            record.FileHashes[file] = hash;
            record.Files.Add("other/demo.trust.vi-menu.json");
            Assert(ModMenu.Resolve([record]) is null, "ambiguous menu");
            record.Files.RemoveAt(1);
            record.Id = "demo.another";
            Assert(ModMenu.Resolve([record]) is null, "foreign ID adopted menu");
            record.Id = "demo.trust";
            File.AppendAllText(Path.Combine(record.InstalledPath, file), " ");
            Assert(ModMenu.Resolve([record]) is null, "valid JSON with a changed digest");
        });

        Check("Mod menu rejects invalid schemas, unknown fields, commands and invalid defaults", () =>
        {
            foreach (var (original, replacement) in new[] {
                ("\"schema\":1,", ""), ("\"schema\":1", "\"schema\":2"),
                ("\"schema\":1", "\"schema\":1,\"command\":\"run\""),
                ("\"active\"", "\"active\",\"unknown\":true"), ("\"toggle\"", "\"command\""),
                ("\"level\"", "\"ACTIVE\""), ("\"level\"", "\"../level\""),
                ("\"default\":true", "\"default\":1"), ("\"default\":2", "\"default\":9"),
                ("\"min\":-5", "\"min\":8"), ("\"low\",\"high\"", "\"low\",\"low\""),
                ("\"default\":\"low\"", "\"default\":\"missing\"")
            })
            {
                string json = declaration.Replace(original, replacement);
                Assert(json != declaration && ModMenu.Resolve([InstallMenu("demo.bad", "07", json)]) is null,
                    $"accepted {original} → {replacement}");
            }
            foreach (string json in new[] { "{", """{"schema":1,"fields":[]}""", declaration + new string(' ', 32768) })
                Assert(ModMenu.Resolve([InstallMenu("demo.bad", "07", json)]) is null, "malformed, empty or oversized");
        });

        const string extended = """
            {"schema":1,"fields":[
              {"key":"bind","type":"hotkey","label":{"en":"Shortcut"},"default":"Ctrl+Shift+F12"},
              {"key":"audio","type":"group","label":{"en":"Audio"},"expanded":true,"fields":[
                {"key":"gain","type":"number","label":{"en":"Gain"},"default":0.1,"min":-3.5,"max":6.25,"step":0.25},
                {"key":"caption","type":"text","label":{"en":"Caption"},"default":"","maxLength":4},
                {"key":"tint","type":"color","label":{"en":"Tint"},"default":"#6699DD"},
                {"key":"playlist","type":"file","label":{"en":"Playlist"},"default":""},
                {"key":"library","type":"folder","label":{"en":"Library"},"default":""}
              ]},
              {"key":"more","type":"group","label":{"en":"More"},"fields":[
                {"key":"notes","type":"text","label":{"en":"Notes"},"default":""},
                {"key":"offset","type":"number","label":{"en":"Offset"},"default":0}
              ]}
            ]}
            """;
        Check("Mod menu keeps group layout but saves only flat input keys shared across builds", () =>
        {
            var first = InstallMenu("demo.grouped", "08", extended);
            var second = InstallMenu("demo.grouped", "09", extended);
            var menu = ResolveMenu(first, second);
            Assert(menu.Fields.Length == 3 && menu.Fields[1].Expanded && !menu.Fields[2].Expanded &&
                menu.Fields[1].Fields is { Length: 5 }, "group nesting or initial expansion changed");
            string[] keys = ["bind", "gain", "caption", "tint", "playlist", "library", "notes", "offset"];
            Assert(menu.Inputs.Select(f => f.Key).SequenceEqual(keys), "flattened inputs lost order or included a group");
            var values = Defaults(menu);
            values["gain"] = JsonSerializer.SerializeToElement(0.17); // Step controls increments, not allowed precision.
            values["caption"] = JsonSerializer.SerializeToElement("电台");
            values["tint"] = JsonSerializer.SerializeToElement("#806699DD");
            values["bind"] = JsonSerializer.SerializeToElement("Ctrl+Alt+Shift+0");
            values["playlist"] = JsonSerializer.SerializeToElement(@"D:\音乐 库\list.m3u");
            values["library"] = JsonSerializer.SerializeToElement(@"D:\音乐 库");
            menu.Save(values);
            var saved = ResolveMenu(first).Read();
            Assert(saved.Count == keys.Length && keys.All(k => saved[k].GetRawText() == values[k].GetRawText()),
                "group values were nested, dropped or converted");
            var draft = ResolveMenu(second).Read();
            draft["gain"] = JsonSerializer.SerializeToElement(1.1);
            draft["library"] = JsonSerializer.SerializeToElement(@"\\server\shared");
            try { menu.Save(draft); throw new Exception("invalid nested path saved"); }
            catch (InvalidDataException) { }
            Assert(ResolveMenu(second).Read()["gain"].GetDouble() == 0.17, "invalid group partially replaced preferences");
        });

        Check("Mod menu validates numbers, text, colors, hotkeys and local paths as typed player input", () =>
        {
            var fields = ResolveMenu(InstallMenu("demo.values", "10", extended)).Inputs.ToDictionary(f => f.Key);
            void Values(string key, bool allowed, params object[] samples)
            {
                foreach (object value in samples)
                    Assert(fields[key].Accepts(JsonSerializer.SerializeToElement(value)) == allowed,
                        $"{key} {(allowed ? "rejected" : "accepted")} {value}");
            }
            Assert(fields["offset"].Step == 1 && fields["notes"].MaxLength == 256, "implicit step or length changed");
            Values("gain", true, -3.5, 0.17, 6.25);
            Values("gain", false, -3.51, 6.26, "1", true);
            Values("caption", true, "", "1234");
            Values("caption", false, "12345", "A\nB", "A\0B", 3);
            Values("notes", true, new string('x', 256));
            Values("notes", false, new string('x', 257));
            Values("tint", true, "#00FF12", "#8033ccFF");
            Values("tint", false, "123456", "#ABC", "#GG0000", "#1234567", "#123456\n", 123456);
            Values("bind", true, "", "A", "9", "F1", "F12", "Shift+Z", "Alt+F7", "Ctrl+Alt+Shift+1");
            foreach (var key in new[] { "Space", "Enter", "Left", "Right", "Up", "Down", "Home", "End",
                         "PageUp", "PageDown", "Insert", "Delete", "NumPadAdd", "NumPadSubtract", "NumPadMultiply",
                         "NumPadDivide", "NumPadDecimal", "NumPadEnter" }.Concat(Enumerable.Range(0, 10).Select(i => $"NumPad{i}")))
                Values("bind", true, key, $"Ctrl+Alt+Shift+{key}");
            Values("bind", false, "Escape", "Tab", "Backspace", "NumPad", "NumPad10", "NumPad+", "Shift+left", "Ctrl+Enter+Space");
            Values("bind", false, "a", "f1", "F0", "F13", "Ctrl", "Ctrl+", "ctrl+A", "Alt+Ctrl+K",
                "Ctrl+Ctrl+A", "Ctrl+Shift+Alt+B", "Ctrl+ A", "Win+X", "A+B", "A\n", "Ａ");
            foreach (string key in new[] { "playlist", "library" })
            {
                Values(key, true, "", @"C:\媒体 文件\local", @"d:\List.m3u");
                Values(key, false, "relative.txt", @"C:relative", @"\relative", @"\\server\share\file",
                    @"\\?\C:\file", @"\\.\C:\file", @"C:\file:stream", @"C:\..\file", @"C:\bad*file",
                    @"C:\NUL.txt", "C:\\file\n", true);
            }
        });

        Check("Mod menu rejects duplicate properties, conflicting keys, unrelated attributes and unsafe defaults", () =>
        {
            foreach (var (original, replacement) in new[] {
                ("\"schema\":1", "\"schema\":2,\"schema\":1"),
                ("\"key\":\"gain\"", "\"key\":\"other\",\"key\":\"gain\""),
                ("\"en\":\"Gain\"", "\"en\":\"Other\",\"en\":\"Gain\""),
                ("\"gain\"", "\"BIND\""),
                ("\"offset\"", "\"GAIN\""),
                ("\"notes\"", "\"MORE\""),
                ("\"expanded\":true", "\"expanded\":1"),
                ("\"expanded\":true", "\"default\":false"),
                ("\"step\":0.25", "\"step\":0"),
                ("\"step\":0.25", "\"step\":200001"),
                ("\"step\":0.25", "\"choices\":[\"a\",\"b\"]"),
                ("\"min\":-3.5", "\"min\":-100001"),
                ("\"max\":6.25", "\"max\":100001"),
                ("\"default\":0.1", "\"default\":6.26"),
                ("\"maxLength\":4", "\"maxLength\":0"),
                ("\"maxLength\":4", "\"maxLength\":1025"),
                ("\"maxLength\":4", "\"expanded\":false"),
                ("\"maxLength\":4", "\"command\":\"run\""),
                ("#6699DD", "#GG99DD"),
                ("Ctrl+Shift+F12", "Shift+Ctrl+F12"),
                ("\"Playlist\"},\"default\":\"\"", "\"Playlist\"},\"default\":\"C:\\\\list\""),
                ("\"Library\"},\"default\":\"\"", "\"Library\"},\"default\":\"C:\\\\music\"")
            })
            {
                string json = extended.Replace(original, replacement);
                Assert(json != extended && ModMenu.Resolve([InstallMenu("demo.reject", "11", json)]) is null,
                    $"accepted {original} → {replacement}");
            }
        });

        Check("Mod menu counts groups separately while bounding fields, rows and global keys", () =>
        {
            string Group(string key, string children) =>
                $$"""{"key":"{{key}}","type":"group","label":{"en":"Group"},"fields":[{{children}}]}""";
            string Children(int count, int offset = 0) => string.Join(",", Enumerable.Range(offset, count).Select(i =>
                $$"""{"key":"toggle{{i}}","type":"toggle","label":{"en":"Show"},"default":false}"""));
            string Groups(int count, int width) => string.Join(",", Enumerable.Range(0, count).Select(i =>
                Group($"group{i}", Children(width, i * width))));
            ModMenu? Parse(string fields) => ModMenu.Resolve([InstallMenu("demo.size", "12",
                """{"schema":1,"fields":[""" + fields + "]}")]);

            // Police Ecology Optimize 1.57 has five groups with twenty inputs in total.
            var menu = Parse(Groups(5, 4)) ?? throw new InvalidDataException("grouped menu was hidden");
            var values = Defaults(menu);
            Assert(menu.Fields.Length == 5 && values.Count == 20, "groups consumed input slots");
            values["toggle19"] = JsonSerializer.SerializeToElement(true);
            menu.Save(values);
            Assert(menu.Read()["toggle19"].GetBoolean(), "last grouped field did not round-trip");
            Assert(Parse(Groups(12, 2))?.Inputs.Count() == 24, "12 groups and 24 fields");
            Assert(Parse(Groups(13, 1)) is null, "13 groups");
            Assert(Parse(Groups(5, 5)) is null, "25 fields across groups");
            Assert(Parse(Group("outer", Children(24)))?.Inputs.Count() == 24, "24 fields in one group");
            Assert(Parse(Group("outer", Children(25))) is null, "25 rows in one group");
            Assert(Parse(Group("outer", "")) is null && Parse(Group("outer", Group("inner", Children(1)))) is null,
                "empty or nested group");
            Assert(Parse(Groups(5, 4).Replace("toggle19", "GROUP0")) is null, "group and input share a key");
        });

        Check("Mod menu layout author example saves every default as a flat setting", () =>
        {
            using var example = System.Reflection.Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("WorkshopMenuLayoutExample") ?? throw new InvalidDataException("Missing layout example.");
            using var reader = new StreamReader(example, Encoding.UTF8);
            var record = InstallMenu("community.layout", "13", reader.ReadToEnd());
            var menu = ResolveMenu(record);
            var page = menu.Fields.Single(f => f.Type == "submenu");
            Assert(page.Fields!.Any(f => f.Type == "group") &&
                menu.Inputs.Select(f => f.Key).SequenceEqual(["showSpeed", "speedUnit", "scale", "offsetX", "offsetY"]),
                "missing example controls or incorrect input order");
            Assert(menu.Inputs.Single(f => f.Key == "scale").Layout is { Row: 1, Column: 1, Span: 2, MinHeight: 72 },
                "height-only layout should use the page's first row");
            var defaults = Defaults(menu);
            menu.Save(defaults);
            var saved = ResolveMenu(record).Read();
            Assert(saved.Count == defaults.Count && defaults.All(pair => saved.TryGetValue(pair.Key, out var value) &&
                JsonSerializer.Serialize(value) == JsonSerializer.Serialize(pair.Value)), "incorrect example settings");
        });

        const string layoutDeclaration = """
            {"schema":1,"fields":[
              {"key":"end","type":"toggle","label":{"en":"End"},"default":true,"layout":{"row":24,"minHeight":320}},
              {"key":"second","type":"toggle","label":{"en":"Second"},"default":true,"layout":{"column":2}},
              {"key":"page","type":"submenu","label":{"en":"Page"},"layout":{"row":2,"span":1,"minHeight":32},"fields":[
                {"key":"extra","type":"toggle","label":{"en":"Extra"},"default":false,"layout":{"row":2}},
                {"key":"options","type":"group","label":{"en":"Options"},"layout":{"row":1},"fields":[
                  {"key":"right","type":"toggle","label":{"en":"Right"},"default":true,"layout":{"row":1,"column":2}},
                  {"key":"left","type":"toggle","label":{"en":"Left"},"default":false,"layout":{"row":1,"span":1}}
                ]}
              ]},
              {"key":"plain","type":"toggle","label":{"en":"Plain"},"default":false}
            ]}
            """;

        Check("Mod menu sorts each grid independently and flattens inputs in display order", () =>
        {
            var menu = ResolveMenu(InstallMenu("demo.layout", "14", layoutDeclaration));
            Assert(menu.Fields.Select(f => f.Key).SequenceEqual(["page", "second", "plain", "end"]) &&
                menu.Fields[0].Layout is { Row: 2, Column: 1, Span: 1, MinHeight: 32 } &&
                menu.Fields[1].Layout is { Row: 2, Column: 2, Span: 1, MinHeight: 0 } &&
                menu.Fields[2].Layout is { Row: 4, Column: 1, Span: 2, MinHeight: 0 } &&
                menu.Fields[3].Layout is { Row: 24, Column: 1, Span: 2, MinHeight: 320 },
                "incorrect bounds, defaults or layout order");
            var page = menu.Fields[0].Fields!;
            Assert(page.Select(f => f.Key).SequenceEqual(["options", "extra"]) &&
                page[0].Fields!.Select(f => f.Key).SequenceEqual(["left", "right"]), "unsorted page or group");
            Assert(menu.Inputs.Select(f => f.Key).SequenceEqual(["left", "right", "extra", "second", "plain", "end"]),
                "expected depth-first input order without containers");
        });

        Check("Mod menu rejects malformed layouts, out-of-bounds cells and overlapping siblings", () =>
        {
            foreach (var layout in new[] {
                "null", "{}", "[]", "1", """{"unknown":1}""", """{"row":1,"row":2}""",
                """{"row":null}""", """{"row":"1"}""", """{"row":1.5}""", """{"row":0}""", """{"row":25}""",
                """{"column":0}""", """{"column":3}""", """{"span":0}""", """{"span":3}""",
                """{"column":2,"span":2}""", """{"minHeight":0}""", """{"minHeight":31}""", """{"minHeight":321}""",
                """{"row":1},"layout":{"row":1}""", """{"row":4,"column":2}""", """{"row":2,"span":1}"""
            })
            {
                string json = layoutDeclaration.Replace("""{"row":24,"minHeight":320}""", layout);
                Assert(json != layoutDeclaration && ModMenu.Resolve([InstallMenu("demo.badlayout", "15", json)]) is null,
                    $"accepted layout {layout}");
            }
            foreach (var (original, replacement) in new[] {
                ("""{"row":2}""", """{"row":1}"""),
                ("""{"row":1,"span":1}""", """{"row":1,"span":2}"""),
                ("""{"row":1,"column":2}""", """{"row":1,"column":2,"minHeight":null}""")
            })
            {
                string json = layoutDeclaration.Replace(original, replacement);
                Assert(json != layoutDeclaration && ModMenu.Resolve([InstallMenu("demo.badlayout", "15", json)]) is null,
                    $"accepted nested layout {replacement}");
            }
        });

        Check("Mod menu restricts submenus to the root and counts keys and fields across all levels", () =>
        {
            string Container(string type, string key, string members, string extra = "") =>
                $$"""{"type":"{{type}}","key":"{{key}}","label":{"en":"Section"},{{extra}}"fields":[{{members}}]}""";
            string Page(string members, string extra = "") => Container("submenu", "page", members, extra);
            string Toggles(int count) => string.Join(",", Enumerable.Range(0, count).Select(i =>
                $$"""{"key":"flag{{i}}","type":"toggle","label":{"en":"Flag"},"default":false}"""));
            ModMenu? Parse(string fields) => ModMenu.Resolve([InstallMenu("demo.pages", "16",
                """{"schema":1,"fields":[""" + fields + "]}")]);
            string options = Container("group", "options", Toggles(23));
            Assert(Parse(Page(options))?.Inputs.Count() == 23, "24 items including page, plus a group");
            Assert(Parse(Page(Container("group", "options", Toggles(24)))) is null, "25 items across three levels");
            Assert(Parse(Page(options) + "," + Toggles(1).Replace("flag0", "last")) is null, "25th item after a page");
            foreach (string invalid in new[] {
                Page(""), Page(Toggles(1), "\"expanded\":false,"), Page(Toggles(1), "\"default\":null,"),
                Page(Container("submenu", "nested", Toggles(1))), Container("group", "outer", Page(Toggles(1))),
                Page(Container("group", "options", Toggles(1).Replace("flag0", "PAGE"))),
                Toggles(1) + "," + Page(Container("group", "options", Toggles(1).Replace("flag0", "FLAG0")))
            })
                Assert(Parse(invalid) is null, $"accepted invalid submenu {invalid}");
        });

        const string conditionalMenu = """
            {"schema":1,"fields":[
              {"key":"style","type":"submenu","label":{"en":"Style"},"visibleWhen":{"key":"enabled","equals":true},"fields":[
                {"key":"fonts","type":"group","label":{"en":"Fonts"},"visibleWhen":{"key":"mode","equals":"custom"},"fields":[
                  {"key":"family","type":"font","label":{"en":"Family"},"default":""}
                ]},
                {"key":"accent","type":"color","label":{"en":"Accent"},"default":"#123456",
                 "palette":["#aBcDeF","#FFABCDEF"],"visibleWhen":{"equals":"custom","key":"mode"}}
              ]},
              {"key":"settings","type":"submenu","label":{"en":"Settings"},"fields":[
                {"key":"sources","type":"group","label":{"en":"Sources"},"fields":[
                  {"key":"enabled","type":"toggle","label":{"en":"Enabled"},"default":true},
                  {"key":"mode","type":"choice","label":{"en":"Mode"},"choices":["auto","custom"],"default":"custom"}
                ]}
              ]},
              {"key":"caption","type":"text","label":{"en":"Caption"},"default":"visible"},
              {"key":"master","type":"toggle","label":{"en":"Master"},"default":true},
              {"key":"fallback","type":"toggle","label":{"en":"Fallback"},"default":false,"visibleWhen":{"key":"enabled","equals":false}}
            ]}
            """;
        ModMenu? ResolveVariant(string original, string replacement)
        {
            string json = conditionalMenu.Replace(original, replacement);
            Assert(json != conditionalMenu, $"test did not change {original}");
            return ModMenu.Resolve([InstallMenu("demo.variant", "17", json)]);
        }

        Check("Mod menu resolves conditions across pages and retains hidden inputs as flat settings", () =>
        {
            var record = InstallMenu("demo.conditional", "18", conditionalMenu);
            var menu = ResolveMenu(record);
            var style = menu.Fields.Single(f => f.Key == "style");
            var fonts = style.Fields!.Single(f => f.Key == "fonts");
            var inputs = menu.Inputs.ToDictionary(f => f.Key);
            Assert(style.VisibleWhen is { Key: "enabled", EqualsValue.ValueKind: JsonValueKind.True } &&
                fonts.VisibleWhen is { Key: "mode" } condition && condition.EqualsValue.GetString() == "custom" &&
                inputs["accent"].VisibleWhen?.Key == "mode" && inputs["enabled"].VisibleWhen is null &&
                inputs["fallback"].VisibleWhen is { Key: "enabled", EqualsValue.ValueKind: JsonValueKind.False },
                "missing or incorrectly typed conditions");
            Assert(inputs["family"].Default.GetString() == "" && inputs["family"].Palette is null &&
                inputs["accent"].Palette!.SequenceEqual(["#aBcDeF", "#FFABCDEF"]), "font or palette defaults changed");
            var values = Defaults(menu);
            values["family"] = JsonSerializer.SerializeToElement("Uninstalled Font 7EA2");
            values["accent"] = JsonSerializer.SerializeToElement("#80112233");
            menu.Save(values);
            var draft = menu.Read();
            draft["enabled"] = JsonSerializer.SerializeToElement(false);
            draft["mode"] = JsonSerializer.SerializeToElement("auto");
            menu.Save(draft);
            var saved = ResolveMenu(record).Read();
            Assert(saved.Count == 7 && inputs.Keys.All(saved.ContainsKey) && !saved["enabled"].GetBoolean() &&
                saved["mode"].GetString() == "auto" && saved["family"].GetString() == "Uninstalled Font 7EA2" &&
                saved["accent"].GetString() == "#80112233", "hidden settings were lost, nested or constrained by palette");
            saved["family"] = JsonSerializer.SerializeToElement("");
            menu.Save(saved);
            Assert(menu.Read()["family"].GetString() == "", "failed to restore the Mod font");
        });

        Check("Mod menu applies the same font name rules to defaults and player values", () =>
        {
            var font = ResolveMenu(InstallMenu("demo.font", "19", conditionalMenu)).Inputs.Single(f => f.Key == "family");
            void FontName(object? value, bool allowed)
            {
                var element = JsonSerializer.SerializeToElement(value);
                Assert(font.Accepts(element) == allowed, $"unexpected font acceptance for {element.GetRawText()}");
                if (value is "") return; // The base declaration already resolved the empty default.
                var menu = ResolveVariant("\"default\":\"\"", "\"default\":" + element.GetRawText());
                Assert((menu != null) == allowed, $"unexpected font default acceptance for {element.GetRawText()}");
            }
            foreach (string name in new[] { "", "A", "未安装 字体", "Font.Name 2", new string('A', 98) + "🎵" })
                FontName(name, true);
            foreach (var value in new object?[] { null, 1, false, ".", "..", " ", "　", " F", "F ", "F　", "F\tX",
                         "F\u007fX", "F\0X", new string('A', 99) + "🎵" })
                FontName(value, false);
            foreach (char c in "\\/:*?\"<>|#") FontName($"F{c}X", false);
            Assert(ResolveVariant("\"type\":\"font\"", "\"type\":\"font\",\"maxLength\":10") is null,
                "font accepted a text-only attribute");
        });

        Check("Mod menu validates optional color palettes independently of the selected color", () =>
        {
            const string palette = """["#aBcDeF","#FFABCDEF"]""";
            string Colors(int count) => JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => $"#{i:X6}"));
            foreach (int count in new[] { 1, 16 })
                Assert(ResolveVariant(palette, Colors(count))?.Inputs.Single(f => f.Key == "accent").Palette?.Length == count,
                    $"rejected a {count}-color palette");
            foreach (string invalid in new[] {
                "null", "[]", "{}", "true", "\"#123456\"", "[null]", "[123456]", Colors(17),
                """["#12345Z"]""", """["#123"]""", """["123456"]""", """["#1234567"]""",
                """["#123456","#aBcDeF","#ABCDEF"]""", """["#8aABCDEF","#8Aabcdef"]"""
            })
                Assert(ResolveVariant(palette, invalid) is null, $"accepted palette {invalid}");
            Assert(ResolveVariant("\"type\":\"font\"", "\"type\":\"font\",\"palette\":" + palette) is null,
                "non-color control accepted a palette");
            Assert(ResolveVariant(palette, palette + ",\"palette\":" + palette) is null, "duplicate palette");
        });

        Check("Mod menu rejects ambiguous, conditional or invalid visibility sources", () =>
        {
            const string rule = """{"key":"enabled","equals":false}""";
            foreach (string invalid in new[] {
                "null", "[]", "true", "{}", """{"key":"enabled"}""", """{"equals":false}""",
                """{"key":"enabled","equals":false,"extra":1}""", """{"key":"enabled","key":"enabled","equals":false}""",
                """{"key":"enabled","equals":false,"equals":true}""", """{"key":"enabled","equals":null}""",
                """{"key":null,"equals":false}""", """{"key":"Enabled","equals":false}""",
                """{"key":"missing","equals":false}""", """{"key":"fallback","equals":false}""",
                """{"key":"enabled","equals":"false"}""", """{"key":"enabled","equals":0}""",
                """{"key":"mode","equals":false}""", """{"key":"mode","equals":"AUTO"}""",
                """{"key":"mode","equals":"missing"}""", """{"key":"sources","equals":false}""",
                """{"key":"caption","equals":"visible"}"""
            })
                Assert(ResolveVariant(rule, invalid) is null, $"accepted visibleWhen {invalid}");
            Assert(ResolveVariant(rule, rule + ",\"visibleWhen\":" + rule) is null, "duplicate visibleWhen");
            const string enabled = "\"key\":\"enabled\",\"type\":\"toggle\"";
            Assert(ResolveVariant(enabled, enabled + ",\"visibleWhen\":{\"key\":\"fallback\",\"equals\":true}") is null,
                "accepted circular toggle conditions");
            foreach (string key in new[] { "enabled", "mode", "sources", "settings" })
            {
                string property = $"\"key\":\"{key}\",\"type\"";
                Assert(ResolveVariant(property, $"\"key\":\"{key}\",\"visibleWhen\":{{\"key\":\"master\",\"equals\":true}},\"type\"") is null,
                    $"accepted conditional source or ancestor {key}");
            }
        });

        const string displayMenu = """
            {"schema":1,"fields":[
              {"key":"intro","type":"label","label":{"zh-CN":"说明","zh-Hant":"說明","en":"About","ja":"説明"}},
              {"key":"cover","type":"image","label":{"en":"Cover"},"source":"mods/art/cover.png"},
              {"key":"section","type":"group","label":{"en":"Section"},"fields":[
                {"key":"heading","type":"label","label":{"en":"Heading"},"style":"title","align":"center"},
                {"key":"avatar","type":"image","label":{"en":"Avatar"},"source":"art/avatar.JPG","shape":"circle","size":24,"align":"end"},
                {"key":"caption","type":"label","label":{"en":"Caption"},"style":"muted","align":"end"},
                {"key":"banner","type":"image","label":{"en":"Banner"},"source":"art/banner.JpEg","shape":"square","size":256,"align":"center"}
              ]},
              {"key":"show","type":"toggle","label":{"en":"Show"},"default":true}
            ]}
            """;

        Check("Mod menu keeps localized labels and image presentation out of preferences", () =>
        {
            var menu = ResolveMenu(InstallMenu("demo.display", "20", displayMenu));
            var intro = menu.Fields[0];
            Assert(intro is { Style: "body", Align: "start" } && intro.Label["zh-CN"] == "说明" &&
                intro.Label["zh-Hant"] == "說明" && intro.Label["en"] == "About" && intro.Label["ja"] == "説明",
                "localized label text or default style changed");
            Assert(menu.Fields[1] is { Source: "mods/art/cover.png", Shape: "rounded", Size: 96, Align: "start" },
                "wrong default image presentation");
            var section = menu.Fields[2].Fields!;
            Assert(section[0] is { Style: "title", Align: "center" } && section[1] is { Shape: "circle", Size: 24, Align: "end" } &&
                section[2] is { Style: "muted", Align: "end" } && section[3] is { Shape: "square", Size: 256, Align: "center" },
                "nested display options changed");
            Assert(menu.Inputs.Single().Key == "show", "display item exposed as an input");
            var draft = Defaults(menu);
            draft["intro"] = draft["cover"] = JsonSerializer.SerializeToElement("ignore");
            menu.Save(draft);
            Assert(menu.Read().Keys.Single() == "show", "display item persisted");
        });

        Check("Mod menu verifies registered image bytes and digest on each read", () =>
        {
            var record = InstallMenu("demo.image", "21", displayMenu);
            const string source = "mods/art/cover.png";
            var path = Path.Combine(record.InstalledPath, source);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            File.WriteAllBytes(path, png);
            byte[]? ReadCover()
            {
                var current = ResolveMenu(record);
                return current.ReadImage(current.Fields.Single(f => f.Key == "cover"));
            }
            record.FileHashes[source] = Sha256Hex(png);
            Assert(ReadCover() is null, "accepted an image missing from the file list");
            record.Files.Add(source);
            record.FileHashes.Remove(source);
            Assert(ReadCover() is null, "accepted an image without a digest");
            record.FileHashes[source] = Sha256Hex(png);
            var menu = ResolveMenu(record);
            var cover = menu.Fields.Single(f => f.Key == "cover");
            Assert(menu.ReadImage(cover)?.SequenceEqual(png) == true && menu.ReadImage(menu.Fields[0]) is null,
                "registered PNG not returned or label treated as an image");
            File.WriteAllBytes(path, [.. png, 0]);
            Assert(menu.ReadImage(cover) is null, "reused stale bytes or ignored a modified PNG");
            File.WriteAllBytes(path, png);
            record.FileHashes[source] = new string('0', 64);
            Assert(ReadCover() is null, "accepted a mismatched registered digest");
            byte[] wrongType = [0xff, 0xd8, 0xff, 0xd9];
            File.WriteAllBytes(path, wrongType);
            record.FileHashes[source] = Sha256Hex(wrongType);
            Assert(ReadCover() is null, "accepted a mismatched format despite a matching digest");
        });

        Check("Mod menu rejects unsafe image paths and malformed display attributes", () =>
        {
            ModMenu? Display(string original, string replacement)
            {
                string json = displayMenu.Replace(original, replacement);
                Assert(json != displayMenu, $"test did not change {original}");
                return ModMenu.Resolve([InstallMenu("demo.bad-display", "22", json)]);
            }
            const string source = "\"mods/art/cover.png\"";
            Assert(Display(source, JsonSerializer.Serialize(new string('a', 236) + ".PnG")) != null, "240-character source rejected");
            foreach (string invalid in new[] {
                "", "/cover.png", "C:/cover.png", @"mods\cover.png", "//server/share/cover.png", "mods//cover.png",
                "mods/../cover.png", "./cover.png", "art./cover.png", "art /cover.png", "art\n/cover.png",
                "art/cover.png ", "art/cover.gif", "art/cover.png.exe", new string('a', 237) + ".png"
            }.Concat(":*?\"<>|".Select(c => $"art/a{c}b.png")))
                Assert(Display(source, JsonSerializer.Serialize(invalid)) is null, $"accepted image source {invalid}");
            foreach (var (original, replacement) in new[] {
                (",\"source\":" + source, ""), (source, "null"), (source, source + ",\"source\":" + source),
                ("\"title\"", "\"heading\""), ("\"muted\"", "null"), ("\"center\"", "\"left\""),
                ("\"circle\"", "\"oval\""), ("\"square\"", "null"), ("\"size\":24", "\"size\":23"),
                ("\"size\":256", "\"size\":257"), ("\"size\":24", "\"size\":24.5"),
                ("\"type\":\"label\"", "\"type\":\"label\",\"default\":\"\""),
                ("\"type\":\"image\"", "\"type\":\"image\",\"default\":null"),
                ("\"type\":\"label\"", "\"type\":\"label\",\"size\":64"),
                ("\"type\":\"image\"", "\"type\":\"image\",\"style\":\"body\"")
            })
                Assert(Display(original, replacement) is null, $"accepted {original} → {replacement}");
        });

        ModMenu? ButtonMenu(string? script, string extra = "", string otherAction = """{"op":"reset","key":"level"}""")
        {
            string attributes = (script == null ? "" : ",\"script\":" + script) + extra;
            string json = """
                {"schema":1,"fields":[
                  {"key":"apply","type":"button","label":{"en":"Apply"},"layout":{"span":1},
                   "visibleWhen":{"key":"enabled","equals":true}ATTRIBUTES},
                  {"key":"enabled","type":"toggle","label":{"en":"Enabled"},"default":true},
                  {"key":"info","type":"label","label":{"en":"Info"}},
                  {"key":"details","type":"submenu","label":{"en":"Details"},"fields":[
                    {"key":"options","type":"group","label":{"en":"Options"},"fields":[
                      {"key":"mode","type":"choice","label":{"en":"Mode"},"choices":["auto","custom"],"default":"auto"},
                      {"key":"level","type":"slider","label":{"en":"Level"},"min":1,"max":8,"default":3},
                      {"key":"song","type":"file","label":{"en":"Song"},"default":""},
                      {"key":"folder","type":"folder","label":{"en":"Folder"},"default":""},
                      {"key":"other","type":"button","label":{"en":"Other"},"script":[OTHER_ACTION]}
                    ]}
                  ]}
                ]}
                """.Replace("OTHER_ACTION", otherAction).Replace("ATTRIBUTES", attributes);
            return ModMenu.Resolve([InstallMenu("demo.button", "23", json)]);
        }

        Check("Mod menu parses typed button scripts without executing or saving the buttons", () =>
        {
            const string script = """
                [{"op":"set","key":"enabled","value":false},{"op":"set","key":"mode","value":"custom"},
                 {"op":"set","key":"level","value":8},{"op":"reset","key":"song"},{"op":"reset","key":"folder"},
                 {"op":"reset","key":"level"},{"op":"reset","key":"mode"},{"op":"page","key":"details"}]
                """;
            var menu = ButtonMenu(script) ?? throw new InvalidDataException("valid eight-action script rejected");
            var button = menu.Fields.Single(f => f.Key == "apply");
            var actions = button.Script!;
            Assert(button.Layout.Span == 1 && button.VisibleWhen?.Key == "enabled" &&
                actions.Select(a => a.Op).SequenceEqual(["set", "set", "set", "reset", "reset", "reset", "reset", "page"]) &&
                actions.Select(a => a.Key).SequenceEqual(["enabled", "mode", "level", "song", "folder", "level", "mode", "details"]) &&
                !actions[0].Value.GetBoolean() && actions[1].Value.GetString() == "custom" && actions[2].Value.GetInt32() == 8,
                "button lost attributes, action order or typed values");
            Assert(menu.Read().Count == 0 && menu.Inputs.Select(f => f.Key).SequenceEqual(["enabled", "mode", "level", "song", "folder"]),
                "script ran on load or a button became an input");
            var values = Defaults(menu);
            values["apply"] = values["other"] = JsonSerializer.SerializeToElement(true);
            menu.Save(values);
            var saved = menu.Read();
            Assert(saved.Count == 5 && saved["enabled"].GetBoolean() && saved["mode"].GetString() == "auto" &&
                saved["level"].GetInt32() == 3, "button persisted or ran on save");
        });

        Check("Mod menu limits scripts to typed actions on exact input or page keys", () =>
        {
            const string reset = """{"op":"reset","key":"level"}""";
            const string page = """{"op":"page","key":"details"}""";
            const string link = """{"op":"openUrl","url":"https://example.org/"}""";
            string single = $"[{reset}]";
            Assert(ButtonMenu(single) != null, "single action rejected");
            Assert(ButtonMenu(single, otherAction: """{"op":"reset","key":"apply"}""") is null,
                "nested button targeted another button");
            Assert(ButtonMenu("""[{"op":"call","key":"other"}]""", otherAction: """{"op":"call","key":"apply"}""") is null,
                "accepted reciprocal button calls");
            Assert(ButtonMenu(single, ",\"default\":false") is null &&
                ButtonMenu(single, ",\"script\":" + single) is null, "button accepted a default or duplicate script");
            foreach (var script in new string?[] {
                null, "null", "[]", "{}", "[null]", reset, "[" + string.Join(",", Enumerable.Repeat(reset, 9)) + "]",
                $"[{page},{reset}]", $"[{link},{reset}]", $"[{page},{link}]", $"[{link},{page}]"
            })
                Assert(ButtonMenu(script) is null, $"accepted invalid script {script}");
            foreach (string action in new[] {
                """{"key":"level"}""", """{"op":"call","key":"other"}""", """{"op":"reset","key":"other"}""",
                """{"op":"reset","key":"apply"}""", """{"op":"reset","key":"info"}""", """{"op":"reset","key":"details"}""",
                """{"op":"reset","key":"missing"}""", """{"op":"reset","key":"Level"}""", """{"op":"reset","key":null}""",
                """{"op":"reset","key":"level","value":1}""", """{"op":"reset","op":"reset","key":"level"}""",
                """{"op":"reset","key":"level","key":"mode"}""", """{"op":"set","key":"level","value":5,"value":6}""",
                """{"op":"set","key":"level"}""", """{"op":"set","key":"level","value":9}""",
                """{"op":"set","key":"enabled","value":1}""", """{"op":"set","key":"mode","value":"CUSTOM"}""",
                """{"op":"set","key":"song","value":""}""", """{"op":"set","key":"folder","value":""}""",
                """{"op":"set","key":"enabled","value":true,"extra":1}""", """{"op":"page","key":"options"}""",
                """{"op":"page","key":"Details"}""", """{"op":"page","key":"mode"}""",
                """{"op":"page","key":"details","url":"https://example.org"}""",
                """{"op":"openUrl","url":"https://example.org","key":"details"}""",
                """{"op":"openUrl","url":null}""", """{"op":"openUrl","key":"details"}"""
            })
                Assert(ButtonMenu($"[{action}]") is null, $"accepted invalid action {action}");
        });

        Check("Mod menu only accepts literal HTTPS domain links as the last action", () =>
        {
            ModMenu? Link(string url) => ButtonMenu(JsonSerializer.Serialize(new object[] {
                new { op = "reset", key = "mode" }, new { op = "openUrl", url }
            }));
            const string prefix = "https://example.org/";
            string longest = prefix + new string('a', 1024 - prefix.Length);
            foreach (string url in new[] { prefix, "https://docs.example.org:443/help?q=1#setup", longest })
                Assert(Link(url)?.Fields[0].Script?[1] is { Op: "openUrl" } action && action.Url == url,
                    "valid literal URL rejected or changed");
            foreach (string url in new[] {
                "", longest + "a", "http://example.org", "file:///C:/readme", "//example.org", "https://localhost/",
                "https://intranet/", "https://127.0.0.1", "https://[::1]", "https://192.0.2.1/", "https://example.org:8443/",
                "https://user@example.org", "https://user:pass@example.org", "https://@example.org", @"https://example.org\a",
                prefix + "a b", prefix + "a\tb", prefix + "a\nb", prefix + "a\u0001b", prefix + "{mode}",
                prefix + "$mode", prefix + "%7Bmode%7D", prefix + "%25MODE%25"
            })
                Assert(Link(url) is null, $"accepted invalid link {url[..Math.Min(url.Length, 60)]}");
        });
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--installed-mods"])
    {
        (string Root, InstalledBuild Build) MakeFolder(string id, string version)
        {
            string directory = Path.Combine(testRoot, "installed-mods", id);
            string root = Directory.CreateDirectory(Path.Combine(directory, "mods")).FullName;
            return (root, new InstalledBuild
            {
                Repo = "gamingwithhomie/larp", Version = version, BuildId = id, Directory = directory,
            });
        }

        Check("Installed Mods discovers WorldSmith without a workshop ledger and scopes extras to their actual paths", () =>
        {
            var first = MakeFolder("first", "0.0.2");
            var other = MakeFolder("other", "0.0.2");
            var newer = MakeFolder("newer", "26.12.12");
            var manifest = new InstalledExtraManifest
            {
                Target = first.Build.Directory,
                Files = [new InstalledExtraFile { RelativePath = "mods/worldsmith.dll", SizeBytes = 4 }],
            };
            // RecordExtraManifest can place the same manifest on multiple builds of one version.
            first.Build.Extras = other.Build.Extras = new() { ["worldsmith"] = manifest };
            string original = Path.Combine(first.Root, "worldsmith.dll");
            string manual = Path.Combine(other.Root, "worldsmith.dll");
            string disabled = Path.Combine(newer.Root, "worldsmith.dll.disabled");
            foreach (string path in new[] { original, manual, disabled }) File.WriteAllText(path, "data");

            var items = LauncherLocalMods.DiscoverInstalled([first, other, newer, first], []);
            Assert(items.Count == 3, "same file name across builds must remain distinct, duplicate roots must not");
            var found = items.Single(i => i.Path == original);
            Assert(found.IsExtra && found.Enabled && found.Repo == first.Build.Repo && found.Version == "0.0.2",
                "repository extra missing from installed Mods");
            Assert(items.Any(i => i.Path == manual && !i.IsExtra && i.Enabled), "same-name manual DLL claimed by another build");
            Assert(items.Any(i => i.Path == disabled && !i.IsExtra && !i.Enabled && i.Version == newer.Build.Version),
                "disabled WorldSmith was omitted or attributed to the wrong version");
            File.Move(original, original + ".disabled");
            var off = LauncherLocalMods.DiscoverInstalled([first], []).Single();
            Assert(off.Path == original + ".disabled" && !off.Enabled && off.IsExtra, "disabled extra lost its source");
        });

        Check("Installed Mods suppresses tracked files from legacy, current and disabled records by full path", () =>
        {
            var source = MakeFolder("tracked", "v1");
            var other = MakeFolder("untracked", "v2");
            foreach (string file in new[] { "worldsmith.dll", "tools.asi", "first.dll.disabled", "second.asi.disabled" })
                File.WriteAllText(Path.Combine(source.Root, file), file);
            string independent = Path.Combine(other.Root, "worldsmith.dll");
            File.WriteAllText(independent, "independent");
            var legacy = new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "community.worldsmith", InstalledPath = source.Root,
                TargetRepo = source.Build.Repo, Files = ["worldsmith.dll"],
            };
            var current = new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "local.tools", SourceType = "local", TargetRepo = source.Build.Repo,
                InstalledPath = source.Build.Directory, Files = ["mods/tools.asi", @"mods\first.dll", "mods/second.asi"],
                DisabledFiles = ["mods/second.asi.disabled"],
            };
            var items = LauncherLocalMods.DiscoverInstalled([source, other], [legacy, current]);
            Assert(items.Count == 1 && items[0].Path == independent, "tracked aliases duplicated or another build was hidden");
            Assert(current.Enabled && current.DisabledFiles.SequenceEqual(["mods/second.asi.disabled"]),
                "discovery must not mutate the supplied ledger");
        });

        Check("Installed Mods shows loose DLL and ASI files, excluding archives and leaving files untouched", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(testRoot, "loose", "mods")).FullName;
            string missing = Path.Combine(testRoot, "not-installed", "mods");
            foreach (string file in new[] { "A.DLL", "b.asi", "c.ASI.disabled", "addon.zip", "notes.ini", "old.dll.bak" })
                File.WriteAllText(Path.Combine(root, file), file);
            string[] Inventory() => Directory.EnumerateFiles(testRoot, "*", SearchOption.AllDirectories)
                .OrderBy(p => p).Select(p => $"{p}|{Sha256Hex(File.ReadAllBytes(p))}").ToArray();
            var before = Inventory();
            var items = LauncherLocalMods.DiscoverInstalled([(missing, null), (root, null)], []);
            Assert(items.Count == 3 && items.All(i => !i.IsExtra) &&
                items.Any(i => i.Path == Path.Combine(root, "A.DLL") && i.Enabled) &&
                items.Any(i => i.Path == Path.Combine(root, "b.asi") && i.Enabled) &&
                items.Any(i => i.Path == Path.Combine(root, "c.ASI.disabled") && !i.Enabled),
                "incorrect local file classification");
            Assert(!Directory.Exists(missing) && before.SequenceEqual(Inventory()), "discovery changed files or created a ledger");
        });
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-publication"])
    {
        Check("Mod publication locks, staging, compensation and warnings",
            () => ModPublicationChecks.RunAsync(testRoot).GetAwaiter().GetResult());
        Check("Mod change lease order and acquisition failure", () => ModPublicationChecks.ChangeOrder(testRoot));
        Check("PandaMart same-version layout snapshot and restore", () => ModPublicationChecks.Layout(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-updates"] or ["--install-notifications"])
    {
        Check("Workshop installation preserves completion, separate receivers and native event cleanup",
            SettingsPane.CheckWorkshopInstallNotifications);
        if (args is ["--install-notifications"]) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-updates"] or ["--update-notifications"])
    {
        Check("Workshop check keeps observer failures out of results and closes subscriptions",
            () => WorkshopUpdateNotificationChecks.RunAsync().GetAwaiter().GetResult());
        if (args is ["--update-notifications"]) return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--mod-updates"])
    {
        Check("Mod rollback ownership, integrity and recovery", () => ModRollbackChecks.Run(testRoot));
        Check("Mod dependency scheduling and cancellation", () => ModRollbackChecks.ScheduleAsync().GetAwaiter().GetResult());
        Check("Mod version direction and source", () =>
        {
            var record = new WorkshopInstalledRecord { Kind = "mod" };
            foreach (var (from, to) in new[] { ("v6", "v10"), ("1.9", "1.10"), ("1.2.0-rc.2", "1.2"),
                ("2026.12.1.3", "2026.12.2"), ("1.0-beta2", "1.0-rc1") })
            {
                record.Version = from;
                Assert(LauncherWorkshopStore.HasModUpdate(record, to), $"{from} → {to}");
                record.Version = to;
                Assert(!LauncherWorkshopStore.HasModUpdate(record, from), $"downgrade {to} → {from}");
            }
            record.Version = "1.2";
            foreach (string to in new[] { "1.2", "V1.2.0.0", "1.2+repack", "latest", "", "release" })
                Assert(!LauncherWorkshopStore.HasModUpdate(record, to), "ambiguous " + to);
            record.SourceType = "local";
            Assert(!LauncherWorkshopStore.HasModUpdate(record, "2"), "local Mod update");
        });
        Check("Mod update selection, compatibility, ownership and stale records", () =>
        {
            var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "mod-updates.json"));
            var targets = new[] { "first", "second" }.Select(id =>
                new ModTargetBuild("demo/mod", "1", id, Directory.CreateDirectory(Path.Combine(testRoot, id)).FullName)).ToArray();
            byte[] zip = CreateZipBytes(("mods/sample.dll", "old"u8.ToArray()));
            using var http = new HttpClient(new MockZipHandler(() => zip));
            var mod = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
                {"items":[{"kind":"mod","id":"sample","version":"1.0","package":{"url":"workshop/mods/sample.zip"}}]}
                """).Items.Single() with { PackageSha256 = Sha256Hex(zip), SizeBytes = zip.Length };
            ModBatchOperationResult Apply(WorkshopItem item, IReadOnlyList<ModTargetBuild> builds, WorkshopModUpdate? update = null) =>
                LauncherWorkshopStore.SyncModAcrossReposAsync(item, builds, [], null, default, registry, http, _ => null,
                    update: update).GetAwaiter().GetResult();
            Assert(Apply(mod, targets).InstalledCount == 2, "install both builds");
            zip = CreateZipBytes(("mods/sample.dll", "new"u8.ToArray()));
            var next = mod with { Version = "1.1", PackageSha256 = Sha256Hex(zip), SizeBytes = zip.Length };
            var records = registry.Load();
            var updates = LauncherWorkshopStore.FindModUpdates([next, next], records, targets);
            Assert(updates.Count == 2 && updates.Select(u => u.Item.Id).Distinct().Count() == 1, "distinct mod and builds");
            Assert(LauncherWorkshopStore.FindModUpdates([next with { MinLauncherVersion = "999.0" },
                next with { Id = "unknown" }], records, targets).Count == 0, "incompatible or not installed");
            Assert(LauncherWorkshopStore.FindModUpdates([next with { TargetRepos = ["unsupported"] }], records, targets).Count == 0,
                "wrong repo");
            var update = updates.Single(u => u.Build == targets[0]);
            var secondUpdate = updates.Single(u => u.Build == targets[1]);
            Assert(WorkshopModUpdate.ModCount(updates) == 1 && WorkshopModUpdate.InScope(updates, records).Length == 2,
                "one mod must retain both installation choices");
            Assert(WorkshopModUpdate.InScope(updates, [secondUpdate.Installed, secondUpdate.Installed]).SequenceEqual([secondUpdate]),
                "a filtered update must not include another build or duplicate the same target");
            Assert(WorkshopModUpdate.InScope(updates, []).Length == 0, "empty selection must not default to all");
            var shared = update with { Item = next with { Id = "shared" } };
            var child = update with { Item = next with { Id = "child", Dependencies = ["shared"] } };
            var other = update with { Item = next with { Id = "other", Dependencies = ["shared"] } };
            var calls = new List<string>();
            var batch = LauncherWorkshopStore.RunModUpdatesAsync([child, other, shared, shared, secondUpdate], "dependency",
                (entry, index) =>
                {
                    calls.Add(entry.Item.Id);
                    return Task.FromResult((true, "ok"));
                }, default).GetAwaiter().GetResult();
            Assert(calls.SequenceEqual(["shared", "child", "other", "sample"]) && batch.All(r => r.Ok),
                "one prerequisite update before both consumers");
            calls.Clear();
            batch = LauncherWorkshopStore.RunModUpdatesAsync([child, other, shared, secondUpdate], "dependency",
                (entry, index) =>
                {
                    calls.Add(entry.Item.Id);
                    if (entry == shared) throw new IOException("modified");
                    return Task.FromResult((true, "ok"));
                }, default).GetAwaiter().GetResult();
            Assert(calls.SequenceEqual(["shared", "sample"]) && batch.Count(r => r.Ok) == 1 &&
                batch.Count(r => r.Message == "dependency") == 2, "continue independent updates after an error");
            using var stop = new CancellationTokenSource();
            batch = LauncherWorkshopStore.RunModUpdatesAsync([child, secondUpdate], "dependency",
                (entry, index) =>
                {
                    stop.Cancel();
                    return Task.FromResult((true, "ok"));
                }, stop.Token).GetAwaiter().GetResult();
            Assert(batch.Count == 1 && batch[0].Update == child, "unchecked prerequisite was scheduled or cancellation lost");
            string first = Path.Combine(targets[0].Directory, "mods", "sample.dll");
            string second = Path.Combine(targets[1].Directory, "mods", "sample.dll");
            File.WriteAllText(first, "custom");
            Assert(!Apply(next, [targets[0]], update).Ok && File.ReadAllText(first) == "custom", "protect edits");
            File.WriteAllText(first, "old");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    LauncherWorkshopStore.SyncModAcrossReposAsync(next, [targets[0]], [], null, cancelled.Token,
                        registry, http, _ => null, update: update).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Cancelled update completed.");
                }
                catch (OperationCanceledException) { }
                Assert(File.ReadAllText(first) == "old" && registry.Load().All(r => r.Version == "1.0"), "cancel changed files");
            }
            string outside = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
            string link = Path.Combine(targets[0].Directory, "redirect");
            string external = Path.Combine(outside, "old.dll");
            File.WriteAllText(external, "outside");
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Directory junctions do not require Developer Mode or elevated symbolic-link privileges.
                    var createLink = new System.Diagnostics.ProcessStartInfo("pwsh")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                            "New-Item -ItemType Junction -Path $env:MOD_TEST_LINK -Target $env:MOD_TEST_TARGET -ErrorAction Stop | Out-Null" },
                        Environment = { ["MOD_TEST_LINK"] = link, ["MOD_TEST_TARGET"] = outside },
                    };
                    using var helper = System.Diagnostics.Process.Start(createLink)!;
                    helper.WaitForExit();
                    Assert(helper.ExitCode == 0 && new DirectoryInfo(link).LinkTarget is not null, "junction setup");
                }
                else Directory.CreateSymbolicLink(link, outside);
                var record = update.Installed;
                record.Files.Add("redirect/old.dll");
                record.FileHashes["redirect/old.dll"] = Sha256Hex("outside"u8.ToArray());
                registry.Upsert(record);
                Assert(!Apply(next, [targets[0]], update).Ok && File.ReadAllText(external) == "outside"
                    && File.ReadAllText(first) == "old", "linked ledger path must block the update before backup");
                record.Files.Remove("redirect/old.dll");
                record.FileHashes.Remove("redirect/old.dll");
                registry.Upsert(record);
                Console.WriteLine("PASS  Reparse-point source retained");
            }
            finally
            {
                if (new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link);
            }
            batch = LauncherWorkshopStore.RunModUpdatesAsync([update], "dependency", (entry, index) =>
            {
                var applied = Apply(entry.Item, [entry.Build], entry);
                return Task.FromResult((applied.Ok, applied.Summary));
            }, default).GetAwaiter().GetResult();
            Assert(batch.Single().Ok, "install selected update");
            Assert(File.ReadAllText(first) == "new" && File.ReadAllText(second) == "old", "apply selected build only");
            Assert(!Apply(next, [targets[0]], update).Ok, "stale record");
            Assert(WorkshopModUpdate.InScope(updates, registry.Load()).SequenceEqual([secondUpdate]),
                "a refreshed ledger must drop the updated installation from the original selection");
            Assert(LauncherWorkshopStore.FindModUpdates([next], registry.Load(), targets).Single().Build == targets[1],
                "remaining update");
            File.Delete(second);
            Assert(LauncherWorkshopStore.FindModUpdates([next], registry.Load(), targets).Count == 0, "missing files");
        });
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args is ["--workshop-compatibility"])
    {
        Check("Workshop launcher and theme runtime requirements", MinimumChecks.Run);
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--preview-fixtures", var artwork])
    {
        Check("Workshop Windows image decoder", () => WorkshopPreviewChecks.CheckImagesAsync(artwork).GetAwaiter().GetResult());
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--theme-catalog"])
    {
        Check("2.0 theme catalog, tags, screenshot policy and legacy fallback",
            () => WorkshopPreviewChecks.CheckThemesAsync(testRoot).GetAwaiter().GetResult());
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--previews"])
    {
        Check("Workshop preview origins, first screenshot, theme merge and static formats",
            () => WorkshopPreviewChecks.RunAsync().GetAwaiter().GetResult());
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--compatibility-catalog", var signedManifest, var workshopCatalog])
    {
        Check("Workshop signed compatibility catalog", () => CompatibilityChecks.CheckCatalog(signedManifest, workshopCatalog));
        return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--compatibility"])
    {
        Check("Workshop signed compatibility, rollback and package boundaries",
            () => CompatibilityChecks.RunAsync(testRoot).GetAwaiter().GetResult());
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args is ["--kerosene", var oldKerosene, var newKerosene])
    {
        Check("Kerosene reviewed LARP archives, upgrade and settings", () =>
            UpstreamBundleChecks.VerifyKerosene(testRoot, oldKerosene, newKerosene));
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--upstream-bundles", var archives])
    {
        Check("VISE upstream archives", () => UpstreamBundleChecks.VerifyArchives(testRoot, archives));
        return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--vise"])
    {
        Check("VISE and standalone ViceHook exclusion", () => ViceHookConflictChecks.Run(testRoot));
        Check("VISE Native upstream packages", () => UpstreamNativeChecks.Run(testRoot));
        Check("VISE reviewed archive constraints", () => UpstreamBundleChecks.Run(testRoot));
    }
    if (args.Length == 0 || args is ["--package-routes"])
    {
        Check("Workshop and theme package routes", () => LauncherWorkshopStore.CheckPackageRoutesAsync(testRoot).GetAwaiter().GetResult());
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }
    if (args is ["--mod-conflicts"])
    {
        Check("Workshop DLL ownership and build isolation", () => WorkshopModConflictChecks.Run(testRoot));
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--xbox-trigger", var fixtures])
    {
        Check("Xbox trigger verified SDL replacement", () => XboxTriggerChecks.Run(testRoot, fixtures));
        return failed == 0 ? 0 : 1;
    }
    if (args is ["--leonidasub", var subtitleCatalog, var subtitlePackage])
    {
        Check("LeonidaSub workshop release pairing",
            () => LauncherWorkshopStore.CheckLeonidaRelease(subtitleCatalog, subtitlePackage));
        return failed == 0 ? 0 : 1;
    }
    if (args.Length == 0 || args is ["--leonidasub"])
    {
        Check("LeonidaSub subtitle download and validation", () => LeonidaSubChecks.Run(testRoot));
        if (args.Length != 0) return failed == 0 ? 0 : 1;
    }

    Check("AI Mod discovery only offers shallow, permitted mods directories in stable order", () =>
    {
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "old-launcher")).FullName;
        string Folder(string relative) => Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        var direct = Folder("mods");
        var last = Folder(@"z\mods");
        var first = Folder(@"A\MoDs");
        Folder(@"deep\nested\mods");
        Folder(@".git\mods");
        var blocked = Folder(@"excluded\mods");
        File.WriteAllBytes(Path.Combine(root, "ordinary.dll"), [1]);
        File.WriteAllBytes(Path.Combine(Folder("fake"), "mods"), [2]);
        var policy = new McpFilePolicy([], protectedTrees: [blocked]);
        var (folders, truncated) = LocalModMigration.FindModFolders(McpLocalPath.Parse(root), policy, default);
        Assert(!truncated && folders.Select(f => f.Value).SequenceEqual([direct, first, last], StringComparer.OrdinalIgnoreCase),
            "unexpected discovery order or scope");
        var self = LocalModMigration.FindModFolders(McpLocalPath.Parse(first), policy, default);
        Assert(!self.Truncated && self.Folders.Single().Value == first, "explicit mods directory lost");
        try
        {
            LocalModMigration.FindModFolders(McpLocalPath.Parse(blocked), policy, default);
            throw new InvalidOperationException("protected root accepted");
        }
        catch (InvalidDataException) { }
        try
        {
            LocalModMigration.FindModFolders(McpLocalPath.Parse(Path.Combine(root, "ordinary.dll")), policy, default);
            throw new InvalidOperationException("file root accepted");
        }
        catch (McpFileFault) { }
    });
    Check("AI Mod discovery bounds entries and candidates and honors cancellation", () =>
    {
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "many-builds")).FullName;
        var path = McpLocalPath.Parse(root);
        var policy = new McpFilePolicy([]);
        for (int i = 0; i < 33; i++)
            Directory.CreateDirectory(Path.Combine(root, $"build{i:D2}", "mods"));
        var result = LocalModMigration.FindModFolders(path, policy, default);
        Assert(result.Truncated && result.Folders.Length == 32 && result.Folders[^1].Parent == Path.Combine(root, "build31"),
            "candidate limit failed");
        try
        {
            LocalModMigration.FindModFolders(path, policy, new CancellationToken(true));
            throw new InvalidOperationException("cancellation ignored");
        }
        catch (OperationCanceledException) { }
        var crowded = Directory.CreateDirectory(Path.Combine(testRoot, "many-files")).FullName;
        for (int i = 0; i < 513; i++) File.WriteAllBytes(Path.Combine(crowded, $"{i}.dll"), []);
        var empty = LocalModMigration.FindModFolders(McpLocalPath.Parse(crowded), policy, default);
        Assert(empty.Truncated && empty.Folders.Length == 0, "entry limit failed");
    });
    Check("AI Mod migration previews layout and never overwrites or moves originals", () =>
    {
        var legacy = Path.Combine(testRoot, "import-source");
        var source = Directory.CreateDirectory(Path.Combine(legacy, "build", "mods")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(testRoot, "import-target")).FullName;
        var target = new ModTargetBuild("test/repo", "1", "abc", build);
        var ledger = Path.Combine(testRoot, "migration.json");
        var reg = new LauncherWorkshopRegistry(ledger);
        reg.Save([]);
        var policy = new McpFilePolicy([]);
        var input = Path.Combine(source, "a.dll");
        File.WriteAllBytes(input, [1, 2]);
        File.WriteAllBytes(Path.Combine(source, "b.zip"), CreateZipBytes(("mods/b.dll", [3]), ("mods/sub/file.ini", [4])));
        File.WriteAllBytes(Path.Combine(source, "c.zip"), CreateZipBytes(("mods/../escape.dll", [5])));
        File.WriteAllBytes(Path.Combine(source, "d.zip"), CreateZipBytes(("mods/a.dll", [7])));
        var selected = LocalModMigration.FindModFolders(McpLocalPath.Parse(legacy), policy, default).Folders.Single();
        LocalModScan Scan() => LocalModMigration.Scan(selected, target, policy, reg, default);
        var scan = Scan();
        Assert(scan.Items.Length == 4 && scan.Items[0].Status == "ready" && scan.Items[1].Status == "ready" &&
            scan.Items[2].Status != "ready", "unexpected preview " + string.Join(",",scan.Items.Select(i => i.Status)));
        Assert(!Directory.EnumerateFileSystemEntries(build).Any() && reg.Load().Count == 0, "preview wrote files");
        Assert(scan.Select("stale", ["m1"]).Length == 0 && scan.Select(scan.Id, ["m1", "m4"]).Length == 0 &&
            scan.Select(scan.Id, ["m1","m1"]).Length == 0, "invalid selection accepted");
        var outcome = LocalModMigration.Import(scan, scan.Id, ["m1", "m2"], policy, reg, default);
        Assert(outcome == "completed" && reg.Load().Count == 2, "import failed " + outcome);
        Assert(File.Exists(input) && File.Exists(Path.Combine(build,"mods","sub","file.ini")) &&
            File.Exists(ledger + ".pre-migration.bak"), "missing source, destination or backup");
        Assert(Scan().Items[0].Status == "already_registered" && Scan().Items[3].Status == "conflict", "missed existing file");
    });
    Check("AI Mod migration skips unsupported files before applying the preview limit", () =>
    {
        var source = Directory.CreateDirectory(Path.Combine(testRoot, "mixed-mod-source")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(testRoot, "mixed-mod-target")).FullName;
        var target = new ModTargetBuild("test/repo", "1", "abc", build);
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "mixed-mods.json"));
        var policy = new McpFilePolicy([]);
        File.WriteAllBytes(Path.Combine(source, "a00.dll.disabled"), [1]);
        for (int i = 1; i <= 32; i++)
            File.WriteAllBytes(Path.Combine(source, $"a{i:D2}.disabled"), [1]);
        File.WriteAllBytes(Path.Combine(source, "b.asi"), [2]);
        File.WriteAllBytes(Path.Combine(source, "z.dll"), [3]);
        File.WriteAllBytes(Path.Combine(source, "z.zip"), CreateZipBytes(("mods/other.dll", [4])));

        var scan = LocalModMigration.Scan(McpLocalPath.Parse(source), target, policy, reg, default);
        var files = scan.Items.Select(item => Path.GetFileName(item.File)).ToArray();
        Assert(files.SequenceEqual(["z.dll", "z.zip"]), "unexpected preview files: " + string.Join(", ", files));
        Assert(!scan.Truncated, "unsupported files counted toward the preview limit");
    });
    Check("AI Mod migration hides the filename of an explicitly scanned disabled file", () =>
    {
        var build = Directory.CreateDirectory(Path.Combine(testRoot, "disabled-mod-target")).FullName;
        var target = new ModTargetBuild("test/repo", "1", "abc", build);
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "disabled-mods.json"));
        var policy = new McpFilePolicy([]);
        var input = Path.Combine(testRoot, "explicit-mod.dll.disabled");
        File.WriteAllBytes(input, [1]);

        var scan = LocalModMigration.Scan(McpLocalPath.Parse(input), target, policy, reg, default);
        Assert(scan.Items.Length == 0, "single disabled file appeared in the preview");
    });
    Check("AI Mod migration rolls back the whole batch if a source changes", () =>
    {
        var source = Directory.CreateDirectory(Path.Combine(testRoot, "changed-source")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(testRoot, "changed-target")).FullName;
        var target = new ModTargetBuild("test/repo", "1", "abc", build);
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "changed.json"));
        var policy = new McpFilePolicy([]);
        File.WriteAllBytes(Path.Combine(source, "a.dll"), [1]);
        File.WriteAllBytes(Path.Combine(source, "b.dll"), [2]);
        var scan = LocalModMigration.Scan(McpLocalPath.Parse(source), target, policy, reg, default);
        File.WriteAllBytes(Path.Combine(source, "b.dll"), [3]);
        string outcome = LocalModMigration.Import(scan, scan.Id, ["m1", "m2"], policy, reg, default);
        Assert(outcome == "rolled_back" && !Directory.EnumerateFileSystemEntries(build).Any() && reg.Load().Count == 0,
            "rollback failed " + outcome);
    });
    Check("AI Mod migration protects changed destinations, disabled mods and damaged ledgers", () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(testRoot, "guard-source")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(testRoot, "guard-target")).FullName;
        var target = new ModTargetBuild("test/repo", "2", "xyz", build);
        var ledger = Path.Combine(testRoot, "guard.json");
        var reg = new LauncherWorkshopRegistry(ledger);
        var policy = new McpFilePolicy([]);
        var input = Path.Combine(folder, "guard.dll");
        File.WriteAllBytes(input, [8]);
        var dest = Path.Combine(build, "mods", "guard.dll");
        LocalModScan Scan() => LocalModMigration.Scan(McpLocalPath.Parse(input), target, policy, reg, default);
        var scan = Scan();
        Assert(scan.Items.Single().Status == "ready", "single file preview not ready");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest + ".disabled", [9]);
        Assert(Scan().Items.Single().Status == "conflict", "disabled file conflict was missed");
        string Run() => LocalModMigration.Import(scan, scan.Id, ["m1"], policy, reg, default);
        Assert(Run() == "rolled_back" && !File.Exists(dest) && !File.Exists(ledger), "disabled mod collision wrote files");
        File.Delete(dest + ".disabled");
        File.WriteAllBytes(dest, [11]);
        Assert(Run() == "rolled_back" && File.ReadAllBytes(dest)[0] == 11, "existing mod was replaced");
        File.Delete(dest);
        File.WriteAllText(ledger, "{");
        Assert(Run() == "rolled_back" && !File.Exists(dest) && File.ReadAllText(ledger) == "{", "bad registry replaced");
    });
    if (args.Contains("--ai-mod-migration")) return failed == 0 ? 0 : 1;

    Check("Danmaku widget is reserved only for built-in use", () =>
    {
        const string id = "com.launcher.danmaku";
        string plugins = Path.Combine(testRoot, "plugins");
        string keep = Path.Combine(Directory.CreateDirectory(Path.Combine(plugins, id)).FullName, "settings.json");
        File.WriteAllText(keep, "{}");
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "widget.json"));
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""{"items":[{"kind":"plugin","id":"sample"}]}""").Items.Single();
        int requests = 0;
        var bytes = CreateZipBytes(("plugin.json", """{"id":"COM.LAUNCHER.DANMAKU"}"""u8.ToArray()));
        using var http = new HttpClient(new MockZipHandler(() => { requests++; return bytes; }));
        WorkshopOperationResult Install(string key) => LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            item with { Id = key, PackageUrl = "extensions/demo.zip", PackageSha256 = Sha256Hex(bytes), SizeBytes = bytes.Length },
            null, null, default, registry, plugins, httpClientOverride: http).GetAwaiter().GetResult();
        Assert(!Install(id).Ok && requests == 0, "reserved id must stop before downloading");
        Assert(!Install("sample").Ok && requests == 1 && !Directory.Exists(Path.Combine(plugins, "sample")),
            "alias with reserved manifest must not install");
        Assert(!LauncherWorkshopStore.UninstallExtension("plugin", id, registry, plugins).Ok && File.Exists(keep),
            "uninstall cannot delete legacy settings");
        bytes = CreateZipBytes(("plugin.json", """{"id":"sample"}"""u8.ToArray()));
        Assert(Install("sample").Ok && LauncherWorkshopStore.UninstallExtension("plugin", "sample", registry, plugins).Ok,
            "ordinary plugins remain manageable");
    });
    if (args is ["--danmaku-widget"]) return failed == 0 ? 0 : 1;

    Check("IsAllowedPackageUrl resolves relative R2 keys and blocks untrusted hosts", () =>
    {
        Assert(LauncherWorkshopCatalogParser.IsAllowedPackageUrl("extensions/demo-1.0.0.zip", out var relUri), "relative key should pass");
        Assert(relUri!.AbsoluteUri == "https://dl.ramirinko.top/extensions/demo-1.0.0.zip", $"unexpected url {relUri}");
        Assert(LauncherWorkshopCatalogParser.IsAllowedPackageUrl("https://dl.ramirinko.top/extensions/a.zip", out _), "dl host should pass");
        Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("https://evil.example.com/a.zip", out _), "untrusted host must fail");
        Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("../escape.zip", out _), "traversal must fail");
        Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("http://dl.ramirinko.top/a.zip", out _), "http must fail");
    });

    Check("ParseExtensionsJson parses Mod v2 metadata (installLayout, proxyFiles, proxyMarker, configPath, backupNotice, dependencies, localized changelog)", () =>
    {
        const string json = """
        {
          "schemaVersion": 1,
          "updatedAt": "2026-12-11T00:00:00Z",
          "themeDownloads": { "vice-sunset": 42 },
          "items": [
            {
              "id": "community.worldsmith",
              "kind": "mod",
              "packageMode": "mod-package",
              "version": "2026.12.10.3",
              "author": "WorldSmith",
              "title": { "zh-CN": "WorldSmith 修改器", "zh-TW": "WorldSmith 修改器", "en": "WorldSmith Trainer", "ja": "WorldSmith トレーナー" },
              "description": { "zh-CN": "内置中文", "en": "Built-in CN" },
              "changelog": { "zh-CN": "同步 v2026.12.10.3", "en": "Synced v2026.12.10.3" },
              "targetRepos": ["gamingwithhomie/larp", "recklessfish/CNF-Larp"],
              "installLayout": "auto-larp",
              "proxyFiles": ["winmm.dll", "../evil.dll", "sub/bad.dll"],
              "proxyMarker": "worldsmith by worldsmithh",
              "configPath": "%LOCALAPPDATA%\\worldsmith",
              "backupNotice": { "zh-CN": "请先备份存档", "en": "Back up saves first" },
              "dependencies": ["community.core", "community.worldsmith", "community.core"],
              "package": { "url": "workshop/mods/community.worldsmith/2026.12.10.3/worldsmith-2026.12.10.3.zip", "sizeBytes": 16610562 },
              "downloads": 19,
              "featured": true
            }
          ]
        }
        """;
        var (items, themeDownloads, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson(json);
        Assert(items.Count == 1, $"expected 1 item, got {items.Count}");
        var item = items[0];
        Assert(item.PackageMode == "mod-package", "packageMode mismatch");
        Assert(item.InstallLayout == "auto-larp", $"installLayout mismatch: {item.InstallLayout}");
        Assert(item.EffectiveProxyFiles.Count == 1 && item.EffectiveProxyFiles[0] == "winmm.dll", "unsafe proxyFiles must be stripped");
        Assert(item.ProxyMarker == "worldsmith by worldsmithh", "proxyMarker mismatch");
        Assert(item.ConfigPath == "%LOCALAPPDATA%/worldsmith", $"configPath normalization failed: {item.ConfigPath}");
        Assert(item.BackupNotice, "backupNotice should be true");
        Assert(item.LocalizedBackupNotice("en", "fallback") == "Back up saves first", "localized backupNotice mismatch");
        Assert(item.LocalizedChangelog("en") == "Synced v2026.12.10.3", "localized changelog mismatch");
        Assert(item.EffectiveDependencies.Count == 1 && item.EffectiveDependencies[0] == "community.core", "self-dep and duplicates must be stripped");
        Assert(themeDownloads["vice-sunset"] == 42, "themeDownloads mismatch");
    });

    Check("Workshop theme refresh distinguishes damage from an empty store and recovers after repair", () =>
    {
        string root = Path.Combine(testRoot, "theme-refresh");
        string? previous = Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", root);
            var store = new LauncherThemePackStore();
            Assert(store.TryLoadInstalled(out var empty) && empty.Count == 0, "an empty store should be readable");
            string theme = Directory.CreateDirectory(Path.Combine(root, "demo")).FullName;
            string manifest = Path.Combine(theme, "theme.json");
            Assert(!store.TryLoadInstalled(out _), "missing manifest must not escape local refresh");
            File.WriteAllText(manifest, "{");
            Assert(!store.TryLoadInstalled(out _), "unreadable JSON must not escape local refresh");
            File.WriteAllText(manifest, """
                {"schemaVersion":1,"id":"demo","displayName":"Demo","gameVariant":"minecraft",
                 "loadingTextLayout":"VI","frameDurationMilliseconds":42,"gameLaunchLoopVideo":"loop.mp4","buttonSounds":[]}
                """);
            Assert(!store.TryLoadInstalled(out _), "missing resource must mark the store unreadable");
            File.WriteAllBytes(Path.Combine(theme, "loop.mp4"), [0, 0, 0, 24]);
            Assert(store.TryLoadInstalled(out var restored) && restored.Single().Id == "demo", "repair must allow retry");
            Directory.CreateDirectory(Path.Combine(root, "incomplete"));
            Assert(!store.TryLoadInstalled(out var partial) && partial.Count == 0, "never publish partial install state");
            Assert(File.Exists(manifest), "failed refresh must not delete installed themes");
        }
        finally { Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", previous); }
    });

    Check("MergeWithThemes combines extensions with R2 themes.json packs and attaches download counts", () =>
    {
        const string themesJson = """
        {
          "schemaVersion": 1,
          "packs": [
            {
              "id": "vice-sunset",
              "displayName": "Vice Sunset",
              "gameVariant": "vi",
              "version": "1.0.0",
              "sizeBytes": 1024,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "url": "theme-packs/vice-sunset/1.0.0/vice-sunset.vitheme",
              "description": { "zh-CN": "日落主题", "en": "Sunset theme" }
            }
          ]
        }
        """;
        var themeCatalog = LauncherThemeCatalog.Parse(themesJson, new Uri("https://dl.ramirinko.top/theme-packs/themes.json"));
        var merged = LauncherWorkshopCatalogParser.MergeWithThemes(
            [],
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["vice-sunset"] = 77 },
            themeCatalog);
        Assert(merged.Count == 1, $"expected 1 merged theme, got {merged.Count}");
        Assert(merged[0].Kind == "theme", "kind should be theme");
        Assert(merged[0].Downloads == 77, "theme downloads should attach");
        Assert(merged[0].ThemeEntry is not null, "ThemeEntry must be preserved");

        var previewPath = Path.Combine(testRoot, "cache", "workshop-themes.json");
        var original = Environment.GetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable);
        try
        {
            Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, null);
            LauncherWorkshopCatalogTransport.TryWriteCatalogCache(previewPath, themesJson);
            Assert(LauncherWorkshopCatalogTransport.ReadThemePreview(previewPath)?.Packs.Single().Id == "vice-sunset",
                "Verified public theme list survives a restart");
            Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, "https://example.invalid/custom.json");
            Assert(LauncherWorkshopCatalogTransport.ReadThemePreview(previewPath) is null, "No mixing of catalog origins");
            Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, null);
            File.WriteAllText(previewPath, "{");
            Assert(LauncherWorkshopCatalogTransport.ReadThemePreview(previewPath) is null, "Discard corrupt cache");
            File.WriteAllText(previewPath, themesJson.PadRight(LauncherThemeCatalog.MaxDocumentBytes + 1));
            Assert(LauncherWorkshopCatalogTransport.ReadThemePreview(previewPath) is null, "Discard oversized cache");
        }
        finally { Environment.SetEnvironmentVariable(LauncherThemeCatalog.CatalogUrlVariable, original); }
    });

    Check("Safe configPath resolution allows allowlisted tokens and rejects traversal/drive/UNC/bare roots", () =>
    {
        string fakeLocal = Path.Combine(testRoot, "localappdata");
        string fakeRoaming = Path.Combine(testRoot, "roaming");
        string fakeRepo = Path.Combine(testRoot, "repos", "larp");
        Directory.CreateDirectory(fakeLocal);
        Directory.CreateDirectory(fakeRoaming);
        Directory.CreateDirectory(fakeRepo);

        Assert(LauncherWorkshopCatalogParser.TryResolveSafeConfigPath("%LOCALAPPDATA%/worldsmith", fakeRepo, out string p1, fakeLocal, fakeRoaming),
            "%LOCALAPPDATA%/worldsmith should resolve");
        Assert(string.Equals(p1, Path.Combine(fakeLocal, "worldsmith"), StringComparison.OrdinalIgnoreCase), $"unexpected p1: {p1}");

        Assert(LauncherWorkshopCatalogParser.TryResolveSafeConfigPath("%APPDATA%\\trainer\\cfg", fakeRepo, out string p2, fakeLocal, fakeRoaming),
            "%APPDATA%\\trainer\\cfg should resolve");
        Assert(string.Equals(p2, Path.Combine(fakeRoaming, "trainer", "cfg"), StringComparison.OrdinalIgnoreCase), $"unexpected p2: {p2}");

        Assert(LauncherWorkshopCatalogParser.TryResolveSafeConfigPath("{repoDir}/config", fakeRepo, out string p3, fakeLocal, fakeRoaming),
            "{repoDir}/config should resolve");
        Assert(string.Equals(p3, Path.Combine(fakeRepo, "config"), StringComparison.OrdinalIgnoreCase), $"unexpected p3: {p3}");

        Assert(LauncherWorkshopCatalogParser.TryResolveSafeConfigPath("{repoDir}", fakeRepo, out string p4, fakeLocal, fakeRoaming),
            "{repoDir} should resolve");
        Assert(string.Equals(p4, fakeRepo, StringComparison.OrdinalIgnoreCase), $"unexpected p4: {p4}");

        // Reject unsafe tokens
        string[] unsafeTokens =
        [
            "%LOCALAPPDATA%",
            "%APPDATA%",
            "%LOCALAPPDATA%/../Windows",
            "%LOCALAPPDATA%/./worldsmith",
            "C:\\Windows\\System32",
            "\\\\server\\share\\mod",
            "%SYSTEMROOT%/system32",
            "{repoDir}/../../escape",
            "%LOCALAPPDATA%/bad:name",
        ];
        foreach (string bad in unsafeTokens)
        {
            Assert(!LauncherWorkshopCatalogParser.TryResolveSafeConfigPath(bad, fakeRepo, out _, fakeLocal, fakeRoaming),
                $"unsafe configPath must be rejected: {bad}");
        }
    });

    Check("Multi-repo ledger v1 -> v2 compatibility, multi-repo independence, and v1 mods/ dedupe", () =>
    {
        string regPath = Path.Combine(testRoot, "v1-compat-installed.json");
        string larpDir = Path.Combine(testRoot, "builds", "larp-v1");
        string larpModsDir = Path.Combine(larpDir, "mods");
        string vodkaDir = Path.Combine(testRoot, "builds", "vodka-v1");
        Directory.CreateDirectory(larpModsDir);
        Directory.CreateDirectory(vodkaDir);

        // Write legacy v1 root-array JSON (missing enabled, sourceType, disabledFiles, fileHashes)
        const string v1Json = """
        [
          {
            "id": "community.worldsmith",
            "kind": "mod",
            "version": "1.0.0",
            "sha256": "deadbeef",
            "targetRepo": "gamingwithhomie/larp",
            "installedPath": "__LARP_MODS__",
            "files": ["worldsmith.dll"],
            "installedAt": "2026-12-01T00:00:00Z"
          }
        ]
        """;
        File.WriteAllText(regPath, v1Json.Replace("__LARP_MODS__", larpModsDir.Replace("\\", "\\\\")));

        var reg = new LauncherWorkshopRegistry(regPath);
        var loaded = reg.Load();
        Assert(loaded.Count == 1, "v1 array should load 1 record");
        Assert(loaded[0].Enabled, "v1 record must default Enabled = true");
        Assert(loaded[0].SourceType == "workshop", "v1 record must default SourceType = workshop");
        Assert(loaded[0].InstallLayout == "mods-dir", "v1 record must default InstallLayout = mods-dir");

        // Upsert second repo for the same Mod ID
        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "community.worldsmith",
            Kind = "mod",
            Version = "2026.12.10.3",
            TargetRepo = "skuza-oss/vodka",
            InstalledPath = vodkaDir,
            Files = ["mods/worldsmith.dll"],
            Enabled = true,
        });

        var afterTwo = reg.FindAll("mod", "community.worldsmith");
        Assert(afterTwo.Count == 2, $"expected 2 independent repo records, got {afterTwo.Count}");

        // Verify saved file is v2 envelope
        using var doc = JsonDocument.Parse(File.ReadAllText(regPath));
        Assert(doc.RootElement.ValueKind == JsonValueKind.Object, "saved ledger should be v2 object");
        Assert(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 2, "schemaVersion must be 2");

        // Upgrading v1 "<buildDir>/mods" record with "<buildDir>" must deduplicate instead of creating 3 records
        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "community.worldsmith",
            Kind = "mod",
            Version = "2026.12.10.3",
            TargetRepo = "gamingwithhomie/larp",
            InstalledPath = larpDir,
            Files = ["mods/worldsmith.dll"],
            Enabled = true,
        });
        var afterDedupe = reg.FindAll("mod", "community.worldsmith");
        Assert(afterDedupe.Count == 2, $"v1 mods/ path should dedupe with build root, got {afterDedupe.Count}");
    });

    Check("Multi-repo install downloads ONCE, respects native/proxy/DLL_Loader layouts, and supports partial uninstall", () =>
    {
        byte[] wsDllBytes = Encoding.ASCII.GetBytes("MZ-DUMMY-WORLDSMITH-MOD-worldsmith by worldsmithh-v2026");
        byte[] winmmBytes = Encoding.ASCII.GetBytes("MZ-DUMMY-WINMM-PROXY-worldsmith by worldsmithh-v2026");
        byte[] zipBytes = CreateZipBytes(
            ("mods/worldsmith.dll", wsDllBytes),
            ("proxy/winmm.dll", winmmBytes),
            ("LICENSE", Encoding.UTF8.GetBytes("GPL-3.0")),
            ("NOTICE.md", Encoding.UTF8.GetBytes("worldsmith by worldsmithh")),
            ("README.txt", Encoding.UTF8.GetBytes("readme")));
        string zipSha = Sha256Hex(zipBytes);

        int downloadCalls = 0;
        using var http = new HttpClient(new MockZipHandler(() => { downloadCalls++; return zipBytes; }));

        string regPath = Path.Combine(testRoot, "multi-repo-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);

        string larpDir = Path.Combine(testRoot, "multi", "larp");
        string vodkaDir = Path.Combine(testRoot, "multi", "vodka");
        string cnfProxyDir = Path.Combine(testRoot, "multi", "cnf-proxy");
        string cnfLoaderDir = Path.Combine(testRoot, "multi", "cnf-dll-loader");
        Directory.CreateDirectory(larpDir);
        Directory.CreateDirectory(vodkaDir);
        Directory.CreateDirectory(cnfProxyDir);
        Directory.CreateDirectory(Path.Combine(cnfLoaderDir, "DLL_Loader"));

        var wsItem = new WorkshopItem(
            Id: "community.worldsmith",
            Kind: "mod",
            PackageMode: "mod-package",
            Version: "2026.12.10.3",
            MinLauncherVersion: "0.3.0",
            Author: "WorldSmith",
            Titles: new Dictionary<string, string> { ["zh-CN"] = "WorldSmith" },
            Descriptions: new Dictionary<string, string>(),
            Categories: ["trainer"],
            TargetRepos: ["gamingwithhomie/larp", "skuza-oss/vodka", "recklessfish/CNF-Larp"],
            Capabilities: [],
            Tags: [],
            SourceUrl: null,
            PackageUrl: "https://dl.ramirinko.top/workshop/mods/community.worldsmith/2026.12.10.3/worldsmith-2026.12.10.3.zip",
            PackageSha256: zipSha,
            SizeBytes: zipBytes.Length,
            Downloads: 0,
            Featured: true,
            PublishedAt: "2026-12-11",
            Changelog: string.Empty,
            InstallLayout: "auto-larp",
            ProxyFiles: ["winmm.dll"],
            ProxyMarker: "worldsmith by worldsmithh",
            ConfigPath: "%LOCALAPPDATA%/worldsmith",
            BackupNotice: true);

        var targets = new[]
        {
            new ModTargetBuild("gamingwithhomie/larp", "20261211_4", "default", larpDir, "larp.exe"),
            new ModTargetBuild("skuza-oss/vodka", "0.5.5", "default", vodkaDir, "vodka.exe"),
            new ModTargetBuild("recklessfish/CNF-Larp", "v1", "default", cnfProxyDir, "larp.exe"),
            new ModTargetBuild("recklessfish/CNF-Larp", "v2-loader", "default", cnfLoaderDir, "larp.exe"),
        };

        var batch = LauncherWorkshopStore.SyncModAcrossReposAsync(
            wsItem, targets, [], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();

        Assert(batch.Ok && batch.InstalledCount == 4 && batch.FailedCount == 0, $"batch install failed: {batch.Summary}");
        Assert(batch.ShowBackupNotice, "first install with backupNotice=true should trigger ShowBackupNotice");
        Assert(downloadCalls == 1, $"expected 1 download across 4 repos, got {downloadCalls}");

        // Verify exact layout per repo
        Assert(File.Exists(Path.Combine(larpDir, "mods", "worldsmith.dll")), "larp must have mods/worldsmith.dll");
        Assert(!File.Exists(Path.Combine(larpDir, "winmm.dll")), "larp must NOT have winmm.dll");
        Assert(!File.Exists(Path.Combine(larpDir, "LICENSE")), "larp must NOT get root metadata files");

        Assert(File.Exists(Path.Combine(vodkaDir, "mods", "worldsmith.dll")), "vodka must have mods/worldsmith.dll");
        Assert(!File.Exists(Path.Combine(vodkaDir, "winmm.dll")), "vodka must NOT have winmm.dll");

        Assert(File.Exists(Path.Combine(cnfProxyDir, "winmm.dll")), "CNF-Larp without DLL_Loader must get standalone winmm.dll");
        Assert(!File.Exists(Path.Combine(cnfProxyDir, "mods", "worldsmith.dll")), "CNF-Larp proxy mode must NOT duplicate mods/worldsmith.dll");

        Assert(File.Exists(Path.Combine(cnfLoaderDir, "DLL_Loader", "dlls", "worldsmith.dll")), "CNF-Larp with DLL_Loader must deploy to DLL_Loader/dlls/worldsmith.dll");
        Assert(!File.Exists(Path.Combine(cnfLoaderDir, "winmm.dll")), "CNF-Larp with DLL_Loader must NOT deploy winmm.dll");

        // Partial uninstall from vodka ONLY
        var vodkaRec = reg.FindForTarget("mod", "community.worldsmith", "skuza-oss/vodka", vodkaDir);
        Assert(vodkaRec is not null, "vodka record must exist");
        var partial = LauncherWorkshopStore.SyncModAcrossReposAsync(
            wsItem, [], [vodkaRec!], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();

        Assert(partial.Ok && partial.UninstalledCount == 1, $"partial uninstall failed: {partial.Summary}");
        Assert(!File.Exists(Path.Combine(vodkaDir, "mods", "worldsmith.dll")), "vodka dll must be deleted");
        Assert(File.Exists(Path.Combine(larpDir, "mods", "worldsmith.dll")), "larp dll must stay untouched");
        Assert(reg.FindAll("mod", "community.worldsmith").Count == 3, "3 repo records must remain");
    });

    Check("Per-repo enable/disable renames .dll <-> .dll.disabled reversibly and preserves user configs", () =>
    {
        string regPath = Path.Combine(testRoot, "toggle-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);
        string repoA = Path.Combine(testRoot, "toggle", "repoA");
        string repoB = Path.Combine(testRoot, "toggle", "repoB");
        Directory.CreateDirectory(Path.Combine(repoA, "mods"));
        Directory.CreateDirectory(Path.Combine(repoB, "mods"));

        string dllA = Path.Combine(repoA, "mods", "trainer.dll");
        string cfgA = Path.Combine(repoA, "mods", "trainer.ini");
        string dllB = Path.Combine(repoB, "mods", "trainer.dll");
        File.WriteAllText(dllA, "dll-a");
        File.WriteAllText(cfgA, "user-config=1");
        File.WriteAllText(dllB, "dll-b");

        var recA = new WorkshopInstalledRecord
        {
            Id = "community.trainer",
            Kind = "mod",
            Version = "1.0.0",
            TargetRepo = "gamingwithhomie/larp",
            InstalledPath = repoA,
            Files = ["mods/trainer.dll"],
            Enabled = true,
        };
        var recB = new WorkshopInstalledRecord
        {
            Id = "community.trainer",
            Kind = "mod",
            Version = "1.0.0",
            TargetRepo = "skuza-oss/vodka",
            InstalledPath = repoB,
            Files = ["mods/trainer.dll"],
            Enabled = true,
        };
        reg.Upsert(recA);
        reg.Upsert(recB);

        // Disable repo A only
        var disRes = LauncherWorkshopStore.SetModEnabled(recA, enable: false, registry: reg, runningProcessChecker: _ => null);
        Assert(disRes.Ok, $"disable failed: {disRes.Message}");
        Assert(!File.Exists(dllA) && File.Exists(dllA + ".disabled"), "repoA dll must be renamed to .disabled");
        Assert(File.Exists(cfgA), "user config file must be preserved");
        Assert(File.Exists(dllB), "repoB dll must stay enabled");
        var reloadedA = reg.FindForTarget("mod", "community.trainer", "gamingwithhomie/larp", repoA)!;
        Assert(!reloadedA.Enabled && reloadedA.DisabledFiles.Contains("mods/trainer.dll.disabled"), "ledger must record disabled state");

        // Re-enable repo A
        var enRes = LauncherWorkshopStore.SetModEnabled(reloadedA, enable: true, registry: reg, runningProcessChecker: _ => null);
        Assert(enRes.Ok, $"re-enable failed: {enRes.Message}");
        Assert(File.Exists(dllA) && !File.Exists(dllA + ".disabled"), "repoA dll must be restored");
        var reloadedA2 = reg.FindForTarget("mod", "community.trainer", "gamingwithhomie/larp", repoA)!;
        Assert(reloadedA2.Enabled && reloadedA2.DisabledFiles.Count == 0, "ledger must reflect enabled state");

        // Disable then uninstall -> .dll.disabled must be cleaned cleanly while user config stays!
        Assert(LauncherWorkshopStore.SetModEnabled(reloadedA2, enable: false, registry: reg, runningProcessChecker: _ => null).Ok, "disable before uninstall failed");
        var unRes = LauncherWorkshopStore.UninstallModRecord(reloadedA2, registry: reg, runningProcessChecker: _ => null);
        Assert(unRes.Ok, $"uninstall while disabled failed: {unRes.Message}");
        Assert(!File.Exists(dllA + ".disabled") && !File.Exists(dllA), "disabled dll must be removed on uninstall");
        Assert(File.Exists(cfgA), "untracked user config must still be preserved on uninstall");
    });

    Check("Running process lock check blocks install, toggle, uninstall, and migration cleanly", () =>
    {
        string regPath = Path.Combine(testRoot, "lock-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);
        string dir = Path.Combine(testRoot, "lock", "larp");
        Directory.CreateDirectory(Path.Combine(dir, "mods"));
        string dllPath = Path.Combine(dir, "mods", "demo.dll");
        File.WriteAllText(dllPath, "binary");

        var rec = new WorkshopInstalledRecord
        {
            Id = "community.demo",
            Kind = "mod",
            Version = "1.0.0",
            TargetRepo = "gamingwithhomie/larp",
            InstalledPath = dir,
            Files = ["mods/demo.dll"],
            Enabled = true,
        };
        reg.Upsert(rec);

        Func<string, string?> lockedChecker = _ => "larp.exe";
        var toggleRes = LauncherWorkshopStore.SetModEnabled(rec, enable: false, registry: reg, runningProcessChecker: lockedChecker);
        Assert(!toggleRes.Ok && toggleRes.ProcessLocked, "toggle must abort when larp.exe is running");
        Assert(File.Exists(dllPath), "locked toggle must not rename files");

        var uninstallRes = LauncherWorkshopStore.UninstallModRecord(rec, registry: reg, runningProcessChecker: lockedChecker);
        Assert(!uninstallRes.Ok && uninstallRes.ProcessLocked, "uninstall must abort when larp.exe is running");
        Assert(File.Exists(dllPath), "locked uninstall must not delete files");

        string newDir = Path.Combine(testRoot, "lock", "larp-v2");
        Directory.CreateDirectory(newDir);
        var mig = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(
            new InstalledBuild { Repo = "gamingwithhomie/larp", Version = "v2", BuildId = "default", Directory = newDir, FileName = "larp.exe" },
            registry: reg, runningProcessChecker: lockedChecker);
        Assert(mig.MigratedCount == 0 && mig.Warnings.Count > 0, "migration must skip with warning when process is running");
    });

    Check("winmm.dll third-party proxy conflict protection blocks overwrite, disable, and delete", () =>
    {
        byte[] wsProxyBytes = Encoding.ASCII.GetBytes("MZ-WORLDSMITH-NEW-PROXY-worldsmith by worldsmithh");
        byte[] wsOldProxyBytes = Encoding.ASCII.GetBytes("MZ-WORLDSMITH-OLD-PROXY-worldsmith by worldsmithh");
        byte[] mfgUnlockerBytes = Encoding.ASCII.GetBytes("MZ-THIRD-PARTY-MFG-UNLOCKER-WINMM-DO-NOT-TOUCH");
        byte[] zipBytes = CreateZipBytes(
            ("mods/worldsmith.dll", Encoding.ASCII.GetBytes("MZ-WS-MOD")),
            ("proxy/winmm.dll", wsProxyBytes));

        using var http = new HttpClient(new MockZipHandler(() => zipBytes));
        string regPath = Path.Combine(testRoot, "proxy-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);
        string cnfDir = Path.Combine(testRoot, "proxy", "cnf");
        Directory.CreateDirectory(cnfDir);
        string winmmPath = Path.Combine(cnfDir, "winmm.dll");

        var wsItem = new WorkshopItem(
            Id: "community.worldsmith",
            Kind: "mod",
            PackageMode: "mod-package",
            Version: "2026.12.10.3",
            MinLauncherVersion: "0.3.0",
            Author: "WorldSmith",
            Titles: new Dictionary<string, string> { ["en"] = "WorldSmith" },
            Descriptions: new Dictionary<string, string>(),
            Categories: [],
            TargetRepos: ["recklessfish/CNF-Larp"],
            Capabilities: [],
            Tags: [],
            SourceUrl: null,
            PackageUrl: "https://dl.ramirinko.top/workshop/mods/community.worldsmith/2026.12.10.3/worldsmith.zip",
            PackageSha256: Sha256Hex(zipBytes),
            SizeBytes: zipBytes.Length,
            Downloads: 0,
            Featured: false,
            PublishedAt: string.Empty,
            Changelog: string.Empty,
            InstallLayout: "auto-larp",
            ProxyFiles: ["winmm.dll"],
            ProxyMarker: "worldsmith by worldsmithh");
        var target = new ModTargetBuild("recklessfish/CNF-Larp", "v1", "default", cnfDir, "larp.exe");

        // 1. Third-party MFG Unlocker winmm.dll present -> MUST block!
        File.WriteAllBytes(winmmPath, mfgUnlockerBytes);
        var blocked = LauncherWorkshopStore.SyncModAcrossReposAsync(
            wsItem, [target], [], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Assert(!blocked.Ok && blocked.Details.Any(d => d.ProxyConflict), "third-party winmm.dll MUST trigger ProxyConflict");
        Assert(File.ReadAllBytes(winmmPath).SequenceEqual(mfgUnlockerBytes), "third-party winmm.dll must remain byte-for-byte untouched");

        // 2. Older WorldSmith-owned winmm.dll (contains marker) -> MUST allow upgrade!
        File.WriteAllBytes(winmmPath, wsOldProxyBytes);
        var allowed = LauncherWorkshopStore.SyncModAcrossReposAsync(
            wsItem, [target], [], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Assert(allowed.Ok && allowed.InstalledCount == 1, $"owned winmm.dll upgrade failed: {allowed.Summary}");
        Assert(File.ReadAllBytes(winmmPath).SequenceEqual(wsProxyBytes), "owned winmm.dll must be upgraded");

        // 3. If user later replaces winmm.dll with third-party MFG Unlocker, toggle MUST block and uninstall MUST NOT delete it!
        File.WriteAllBytes(winmmPath, mfgUnlockerBytes);
        var installedRec = reg.FindForTarget("mod", "community.worldsmith", "recklessfish/CNF-Larp", cnfDir)!;
        var toggleBlocked = LauncherWorkshopStore.SetModEnabled(installedRec, enable: false, registry: reg, runningProcessChecker: _ => null);
        Assert(!toggleBlocked.Ok && toggleBlocked.ProxyConflict, "disabling third-party winmm.dll must abort with ProxyConflict");

        var uninstallRes = LauncherWorkshopStore.UninstallModRecord(installedRec, registry: reg, runningProcessChecker: _ => null);
        Assert(!uninstallRes.Ok && reg.Load().Single().Id == installedRec.Id, "uninstall forgot the replaced proxy");
        Assert(File.Exists(winmmPath) && File.ReadAllBytes(winmmPath).SequenceEqual(mfgUnlockerBytes),
            "uninstall MUST NEVER delete third-party winmm.dll");
    });

    Check("Repo-upgrade auto-migration migrates Workshop + local mods preserving Enabled state and respecting proxy conflict", () =>
    {
        string regPath = Path.Combine(testRoot, "migrate-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);
        string larpV1 = Path.Combine(testRoot, "mig", "larp-v1");
        string larpV2 = Path.Combine(testRoot, "mig", "larp-v2");
        string vodkaV1 = Path.Combine(testRoot, "mig", "vodka-v1");
        Directory.CreateDirectory(Path.Combine(larpV1, "mods"));
        Directory.CreateDirectory(larpV2);
        Directory.CreateDirectory(Path.Combine(vodkaV1, "mods"));

        // Workshop mod (enabled) + Local mod (disabled) in larp v1; another mod in vodka (must not be touched)
        File.WriteAllText(Path.Combine(larpV1, "mods", "worldsmith.dll"), "ws-bin");
        File.WriteAllText(Path.Combine(larpV1, "mods", "local-fx.dll.disabled"), "fx-bin");
        File.WriteAllText(Path.Combine(vodkaV1, "mods", "worldsmith.dll"), "ws-vodka");

        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "community.worldsmith",
            Kind = "mod",
            SourceType = "workshop",
            DisplayName = "WorldSmith",
            Version = "2026.12.10.3",
            TargetRepo = "gamingwithhomie/larp",
            TargetVersion = "v1",
            InstalledPath = larpV1,
            Files = ["mods/worldsmith.dll"],
            Enabled = true,
            InstallLayout = "auto-larp",
            ConfigPath = "%LOCALAPPDATA%/worldsmith",
        });
        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "local.fx-12345678",
            Kind = "mod",
            SourceType = "local",
            DisplayName = "Local FX",
            Version = "local",
            TargetRepo = "gamingwithhomie/larp",
            TargetVersion = "v1",
            InstalledPath = larpV1,
            Files = ["mods/local-fx.dll"],
            DisabledFiles = ["mods/local-fx.dll.disabled"],
            Enabled = false,
            InstallLayout = "mods-dir",
        });
        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "community.worldsmith",
            Kind = "mod",
            SourceType = "workshop",
            Version = "2026.12.10.3",
            TargetRepo = "skuza-oss/vodka",
            TargetVersion = "v1",
            InstalledPath = vodkaV1,
            Files = ["mods/worldsmith.dll"],
            Enabled = true,
        });

        var summary = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(
            new InstalledBuild { Repo = "gamingwithhomie/larp", Version = "v2", BuildId = "default", Directory = larpV2, FileName = "larp.exe" },
            registry: reg,
            runningProcessChecker: _ => null);

        Assert(summary.MigratedCount == 2 && summary.SkippedCount == 0, $"expected 2 migrated, got {summary.MigratedCount}/{summary.SkippedCount}");
        Assert(File.Exists(Path.Combine(larpV2, "mods", "worldsmith.dll")), "enabled workshop mod must migrate as .dll");
        Assert(File.Exists(Path.Combine(larpV2, "mods", "local-fx.dll.disabled")), "disabled local mod must migrate as .dll.disabled");
        Assert(!File.Exists(Path.Combine(larpV2, "mods", "local-fx.dll")), "disabled local mod must remain disabled after migration");

        var wsMigrated = reg.FindForTarget("mod", "community.worldsmith", "gamingwithhomie/larp", larpV2);
        var localMigrated = reg.FindForTarget("mod", "local.fx-12345678", "gamingwithhomie/larp", larpV2);
        Assert(wsMigrated is not null && wsMigrated.Enabled && wsMigrated.TargetVersion == "v2", "workshop ledger must point to v2");
        Assert(localMigrated is not null && !localMigrated.Enabled && localMigrated.SourceType == "local", "local ledger must preserve disabled + local");
        Assert(reg.FindForTarget("mod", "community.worldsmith", "skuza-oss/vodka", vodkaV1) is not null, "other repo must remain untouched");

        // Proxy conflict during CNF-Larp upgrade must skip without overwriting third-party winmm.dll
        string cnfV1 = Path.Combine(testRoot, "mig", "cnf-v1");
        string cnfV2 = Path.Combine(testRoot, "mig", "cnf-v2");
        Directory.CreateDirectory(cnfV1);
        Directory.CreateDirectory(cnfV2);
        byte[] ownedWinmm = Encoding.ASCII.GetBytes("MZ-worldsmith by worldsmithh");
        byte[] foreignWinmm = Encoding.ASCII.GetBytes("MZ-FOREIGN-UNLOCKER");
        File.WriteAllBytes(Path.Combine(cnfV1, "winmm.dll"), ownedWinmm);
        File.WriteAllBytes(Path.Combine(cnfV2, "winmm.dll"), foreignWinmm);
        reg.Upsert(new WorkshopInstalledRecord
        {
            Id = "community.worldsmith",
            Kind = "mod",
            TargetRepo = "recklessfish/CNF-Larp",
            TargetVersion = "v1",
            InstalledPath = cnfV1,
            Files = ["winmm.dll"],
            FileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["winmm.dll"] = Sha256Hex(ownedWinmm) },
            Enabled = true,
            InstallLayout = "auto-larp",
            ProxyFiles = ["winmm.dll"],
            ProxyMarker = "worldsmith by worldsmithh",
        });

        var cnfMig = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(
            new InstalledBuild { Repo = "recklessfish/CNF-Larp", Version = "v2", BuildId = "default", Directory = cnfV2, FileName = "larp.exe" },
            registry: reg,
            runningProcessChecker: _ => null);
        Assert(cnfMig.MigratedCount == 0 && cnfMig.SkippedCount == 1 && cnfMig.Warnings.Count == 1, "proxy conflict during migration must skip cleanly");
        Assert(File.ReadAllBytes(Path.Combine(cnfV2, "winmm.dll")).SequenceEqual(foreignWinmm), "foreign winmm.dll must stay untouched during migration");
    });

    Check("Local .dll and .zip import tracks records with SourceType=local across multiple repos", () =>
    {
        string regPath = Path.Combine(testRoot, "local-import-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);
        string r1 = Path.Combine(testRoot, "local-imp", "larp");
        string r2 = Path.Combine(testRoot, "local-imp", "minixs");
        Directory.CreateDirectory(r1);
        Directory.CreateDirectory(r2);

        string localDll = Path.Combine(testRoot, "local-imp", "MyCustomTrainer.dll");
        File.WriteAllBytes(localDll, Encoding.ASCII.GetBytes("MZ-CUSTOM-DLL"));

        string localZip = Path.Combine(testRoot, "local-imp", "VisualPack.zip");
        File.WriteAllBytes(localZip, CreateZipBytes(
            ("mods/visual.dll", Encoding.ASCII.GetBytes("MZ-VISUAL")),
            ("mods/visual.ini", Encoding.UTF8.GetBytes("bloom=1"))));

        var targets = new[]
        {
            new ModTargetBuild("gamingwithhomie/larp", "v1", "default", r1, "larp.exe"),
            new ModTargetBuild("Androtim/MiniXS", "v1", "default", r2, "MiniXS.exe"),
        };

        var dllRes = LauncherWorkshopStore.ImportLocalModToRepos(localDll, targets, registry: reg, runningProcessChecker: _ => null);
        Assert(dllRes.Ok && dllRes.InstalledCount == 2, $"local dll import failed: {dllRes.Summary}");
        Assert(File.Exists(Path.Combine(r1, "mods", "MyCustomTrainer.dll")), "r1 must have local dll");
        Assert(File.Exists(Path.Combine(r2, "mods", "MyCustomTrainer.dll")), "r2 must have local dll");

        var zipRes = LauncherWorkshopStore.ImportLocalModToRepos(localZip, [targets[0]], registry: reg, runningProcessChecker: _ => null);
        Assert(zipRes.Ok && zipRes.InstalledCount == 1, $"local zip import failed: {zipRes.Summary}");
        Assert(File.Exists(Path.Combine(r1, "mods", "visual.dll")), "r1 must have zip dll");
        Assert(File.Exists(Path.Combine(r1, "mods", "visual.ini")), "r1 must have zip ini");

        var allLocal = reg.Load().Where(r => r.SourceType == "local").ToList();
        Assert(allLocal.Count == 3, $"expected 3 local records, got {allLocal.Count}");
        Assert(allLocal.All(r => r.Enabled && r.Version == "local"), "all imported local records must be enabled");
    });

    Check("Workshop minimum launcher version gate", MinimumChecks.Run);

    Check("VISE automatic prerequisite installs once across fresh targets, preserving external loaders and settings", () =>
    {
        const string bundleName = "vise-bundle.json";
        const string manifest = """{"schema":"vise.bundle_manifest.v1","version":"0.9.1","bundled_kerosene":{"version":"v0.14.5-alpha"}}""";
        (string, byte[])[] coreFiles = [
            ("proxy/xinput1_4.dll", "xinput"u8.ToArray()), ("proxy/vise_core.dll", "core"u8.ToArray()),
            ("proxy/ViceHook.dll", "compat"u8.ToArray()), ("proxy/vise.ini", "defaults"u8.ToArray()),
            ("proxy/profiles/1.0.2.1.json", "{}"u8.ToArray()), ("proxy/profiles/natives.1.0.2.1.json", "{}"u8.ToArray()),
            ("licenses/VISE.txt", "license"u8.ToArray())];
        byte[] runtimeZip = CreateZipBytes([.. coreFiles, (bundleName, Encoding.UTF8.GetBytes(manifest))]);
        byte[] pluginZip = CreateZipBytes(("plugins/sample.asi", "sample"u8.ToArray()));
        var (items, _, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
        {
            items = new object[] {
                new { id = "community.vise", kind = "mod", packageMode = "mod-package", version = "0.9.1",
                    installLayout = "proxy-root", proxyFiles = new[] { "xinput1_4.dll" },
                    package = new { url = "workshop/vise.zip", sha256 = Sha256Hex(runtimeZip), sizeBytes = runtimeZip.Length } },
                new { id = "community.sample", kind = "mod", packageMode = "mod-package", version = "1.0",
                    installLayout = "vise-plugins",
                    visePackage = new { url = "workshop/sample.zip", sha256 = Sha256Hex(pluginZip), sizeBytes = pluginZip.Length } },
            }
        }));
        var runtime = items.Single(i => i.Id == "community.vise");
        var plugin = items.Single(i => i.Id == "community.sample");
        var plan = LauncherWorkshopCatalogParser.ResolveDependencies(plugin, items, new HashSet<string>());
        Assert(plan.MissingDependencies.Single() == runtime, "runtime prerequisite not inferred");
        Assert(LauncherWorkshopCatalogParser.ResolveDependencies(plugin, items, new HashSet<string> { runtime.Id })
            .MissingDependencies.Count == 0, "existing VISE should be reused");
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "auto-vise.json"));
        ModTargetBuild NewBuild(string name, string exe)
        {
            string root = Path.Combine(testRoot, "auto-vise", name);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, exe))!);
            File.WriteAllText(Path.Combine(root, exe), "runner");
            return new("test/" + name, "v1", "default", root, exe);
        }
        var direct = NewBuild("root", "game.exe");
        var nested = NewBuild("nested", "bin/game.exe");
        var existing = NewBuild("external", "bin/game.exe");
        var conflict = NewBuild("conflict", "game.exe");
        var standalone = NewBuild("standalone", "game.exe");
        Directory.CreateDirectory(Path.Combine(standalone.Directory, "mods"));
        File.WriteAllText(Path.Combine(standalone.Directory, "mods", "ViceHook.dll"), "standalone");
        Assert(!LauncherWorkshopStore.CanAddViseRuntime(standalone, runtime), "standalone ViceHook must block automatic setup");
        var duplicate = NewBuild("duplicate", "bin/game.exe");
        Directory.CreateDirectory(Path.Combine(existing.Directory, "bin/vise"));
        File.WriteAllText(Path.Combine(existing.Directory, "bin/vise/vise_core.dll"), "manual");
        File.WriteAllText(Path.Combine(duplicate.Directory, "bin/vise_core.dll"), "one");
        File.WriteAllText(Path.Combine(duplicate.Directory, "vise_core.dll"), "two");
        File.WriteAllText(Path.Combine(conflict.Directory, "xinput1_4.dll"), "other");
        string settings = Path.Combine(nested.Directory, "bin/vise.ini");
        File.WriteAllText(settings, "mine");
        var targets = new[] { direct, nested, existing, duplicate };
        var fresh = targets.Where(t => LauncherWorkshopStore.CanAddViseRuntime(t, runtime)).ToList();
        Assert(fresh.SequenceEqual([direct, nested]), "incorrect set of fresh targets");
        Assert(!LauncherWorkshopStore.CanAddViseRuntime(direct, runtime with { TargetRepos = ["other/repo"] }), "unsupported runner");
        Assert(!LauncherWorkshopStore.CanAddViseRuntime(direct, runtime with { PackageSha256 = null }), "missing runtime hash");
        int requests = 0;
        using var http = new HttpClient(new MockZipHandler(() => { requests++; return runtimeZip; }));
        ModBatchOperationResult Install(WorkshopItem item, IReadOnlyList<ModTargetBuild> builds, HttpClient client) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(item, builds, [], null, default, reg, client, _ => null).GetAwaiter().GetResult();
        var install = Install(runtime, fresh, http);
        Assert(install.Ok && requests == 1 && install.InstalledCount == 2, install.Summary);
        string directBundle = Path.Combine(direct.Directory, bundleName);
        Assert(File.ReadAllText(directBundle) == manifest &&
            File.ReadAllText(Path.Combine(nested.Directory, "bin", bundleName)) == manifest &&
            !File.Exists(Path.Combine(nested.Directory, bundleName)) &&
            !File.Exists(Path.Combine(direct.Directory, "licenses/VISE.txt")), "wrong VISE manifest location or leaked documentation");

        // A pre-fix installation has the same package digest but no metadata in its ledger.
        var records = reg.Load();
        var oldRecord = records.Single(r => r.TargetRepo == direct.Repo);
        Assert(oldRecord.Files.Remove(bundleName) && oldRecord.FileHashes.Remove(bundleName), "missing manifest ownership");
        reg.Save(records);
        File.Delete(directBundle);
        LauncherInstalledBuilds.Record(new InstalledBuild { Repo = direct.Repo, Version = direct.Version,
            BuildId = direct.BuildId, FileName = direct.FileName, Directory = direct.Directory, SizeBytes = 6 });
        try
        {
            var repaired = LauncherWorkshopStore.RepairModRecordAsync(oldRecord, [runtime], registry: reg,
                httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
            Assert(repaired.Ok && File.ReadAllText(directBundle) == manifest, "legacy manifest repair failed: " + repaired.Message);
        }
        finally { LauncherInstalledBuilds.ForgetRepository(direct.Repo); }

        var manual = NewBuild("manual-manifest", "game.exe");
        string manualBundle = Path.Combine(manual.Directory, bundleName);
        File.WriteAllText(manualBundle, "external");
        Assert(!Install(runtime, [manual], http).Ok && File.ReadAllText(manualBundle) == "external" &&
            !File.Exists(Path.Combine(manual.Directory, "vise_core.dll")), "adopted a manual VISE manifest");
        var legacy = NewBuild("legacy-package", "game.exe");
        ModBatchOperationResult TryPackage(byte[] zip)
        {
            using var client = new HttpClient(new MockZipHandler(() => zip));
            return Install(runtime with { PackageSha256 = Sha256Hex(zip), SizeBytes = zip.Length }, [legacy], client);
        }
        Assert(!TryPackage(CreateZipBytes([.. coreFiles, (bundleName, Encoding.UTF8.GetBytes(manifest.Replace("0.9.1", "1.0.0")))])).Ok &&
            !File.Exists(Path.Combine(legacy.Directory, "vise_core.dll")), "accepted inconsistent VISE metadata");
        Assert(!TryPackage(CreateZipBytes([.. coreFiles, (bundleName, new byte[65537])])).Ok &&
            !TryPackage(CreateZipBytes([.. coreFiles, ("proxy/" + bundleName, Encoding.UTF8.GetBytes(manifest))])).Ok,
            "accepted oversized or misplaced VISE metadata");
        Assert(TryPackage(CreateZipBytes(coreFiles)).Ok && !File.Exists(Path.Combine(legacy.Directory, bundleName)),
            "legacy packages without a manifest must still install");
        Assert(!Install(runtime, [standalone], http).Ok && !File.Exists(Path.Combine(standalone.Directory, "vise_core.dll")),
            "standalone ViceHook must block direct installation");
        Assert(File.ReadAllText(settings) == "mine" && !File.Exists(Path.Combine(nested.Directory, "vise_core.dll")), "user settings or bin prefix");
        Assert(!Install(runtime, [conflict], http).Ok && File.ReadAllText(Path.Combine(conflict.Directory, "xinput1_4.dll")) == "other"
            && !File.Exists(Path.Combine(conflict.Directory, "vise_core.dll")), "overwrote conflicting proxy");
        using var pluginHttp = new HttpClient(new MockZipHandler(() => pluginZip));
        var plugins = Install(plugin, [direct, nested, existing], pluginHttp);
        Assert(plugins.Ok && plugins.InstalledCount == 3, plugins.Summary);
        foreach (var (build, prefix) in new[] { (direct, ""), (nested, "bin/"), (existing, "bin/vise/") })
        {
            string loader = Path.Combine(build.Directory, prefix);
            Assert(File.Exists(Path.Combine(loader, "plugins/sample.asi")), "plugin misplaced");
            var runtimeRecord = reg.FindForTarget("mod", runtime.Id, build.Repo, build.Directory);
            if (runtimeRecord is not null)
                Assert(!LauncherWorkshopStore.UninstallModRecord(runtimeRecord, reg, _ => null).Ok, "removed active prerequisite");
            var pluginRecord = reg.FindForTarget("mod", plugin.Id, build.Repo, build.Directory)!;
            Assert(LauncherWorkshopStore.UninstallModRecord(pluginRecord, reg, _ => null).Ok &&
                File.Exists(Path.Combine(loader, "vise_core.dll")), "plugin removed prerequisite");
            if (runtimeRecord is not null)
            {
                File.WriteAllText(Path.Combine(loader, "ViceHook.dll"), "replacement");
                Assert(!LauncherWorkshopStore.UninstallModRecord(runtimeRecord, reg, _ => null).Ok &&
                    File.ReadAllText(Path.Combine(loader, "ViceHook.dll")) == "replacement" &&
                    File.Exists(Path.Combine(loader, bundleName)) && File.Exists(Path.Combine(loader, "xinput1_4.dll")),
                    "runtime uninstall ignored an entry conflict");
                File.WriteAllText(Path.Combine(loader, "ViceHook.dll"), "compat");
                Assert(LauncherWorkshopStore.UninstallModRecord(runtimeRecord, reg, _ => null).Ok &&
                    !File.Exists(Path.Combine(loader, "ViceHook.dll")) &&
                    !File.Exists(Path.Combine(loader, bundleName)) &&
                    !File.Exists(Path.Combine(loader, "xinput1_4.dll")), "incorrect runtime ownership");
            }
        }
        Assert(File.ReadAllText(settings) == "mine" && File.ReadAllText(Path.Combine(existing.Directory, "bin/vise/vise_core.dll")) == "manual",
            "modified external files during uninstall");

        var old = NewBuild("migration-origin", "bin/game.exe");
        var next = NewBuild("migration-next", "game.exe");
        Assert(Install(runtime, [old], http).Ok && Install(plugin, [old], pluginHttp).Ok, "migration setup failed");
        var upgraded = new InstalledBuild { Repo = old.Repo, Version = "v2", BuildId = "default",
            Directory = next.Directory, FileName = next.FileName };
        var result = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(upgraded, reg, _ => null);
        Assert(result.MigratedCount == 2 && File.Exists(Path.Combine(next.Directory, "xinput1_4.dll")) &&
            File.ReadAllText(Path.Combine(next.Directory, bundleName)) == manifest &&
            File.Exists(Path.Combine(next.Directory, "plugins/sample.asi")) &&
            !Directory.Exists(Path.Combine(next.Directory, "bin")), "runtime and plugin must migrate in order to the new runner directory");
        var tracked = reg.FindForTarget("mod", runtime.Id, old.Repo, next.Directory)!;
        var dependents = LauncherWorkshopStore.AffectedMods([tracked], reg);
        Assert(dependents.Count == 1 && !LauncherWorkshopStore.SetModEnabled(tracked, false, reg, _ => null).Ok &&
            LauncherWorkshopStore.SetModEnabled(tracked, false, reg, _ => null, approvedDependents: dependents).Ok &&
            !LauncherWorkshopStore.CanAddViseRuntime(next, runtime), "disabled loader must not be silently replaced");
        Assert(LauncherWorkshopStore.SetModEnabled(reg.FindForTarget("mod", runtime.Id, old.Repo, next.Directory)!,
            true, reg, _ => null).Ok, "failed to re-enable runtime");
        byte[] incomplete = CreateZipBytes(("proxy/xinput1_4.dll", "truncated"u8.ToArray()));
        using var incompleteHttp = new HttpClient(new MockZipHandler(() => incomplete));
        Assert(!Install(runtime with { PackageSha256 = Sha256Hex(incomplete) }, [next], incompleteHttp).Ok &&
            File.ReadAllText(Path.Combine(next.Directory, "xinput1_4.dll")) == "xinput", "malformed update replaced loader");
    });

    Check("VISE and workshop limits accept 1 GiB Mod packages and 128 MiB themes exactly", () =>
    {
        const long gib = 1073741824L;
        const long themeMax = 128L * 1024 * 1024;
        Assert(LauncherWorkshopStore.MaxPackageBytes == gib && LauncherWorkshopStore.MaxExpandedBytes == 2 * gib &&
            LauncherThemeCatalog.MaxPackBytes == themeMax && LauncherThemePackStore.MaxExpandedBytes == 2 * themeMax, "wrong package budgets");
        var origin = new Uri("https://dl.ramirinko.top/theme-packs/themes.json");
        LauncherThemeCatalog Catalog(long size) => LauncherThemeCatalog.Parse(JsonSerializer.Serialize(new
        {
            schemaVersion = 1, packs = new[] { new
            {
                id = "sunset", displayName = "Sunset", gameVariant = "vi", version = "1.0.0",
                sizeBytes = size, sha256 = new string('a', 64), minLauncherVersion = "1.0.3",
                url = "theme-packs/sunset/1.0.0/sunset.vitheme"
            } }
        }), origin);
        Assert(Catalog(themeMax).Packs.Single().SizeBytes == themeMax && Catalog(themeMax + 1).Skipped == 1, "theme size boundary");

        // Artificial central-directory lengths keep this test tiny. The ignored metadata member
        // still counts against the aggregate budget. No large allocations or downloads.
        string root = Path.Combine(testRoot, "vise-size");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "vise_core.dll"), "VISE");
        WorkshopAlphaReadinessChecks.AddManualLuau(root);
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-size.json"));
        var target = new ModTargetBuild("demo/size", "v1", "default", root, "game.exe");
        string zip = Path.Combine(testRoot, "size.zip");
        bool Import(uint ignored)
        {
            var bytes = CreateZipBytes(("__MACOSX/info", [1]), ("scripts/size.luau", [1]));
            int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), ignored);
            File.WriteAllBytes(zip, bytes);
            return LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: registry, runningProcessChecker: _ => null).Ok;
        }
        Assert(!Import(2147483648) && !File.Exists(Path.Combine(root, "scripts/size.luau")), "expanded limit exceeded");
        Assert(Import(2147483647), "exact expanded limit should pass");
        byte[] small = CreateZipBytes(("plugin.json", """{"id":"community.size"}"""u8.ToArray()));
        var plugin = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"id":"community.size","kind":"plugin","package":{"url":"workshop/plugins/size.zip"}}]}
            """).Items.Single() with { PackageSha256 = Sha256Hex(small) };
        int requests = 0;
        using var http = new HttpClient(new MockZipHandler(() => { requests++; return small; }));
        bool Install(long declared) => LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            plugin with { SizeBytes = declared }, null, null, default, registry, Path.Combine(testRoot, "users-plugins"),
            httpClientOverride: http).GetAwaiter().GetResult().Ok;
        Assert(!Install(gib + 1) && requests == 0, "oversized plugin fetched");
        Assert(!Install(gib) && requests == 1, "exact maximum must reach HTTP and reject the short payload");
        Assert(Install(small.Length) && requests == 2, "small plugin could not be extracted");
    });

    Check("VISE 1.0.3 metadata prevents old clients from installing a partial mixed package", () =>
    {
        var entries = new List<(string, byte[])> {
            ("plugins/demo.asi", [1]), ("plugins/demo.ini", [2]), ("scripts/demo.luau", [3]),
            ("scripts/lib/functions.luau", [4]), ("scripts/demo/rdr/voice/start.wav", [5])
        };
        for (int i = 0; i < 491; i++) entries.Add(($"scripts/demo/rdr/frames/{i}.png", [6]));
        byte[] zip = CreateZipBytes(entries.ToArray());
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
        {
            items = new[] { new
            {
                id = "community.demo", kind = "mod", packageMode = "mod-package", installLayout = "vise-plugins",
                version = "1.2.1", minLauncherVersion = "1.0.3",
                visePackage = new { url = "workshop/mods/demo.zip", sizeBytes = zip.Length, sha256 = Sha256Hex(zip) }
            } }
        })).Items.Single();
        Assert(item.EffectiveDependencies.Contains("community.vise") &&
            !LauncherVersionRequirement.Allows(item.MinLauncherVersion, new Version(1, 0, 2)) &&
            LauncherVersionRequirement.Allows(item.MinLauncherVersion, new Version(1, 0, 3)), "old-client gate or VISE dependency missing");
        string root = Path.Combine(testRoot, "vise-mixed");
        string loader = Path.Combine(root, "bin/vise");
        Directory.CreateDirectory(loader);
        File.WriteAllText(Path.Combine(loader, "vise_core.dll"), "VISE");
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-mixed.json"));
        var target = new ModTargetBuild("demo/mixed", "v1", "default", root, "game.exe");
        using var http = new HttpClient(new MockZipHandler(() => zip));
        // The test assembly has its own version. The real minimum was checked above.
        var result = LauncherWorkshopStore.SyncModAcrossReposAsync(item with { MinLauncherVersion = "" },
            [target], [], null, default, registry: registry, httpClientOverride: http, runningProcessChecker: _ => null)
            .GetAwaiter().GetResult();
        Assert(result.Ok, result.Summary);
        var record = registry.Load().Single();
        Assert(record.Files.Count == 496 && record.FileHashes.Count == 496 &&
            entries.All(e => File.ReadAllBytes(Path.Combine(loader, e.Item1)).SequenceEqual(e.Item2)), "incomplete mixed install");
        Assert(LauncherWorkshopStore.SetModEnabled(record, false, registry, _ => null).Ok &&
            registry.Load().Single().DisabledFiles.Count == 3 && File.Exists(Path.Combine(loader, "scripts/lib/functions.luau.disabled")) &&
            File.Exists(Path.Combine(loader, "plugins/demo.ini")), "mixed disable left code active or moved data");
        string ini = Path.Combine(loader, "plugins/demo.ini");
        File.WriteAllText(ini, "custom");
        Assert(LauncherWorkshopStore.UninstallModRecord(registry.Load().Single(), registry, _ => null).Ok &&
            File.ReadAllText(ini) == "custom" && Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 2,
            "uninstall must preserve the loader and modified settings only");
    });

    Check("VISE script-only ZIP preserves disabled updates and refuses conflicting or unsafe scripts", () =>
    {
        string root = Path.Combine(testRoot, "vise-scripts");
        string main = Path.Combine(root, "scripts/main.luau");
        Directory.CreateDirectory(Path.GetDirectoryName(main)!);
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-scripts.json"));
        var target = new ModTargetBuild("demo/scripts", "v1", "default", root, "game.exe");
        bool Import(string version, string extra = "scripts/lib/helper.luau")
        {
            string zip = Path.Combine(testRoot, $"scripts-{version}.zip");
            File.WriteAllBytes(zip, CreateZipBytes(("scripts/main.luau", Encoding.UTF8.GetBytes(version)), (extra, [1])));
            return LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: reg, runningProcessChecker: _ => null).Ok;
        }
        Assert(!Import("v1") && !File.Exists(main), "script-only import without VISE");
        File.WriteAllText(Path.Combine(root, "vise_core.dll"), "VISE");
        WorkshopAlphaReadinessChecks.AddManualLuau(root);
        File.WriteAllText(main + ".disabled", "foreign");
        Assert(!Import("v1") && !File.Exists(main), "unowned disabled script overwritten");
        File.Delete(main + ".disabled");
        Assert(Import("v1"), "script-only install failed");
        var record = reg.Load().Single();
        foreach (string path in new[] { "scripts/../escape", "scripts/a./test", "scripts/NUL.txt", "scripts/file:stream",
            "scripts//x", "scripts/temp.disabled", "scripts/MAIN.LUAU", "scripts/main.luau/data", "/scripts/absolute", "proxy/winmm.dll" })
            Assert(!Import("v2", path) && File.ReadAllText(main) == "v1" && reg.Load().Single().Sha256 == record.Sha256,
                "unsafe path or incomplete rollback: " + path);
        Assert(LauncherWorkshopStore.SetModEnabled(record, false, reg, _ => null).Ok && Import("v2"), "disabled update failed");
        var updated = reg.Load().Single();
        Assert(updated.Id == record.Id && !updated.Enabled && File.ReadAllText(main + ".disabled") == "v2" &&
            LauncherWorkshopStore.SetModEnabled(updated, true, reg, _ => null).Ok, "unstable identity or disabled state");
        File.WriteAllText(main, "edited");
        Assert(!Import("v3") && !LauncherWorkshopStore.SetModEnabled(reg.Load().Single(), false, reg, _ => null).Ok &&
            !LauncherWorkshopStore.UninstallModRecord(reg.Load().Single(), reg, _ => null).Ok && reg.Load().Count == 1 &&
            File.ReadAllText(main) == "edited", "user script must survive update, toggle and uninstall");
    });

    Check("VISE bin/scripts maps only the reviewed payload beside the loader", () =>
    {
        var root = Directory.CreateDirectory(Path.Combine(testRoot, "vise-wrapped")).FullName;
        File.WriteAllText(Path.Combine(root, "vise_core.dll"), "fixture");
        WorkshopAlphaReadinessChecks.AddManualLuau(root);
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-wrapped.json"));
        var target = new ModTargetBuild("demo/wrapped", "v1", "default", root, "game.exe");
        string zip = Path.Combine(testRoot, "wrapped.zip");
        bool Import(string path)
        {
            File.WriteAllBytes(zip, CreateZipBytes(("bin/scripts/demo.luau", [1]), ("bin/scripts/img/photo.png", [2]),
                ("Install.ps1", [3]), ("Install.cmd", [4]), ("source/src/scripts/lib.luau", [5]), (path, [6])));
            return LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: reg, runningProcessChecker: _ => null).Ok;
        }
        foreach (string invalid in new[] { "scripts/demo.luau", "plugins/demo.asi", "bin/plugins/demo.asi", "bin/scripts/../unsafe" })
            Assert(!Import(invalid) && reg.Load().Count == 0, "mixed or unsafe wrapper accepted");
        Assert(Import("README.md") && LauncherWorkshopStore.IsLocalViseZip(zip) &&
            reg.Load().Single().Files.SequenceEqual(new[] { "scripts/demo.luau", "scripts/img/photo.png" }) &&
            Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 4, "installer or source tree was deployed");
    });

    Check("VISE catalog package installs only plugins beside the loader at the build root or in bin", () =>
    {
        byte[] zip = CreateZipBytes(
            ("plugins/modmee.asi", "entry"u8.ToArray()),
            ("plugins/modmee_core/modmee_core.dll", "core"u8.ToArray()),
            ("plugins/modmee_core/controls.json", "{}"u8.ToArray()),
            ("src/example.cpp", "source"u8.ToArray()),
            ("README.md", "instructions"u8.ToArray()));
        var pkg = new { url = "workshop/mods/modmee.zip", fileName = "modmee.zip", sha256 = Sha256Hex(zip), sizeBytes = zip.Length };
        string json = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = new[]
            {
                new { id = "community.modmee", kind = "mod", version = "1.0", packageMode = "mod-package",
                    installLayout = "vise-plugins", package = (object?)null, visePackage = pkg },
                new { id = "community.standard", kind = "mod", version = "1.0", packageMode = "mod-package",
                    installLayout = "mods-dir", package = (object?)null, visePackage = pkg },
            }
        });
        var (items, _, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson(json);
        var item = items.Single(i => i.Id == "community.modmee");
        Assert(item.InstallLayout == "vise-plugins", "VISE layout was lost");
        Assert(item.PackageUrl == "https://dl.ramirinko.top/" + pkg.url
            && item.PackageSha256 == pkg.sha256 && item.SizeBytes == zip.Length, "VISE package fields were lost");
        Assert(!items.Any(i => i.Id == "community.standard" && !string.IsNullOrEmpty(i.PackageUrl)),
            "ordinary mods must not pick up a VISE-only download");

        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-online.json"));
        using var http = new HttpClient(new MockZipHandler(() => zip));
        var targets = new List<ModTargetBuild>();
        foreach (string variant in new[] { "root", "bin" })
        {
            string root = Path.Combine(testRoot, "vise-online", variant);
            string loader = variant == "bin" ? Path.Combine(root, "bin") : root;
            Directory.CreateDirectory(loader);
            File.WriteAllText(Path.Combine(loader, "vise_core.dll"), "VISE");
            targets.Add(new ModTargetBuild("demo/" + variant, "v1", "default", root, "game.exe"));
        }
        var result = LauncherWorkshopStore.SyncModAcrossReposAsync(item, targets, [], null, CancellationToken.None,
            registry: registry, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Assert(result.Ok && result.InstalledCount == 2, result.Summary);
        foreach (var target in targets)
        {
            string root = target.Directory;
            string loader = target.Repo == "demo/bin" ? Path.Combine(root, "bin") : root;
            string plugins = Path.Combine(loader, "plugins");
            Assert(File.ReadAllText(Path.Combine(plugins, "modmee.asi")) == "entry"
                && File.ReadAllText(Path.Combine(plugins, "modmee_core", "modmee_core.dll")) == "core"
                && File.ReadAllText(Path.Combine(plugins, "modmee_core", "controls.json")) == "{}", "plugin tree mismatch");
            Assert(File.ReadAllText(Path.Combine(loader, "vise_core.dll")) == "VISE"
                && Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 4, "unexpected files outside plugins/");
            var record = registry.FindForTarget("mod", item.Id, target.Repo, root);
            Assert(record?.InstallLayout == "vise-plugins" && record.Files.Count == 3, "incomplete VISE ledger");
        }
    });

    Check("VISE local ZIP upgrades keep a stable identity, disabled state, settings and neighboring plugins", () =>
    {
        string root = Path.Combine(testRoot, "vise-local");
        string plugins = Path.Combine(root, "bin", "plugins");
        Directory.CreateDirectory(plugins);
        string marker = Path.Combine(root, "bin", "vise_core.dll");
        string neighbor = Path.Combine(plugins, "other.asi");
        string settings = Path.Combine(plugins, "modmee_core", "settings.ini");
        string entry = Path.Combine(plugins, "modmee.asi");
        File.WriteAllText(marker, "VISE");
        File.WriteAllText(neighbor, "unrelated");
        var target = new ModTargetBuild("demo/local", "v1", "default", root, "game.exe");
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-local.json"));
        WorkshopInstalledRecord Import(string version)
        {
            string zip = Path.Combine(testRoot, $"ModmeeCharacterEditor-{version}.zip");
            File.WriteAllBytes(zip, CreateZipBytes(
                ("plugins/modmee.asi", Encoding.UTF8.GetBytes(version)),
                ("plugins/modmee_core/modmee_core.dll", "core"u8.ToArray())));
            var installed = LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: registry, runningProcessChecker: _ => null);
            Assert(installed.Ok, installed.Summary);
            return registry.Load().Single();
        }
        var first = Import("1.0");
        Assert(first.InstallLayout == "vise-plugins" && File.ReadAllText(entry) == "1.0", "local VISE detection failed");
        File.WriteAllText(settings, "personal");
        Assert(LauncherWorkshopStore.SetModEnabled(first, false, registry, _ => null).Ok, "disable failed");
        var updated = Import("1.1");
        Assert(first.Id == updated.Id && !updated.Enabled, "update changed the local ID or enabled the plugin");
        Assert(!File.Exists(entry) && File.ReadAllText(entry + ".disabled") == "1.1", "disabled entry did not update");
        Assert(LauncherWorkshopStore.UninstallModRecord(updated, registry, _ => null).Ok, "uninstall failed");
        Assert(!File.Exists(entry + ".disabled") && !File.Exists(entry) && registry.Load().Count == 0, "entry or ledger left behind");
        Assert(File.ReadAllText(settings) == "personal" && File.ReadAllText(neighbor) == "unrelated"
            && File.ReadAllText(marker) == "VISE" && Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 3,
            "uninstall must preserve user files, other plugins and VISE itself");
    });

    Check("VISE migration validates the new loader and remaps a disabled plugin from bin to root", () =>
    {
        string oldDir = Path.Combine(testRoot, "vise-migrate-v1");
        string newDir = Path.Combine(testRoot, "vise-migrate-v2");
        Directory.CreateDirectory(Path.Combine(oldDir, "bin"));
        Directory.CreateDirectory(newDir);
        File.WriteAllText(Path.Combine(oldDir, "bin", "vise_core.dll"), "VISE");
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-migration.json"));
        var target = new ModTargetBuild("demo/vise", "v1", "default", oldDir, "game.exe");
        string zip = Path.Combine(testRoot, "migration.zip");
        File.WriteAllBytes(zip, CreateZipBytes(("plugins/demo.asi", "entry"u8.ToArray()), ("scripts/main.luau", [1])));
        var result = LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: reg, runningProcessChecker: _ => null);
        Assert(result.Ok && LauncherWorkshopStore.SetModEnabled(reg.Load().Single(), false, reg, _ => null).Ok, "setup failed");
        var build = new InstalledBuild { Repo = target.Repo, Version = "v2", BuildId = "default", Directory = newDir, FileName = "game.exe" };
        var skipped = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(build, reg, _ => null);
        Assert(skipped.SkippedCount == 1 && !Directory.EnumerateFileSystemEntries(newDir).Any(), "missing VISE must block migration");
        File.WriteAllText(Path.Combine(newDir, "vise_core.dll"), "VISE");
        var migrated = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(build, reg, _ => null);
        Assert(migrated.MigratedCount == 1 && File.Exists(Path.Combine(newDir, "plugins", "demo.asi.disabled")) &&
            File.Exists(Path.Combine(newDir, "scripts", "main.luau.disabled")), "incorrect migration");
        var record = reg.Load().Single(r => r.InstalledPath == newDir);
        Assert(LauncherWorkshopStore.SetModEnabled(record, true, reg, _ => null).Ok, "enable after migration");
        string plugin = Path.Combine(newDir, "plugins", "demo.asi");
        File.WriteAllText(plugin, "replacement");
        Assert(!LauncherWorkshopStore.SetModEnabled(record, false, reg, _ => null).Ok,
            "toggle must not rename a replacement file");
        Assert(!LauncherWorkshopStore.UninstallModRecord(reg.Load().Single(r => r.InstalledPath == newDir), reg, _ => null).Ok &&
            reg.Load().Any(r => r.InstalledPath == newDir) && File.ReadAllText(plugin) == "replacement",
            "uninstall lost the record or removed an unowned replacement");
    });

    Check("VISE rejects unsafe ZIP paths and restores an old version when an update fails midway", () =>
    {
        string root = Path.Combine(testRoot, "vise-rollback");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "vise_core.dll"), "VISE");
        var reg = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-rollback.json"));
        var target = new ModTargetBuild("demo/rollback", "v1", "default", root, "game.exe");
        string zip = Path.Combine(testRoot, "rollback.zip");
        bool Import(params (string, byte[])[] files)
        {
            File.WriteAllBytes(zip, CreateZipBytes(files));
            return LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: reg, runningProcessChecker: _ => null).Ok;
        }
        Assert(Import(("plugins/demo.asi", "old"u8.ToArray())), "setup failed");
        var original = reg.Load().Single();
        string plugin = Path.Combine(root, "plugins", "demo.asi");
        foreach (string invalid in new[] { "plugins/../outside.dll", "plugins/demo.asi/child.txt", "plugins/DEMO.ASI" })
        {
            Assert(!Import(("plugins/demo.asi", "new"u8.ToArray()), (invalid, "bad"u8.ToArray())), "bad entry accepted");
            Assert(File.ReadAllText(plugin) == "old" && reg.Load().Single().Sha256 == original.Sha256, "old installation lost");
        }
    });

    Check("VISE local import refuses missing or ambiguous loaders and unowned file conflicts before any writes", () =>
    {
        string zip = Path.Combine(testRoot, "vise-blocked.zip");
        File.WriteAllBytes(zip, CreateZipBytes(("plugins/demo.asi", "plugin"u8.ToArray()),
            ("plugins/demo/core.dll", "new"u8.ToArray())));
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "vise-blocked.json"));
        foreach (string variant in new[] { "missing", "ambiguous", "conflict" })
        {
            string root = Path.Combine(testRoot, "vise-blocked", variant);
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            string conflict = Path.Combine(root, "plugins", "demo", "core.dll");
            if (variant != "missing") File.WriteAllText(Path.Combine(root, "vise_core.dll"), "VISE");
            if (variant == "ambiguous") File.WriteAllText(Path.Combine(root, "bin", "vise_core.dll"), "VISE");
            if (variant == "conflict")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(conflict)!);
                File.WriteAllText(conflict, "unowned");
            }
            var target = new ModTargetBuild("demo/" + variant, "v1", "default", root, "game.exe");
            int before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
            var result = LauncherWorkshopStore.ImportLocalModToRepos(zip, [target], registry: registry, runningProcessChecker: _ => null);
            Assert(!result.Ok && registry.Load().Count == 0, $"unsafe VISE import accepted: {variant}");
            Assert(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == before
                && (variant != "conflict" || File.ReadAllText(conflict) == "unowned"), $"files changed on failure: {variant}");
        }
    });

    Check("Dependency chain resolution orders dependencies topologically, deduplicates diamonds, and guards cycles", () =>
    {
        WorkshopItem MakeMod(string id, params string[] deps) => new(
            Id: id, Kind: "mod", PackageMode: "mod-package", Version: "1.0.0", MinLauncherVersion: "0.3.0",
            Author: "Dev", Titles: new Dictionary<string, string> { ["en"] = id },
            Descriptions: new Dictionary<string, string>(), Categories: [], TargetRepos: [], Capabilities: [], Tags: [],
            SourceUrl: null, PackageUrl: $"https://dl.ramirinko.top/mods/{id}.zip", PackageSha256: null,
            SizeBytes: 100, Downloads: 0, Featured: false, PublishedAt: string.Empty, Changelog: string.Empty,
            Dependencies: deps);

        // Diamond + already-installed leaf: A -> B, C; B -> D, E; C -> D (E already installed)
        var modD = MakeMod("mod.d");
        var modE = MakeMod("mod.e");
        var modB = MakeMod("mod.b", "mod.d", "mod.e");
        var modC = MakeMod("mod.c", "mod.d");
        var modA = MakeMod("mod.a", "mod.b", "mod.c", "mod.missing");
        var catalog = new[] { modA, modB, modC, modD, modE };
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mod.e" };

        var plan = LauncherWorkshopCatalogParser.ResolveDependencies(modA, catalog, installed);
        Assert(!plan.CycleDetected, "diamond graph is not a cycle");
        Assert(plan.UnresolvedDependencyIds.Count == 1 && plan.UnresolvedDependencyIds[0] == "mod.missing", "missing dep should be reported");
        var orderIds = plan.OrderedInstallList.Select(i => i.Id).ToList();
        Assert(orderIds.Count == 4, $"expected 4 items in order (D,B,C,A), got {string.Join(",", orderIds)}");
        Assert(orderIds[0] == "mod.d" && orderIds[^1] == "mod.a", $"topological order invalid: {string.Join(",", orderIds)}");
        Assert(!orderIds.Contains("mod.e"), "already-installed dependency must be skipped");

        // Cycle: X -> Y -> Z -> X
        var modX = MakeMod("mod.x", "mod.y");
        var modY = MakeMod("mod.y", "mod.z");
        var modZ = MakeMod("mod.z", "mod.x");
        var cyclePlan = LauncherWorkshopCatalogParser.ResolveDependencies(modX, [modX, modY, modZ], new HashSet<string>());
        Assert(cyclePlan.CycleDetected && cyclePlan.CycleIds.Contains("mod.x"), "cycle must be detected and broken safely");
        Assert(cyclePlan.OrderedInstallList.Count == 3 && cyclePlan.OrderedInstallList[^1].Id == "mod.x",
            $"cycle install list invalid: {string.Join(",", cyclePlan.OrderedInstallList.Select(i => i.Id))}");

        // Plugin dependency: included with Kind == "plugin" when missing, skipped when already installed
        var pluginDep = MakeMod("plugin.bridge") with { Kind = "plugin", PackageMode = "code-plugin" };
        var modWithPluginDep = MakeMod("mod.needs.plugin", "plugin.bridge");
        var missingPluginPlan = LauncherWorkshopCatalogParser.ResolveDependencies(
            modWithPluginDep, [pluginDep, modWithPluginDep], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert(missingPluginPlan.MissingDependencies.Count == 1 && missingPluginPlan.MissingDependencies[0].Kind == "plugin",
            "missing plugin dependency must preserve Kind=plugin");
        var satisfiedPluginPlan = LauncherWorkshopCatalogParser.ResolveDependencies(
            modWithPluginDep, [pluginDep, modWithPluginDep], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "plugin.bridge" });
        Assert(satisfiedPluginPlan.MissingDependencies.Count == 0, "installed plugin dependency must be skipped");
    });

    Check("appdata-mods install, layout-aware MatchesTargetBuild, and uninstall work across version directories", () =>
    {
        byte[] zipBytes = CreateZipBytes(("mods/shared-hud.dll", Encoding.ASCII.GetBytes("MZ-APPDATA-HUD")));
        using var http = new HttpClient(new MockZipHandler(() => zipBytes));
        string regPath = Path.Combine(testRoot, "appdata-mods-installed.json");
        var reg = new LauncherWorkshopRegistry(regPath);

        string larpV1Dir = Path.Combine(testRoot, "appdata-test", "larp-v1");
        string larpV2Dir = Path.Combine(testRoot, "appdata-test", "larp-v2");
        string vodkaDir = Path.Combine(testRoot, "appdata-test", "vodka-v1");
        Directory.CreateDirectory(larpV1Dir);
        Directory.CreateDirectory(larpV2Dir);
        Directory.CreateDirectory(vodkaDir);

        var appDataItem = new WorkshopItem(
            Id: "community.appdata-hud",
            Kind: "mod",
            PackageMode: "mod-package",
            Version: "1.0.0",
            MinLauncherVersion: "0.3.0",
            Author: "Dev",
            Titles: new Dictionary<string, string> { ["en"] = "AppData HUD" },
            Descriptions: new Dictionary<string, string>(),
            Categories: [],
            TargetRepos: ["gamingwithhomie/larp"],
            Capabilities: [],
            Tags: [],
            SourceUrl: null,
            PackageUrl: "https://dl.ramirinko.top/workshop/mods/community.appdata-hud/1.0.0/hud.zip",
            PackageSha256: Sha256Hex(zipBytes),
            SizeBytes: zipBytes.Length,
            Downloads: 0,
            Featured: false,
            PublishedAt: string.Empty,
            Changelog: string.Empty,
            InstallLayout: "appdata-mods");

        var larpBuildV1 = new ModTargetBuild("gamingwithhomie/larp", "v1", "default", larpV1Dir, "larp.exe");
        var larpBuildV2 = new ModTargetBuild("gamingwithhomie/larp", "v2", "default", larpV2Dir, "larp.exe");
        var vodkaBuild = new ModTargetBuild("skuza-oss/vodka", "v1", "default", vodkaDir, "vodka.exe");

        var installRes = LauncherWorkshopStore.SyncModAcrossReposAsync(
            appDataItem, [larpBuildV1], [], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Assert(installRes.Ok && installRes.InstalledCount == 1, $"appdata-mods install failed: {installRes.Summary}");

        var rec = reg.FindAll("mod", "community.appdata-hud").Single();
        string expectedAppDataDir = LauncherWorkshopStore.ResolveAppDataModsDir("gamingwithhomie/larp", "community.appdata-hud");
        Assert(LauncherWorkshopRegistry.SameNormalizedPath(rec.InstalledPath, expectedAppDataDir),
            $"expected InstalledPath {expectedAppDataDir}, got {rec.InstalledPath}");
        Assert(File.Exists(Path.Combine(expectedAppDataDir, "shared-hud.dll")), "appdata-mods dll must exist");
        Assert(LauncherWorkshopStore.MatchesTargetBuild(rec, larpBuildV1), "MatchesTargetBuild must match larp v1 build");
        Assert(LauncherWorkshopStore.MatchesTargetBuild(rec, larpBuildV2), "MatchesTargetBuild must match larp v2 build (shared appdata-mods)");
        Assert(!LauncherWorkshopStore.MatchesTargetBuild(rec, vodkaBuild), "MatchesTargetBuild must NOT match a different repo");

        // Uninstall cleanly via SyncModAcrossReposAsync
        var removeRes = LauncherWorkshopStore.SyncModAcrossReposAsync(
            appDataItem, [], [rec], null, CancellationToken.None,
            registry: reg, httpClientOverride: http, runningProcessChecker: _ => null).GetAwaiter().GetResult();
        Assert(removeRes.Ok && removeRes.UninstalledCount == 1, $"appdata-mods uninstall failed: {removeRes.Summary}");
        Assert(!File.Exists(Path.Combine(expectedAppDataDir, "shared-hud.dll")), "appdata-mods dll must be removed on uninstall");
        Assert(reg.FindAll("mod", "community.appdata-hud").Count == 0, "appdata-mods ledger record must be removed");
    });

    Check("local mods: .dll can be disabled/renamed and re-enabled without touching content", () =>
    {
        string mods = Path.Combine(testRoot, "local-mods-toggle");
        Directory.CreateDirectory(mods);
        string dll = Path.Combine(mods, "trainer.dll");
        File.WriteAllBytes(dll, [1, 2, 3]);

        var disable = LauncherLocalMods.SetEnabled(mods, dll, false, runningProcessChecker: _ => null);
        Assert(disable.Ok, $"disable failed: {disable.Message}");
        Assert(!File.Exists(dll) && File.Exists(dll + ".disabled"), "disabling renames the dll");

        var enable = LauncherLocalMods.SetEnabled(mods, dll + ".disabled", true, runningProcessChecker: _ => null);
        Assert(enable.Ok, $"enable failed: {enable.Message}");
        Assert(File.Exists(dll) && !File.Exists(dll + ".disabled"), "enabling restores the original name");
        Assert(File.ReadAllBytes(dll).SequenceEqual(new byte[] { 1, 2, 3 }), "dll content must be untouched");
    });

    Check("local mods: .dll and .asi toggle; other files and outside paths are refused", () =>
    {
        string mods = Path.Combine(testRoot, "local-mods-guard");
        Directory.CreateDirectory(mods);
        string ini = Path.Combine(mods, "trainer.ini");
        File.WriteAllText(ini, "x");
        var nonDll = LauncherLocalMods.SetEnabled(mods, ini, false, runningProcessChecker: _ => null);
        Assert(!nonDll.Ok, "ini must not toggle");

        string asi = Path.Combine(mods, "script.asi");
        File.WriteAllBytes(asi, [5]);
        var asiDisable = LauncherLocalMods.SetEnabled(mods, asi, false, runningProcessChecker: _ => null);
        Assert(asiDisable.Ok && File.Exists(asi + ".disabled"), "asi must rename to .asi.disabled");
        var asiEnable = LauncherLocalMods.SetEnabled(mods, asi + ".disabled", true, runningProcessChecker: _ => null);
        Assert(asiEnable.Ok && File.Exists(asi) && !File.Exists(asi + ".disabled"), "asi must restore its name");

        string outside = Path.Combine(testRoot, "outside.dll");
        File.WriteAllBytes(outside, [0]);
        var escape = LauncherLocalMods.SetEnabled(mods, outside, false, runningProcessChecker: _ => null);
        Assert(!escape.Ok, "path outside the mods root must be refused");

        var missing = LauncherLocalMods.Remove(mods, Path.Combine(mods, "nope.dll"), runningProcessChecker: _ => null);
        Assert(!missing.Ok, "missing target must be refused");

        var rootItself = LauncherLocalMods.Remove(mods, mods, runningProcessChecker: _ => null);
        Assert(!rootItself.Ok, "the mods root itself must not be deleted");
        Assert(Directory.Exists(mods), "mods root must still exist");
    });

    Check("local mods: only .dll/.asi/.zip count as list entries", () =>
    {
        Assert(LauncherLocalMods.IsModFileName("a.dll"), "dll must be listed");
        Assert(LauncherLocalMods.IsModFileName("a.dll.disabled"), "disabled dll must be listed");
        Assert(LauncherLocalMods.IsModFileName("a.asi"), "asi plugin must be listed");
        Assert(LauncherLocalMods.IsModFileName("a.asi.disabled"), "disabled asi must be listed");
        Assert(LauncherLocalMods.IsModFileName("pack.zip"), "zip mod package must be listed");
        foreach (string hidden in new[] { "a.ini", "a.log", "a.dll.enbak", "readme.md", "a.txt" })
            Assert(!LauncherLocalMods.IsModFileName(hidden), $"{hidden} must be hidden from the mod list");
    });

    Check("local mods: disable-all/enable-all flips every .dll/.asi and leaves other entries", () =>
    {
        string mods = Path.Combine(testRoot, "local-mods-batch");
        Directory.CreateDirectory(mods);
        File.WriteAllBytes(Path.Combine(mods, "a.dll"), [1]);
        File.WriteAllBytes(Path.Combine(mods, "b.dll"), [2]);
        File.WriteAllBytes(Path.Combine(mods, "c.ini"), [3]);
        File.WriteAllBytes(Path.Combine(mods, "d.dll.disabled"), [4]);

        var disable = LauncherLocalMods.SetAllEnabled(mods, false, runningProcessChecker: _ => null);
        Assert(disable.Ok && disable.Changed == 2, $"batch disable: {disable.Message}");
        Assert(File.Exists(Path.Combine(mods, "a.dll.disabled")) && File.Exists(Path.Combine(mods, "b.dll.disabled")),
            "every enabled dll must be renamed");
        Assert(File.Exists(Path.Combine(mods, "d.dll.disabled")), "already-disabled dll stays as is");
        Assert(File.Exists(Path.Combine(mods, "c.ini")), "non-dll entries must be untouched");

        var enable = LauncherLocalMods.SetAllEnabled(mods, true, runningProcessChecker: _ => null);
        Assert(enable.Ok && enable.Changed == 3, $"batch enable: {enable.Message}");
        Assert(File.Exists(Path.Combine(mods, "a.dll")) && File.Exists(Path.Combine(mods, "b.dll"))
               && File.Exists(Path.Combine(mods, "d.dll")), "every disabled dll must be restored");
    });

    Check("local mods: uninstall deletes files and folders; enable refuses to overwrite an existing name", () =>
    {
        string mods = Path.Combine(testRoot, "local-mods-remove");
        Directory.CreateDirectory(mods);
        string dll = Path.Combine(mods, "loop.dll");
        File.WriteAllBytes(dll, [1]);
        string folder = Path.Combine(mods, "SomeMod");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "x");

        File.WriteAllBytes(dll + ".disabled", [2]);
        var collision = LauncherLocalMods.SetEnabled(mods, dll + ".disabled", true, runningProcessChecker: _ => null);
        Assert(!collision.Ok, "enabling must not overwrite an existing enabled file");

        var removeFile = LauncherLocalMods.Remove(mods, dll, runningProcessChecker: _ => null);
        Assert(removeFile.Ok && !File.Exists(dll), $"file uninstall failed: {removeFile.Message}");

        var removeFolder = LauncherLocalMods.Remove(mods, folder, runningProcessChecker: _ => null);
        Assert(removeFolder.Ok && !Directory.Exists(folder), $"folder uninstall failed: {removeFolder.Message}");
    });

    Check("workshop catalog diagnostics: classify nested errors without logging exception messages", () =>
    {
        var reset = new HttpRequestException(HttpRequestError.SecureConnectionError, "private-url",
            new IOException("private-path", new SocketException((int)SocketError.ConnectionReset)));
        string detail = LauncherWorkshopCatalogTransport.DescribeFailure(reset);
        Assert(detail.Contains("SecureConnectionError") && detail.Contains("ConnectionReset") &&
            !detail.Contains("private-"), $"Unexpected TLS diagnostic: {detail}");
        var rejected = new HttpRequestException("private-url", null, HttpStatusCode.BadGateway);
        Assert(LauncherWorkshopCatalogTransport.DescribeFailure(rejected) == "HttpRequestException(HTTP 502)",
            "HTTP errors must retain their status without the raw message");
    });

    Check("workshop catalog transport: falls back across origins and persists local cache", () =>
    {
        string cacheFile = Path.Combine(testRoot, "cache", "workshop-extensions.json");
        const string validJson = """
            {
              "schemaVersion": 1,
              "updatedAt": "2026-12-22T12:00:00Z",
              "items": [
                {
                  "id": "community.fallback-test",
                  "kind": "mod",
                  "version": "1.0.0",
                  "titles": { "zh-CN": "回退测试" },
                  "descriptions": { "zh-CN": "测试多源回退" },
                  "package": {
                    "url": "https://dl.ramirinko.top/mods/test.zip",
                    "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    "sizeBytes": 123
                  }
                }
              ],
              "themeDownloads": { "theme.demo": 7 }
            }
            """;

        var seenHosts = new List<string>();
        var edge = new Uri($"https://{RepositoryDownloadRoutes.EdgeHost}/");
        using var directClient = new HttpClient(new RoutingWorkshopHandler(req =>
            {
                Assert(req.RequestUri == new Uri(edge, "/api/launcher/extensions") &&
                    req.Method == HttpMethod.Get && req.Content is null &&
                    req.Headers.Authorization is null && !req.Headers.Contains("Cookie"),
                    "Only an anonymous catalog GET may use the selected IP");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(validJson) };
            }));
        var direct = LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
            [edge, new Uri("https://vi.ramirinko.top")], directClient,
            TimeSpan.FromSeconds(8), null, null, CancellationToken.None).GetAwaiter().GetResult();
        Assert(direct.Items.Single().Id == "community.fallback-test", "IP catalog item did not load");

        var validators = new List<string?>();
        using var pooled = new CatalogHttpClient(new RoutingWorkshopHandler(request =>
        {
            Assert(request.Method == HttpMethod.Get, "CC and cold workshop requests use GET directly");
            validators.Add(request.Headers.IfNoneMatch.FirstOrDefault()?.Tag);
            if (validators.Count == 2)
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(validJson) };
            response.Headers.ETag = new("\"workshop\"");
            if (validators.Count == 4) response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }));
        void ReadShared(Uri origin, string version = "2.0.1")
        {
            var page = LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
                [origin], pooled, TimeSpan.FromSeconds(3), null, null, default, version).GetAwaiter().GetResult();
            Assert(page.Items.Single().Id == "community.fallback-test", "validated online catalog contents");
        }
        ReadShared(edge);
        ReadShared(edge);
        ReadShared(new Uri("https://vi.ramirinko.top"));
        ReadShared(edge, "2.0.2");
        ReadShared(edge, "2.0.2");
        pooled.DefaultRequestHeaders.Authorization = new("Bearer", "fixture");
        ReadShared(edge);
        pooled.DefaultRequestHeaders.Authorization = null;
        ReadShared(edge);
        Assert(validators.SequenceEqual([null, "\"workshop\"", null, null, null, null, "\"workshop\""]),
            "workshop validates 304, isolates origin, client version and authorized requests, honours no-store");

        int mainRequests = 0;
        using var mainClient = new CatalogHttpClient(new RoutingWorkshopHandler(request =>
        {
            int n = ++mainRequests;
            bool probe = n is 2 or 3 or 5 or 7;
            Assert(request.Method == (probe ? HttpMethod.Head : HttpMethod.Get) &&
                request.Headers.UserAgent.ToString() == "LauncherVI/2.0.1", "workshop HEAD uses the same launcher variant");
            Assert(n is 1 or 8 ? !request.Headers.IfNoneMatch.Any() :
                request.Headers.IfNoneMatch.Single().ToString() == "W/\"workshop\"", "preserve weak workshop ETag");
            if (n == 3) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            if (n == 5) return new HttpResponseMessage(HttpStatusCode.OK);
            if (n is 4 or 8) return new HttpResponseMessage(HttpStatusCode.NotModified);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(probe ? "" : validJson) };
            response.Headers.ETag = new(n == 7 ? "\"changed\"" : "\"workshop\"", isWeak: true);
            return response;
        }));
        void ReadMain()
        {
            var page = LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
                [new Uri("https://vi.ramirinko.top")], mainClient, TimeSpan.FromSeconds(3), null, null,
                default, "2.0.1").GetAwaiter().GetResult();
            Assert(page.Items.Count == 1, "validated main workshop body");
        }
        ReadMain();
        ReadMain();
        Assert(mainRequests == 2, "matching weak HEAD saves a GET");
        ReadMain();
        ReadMain();
        Assert(mainRequests == 6, "unsupported HEAD and missing ETag each fall back to GET");
        try { ReadMain(); Assert(false, "unconditional 304 cannot confirm a changed catalog"); }
        catch (HttpRequestException) { Assert(mainRequests == 8, "changed HEAD requires a full response"); }

        int step = 0;
        using var malformed = new CatalogHttpClient(new RoutingWorkshopHandler(request =>
        {
            step++;
            Assert(step == 1 ? !request.Headers.IfNoneMatch.Any() : request.Headers.IfNoneMatch.Single().Tag == "\"good\"",
                "bad responses cannot replace the previously parsed validator");
            var response = new HttpResponseMessage(step is 2 or 4 ? HttpStatusCode.NotModified : HttpStatusCode.OK)
                { Content = new StringContent(step == 3 ? "<invalid>" : validJson) };
            response.Headers.ETag = new(step is 2 or 3 ? "\"bad\"" : "\"good\"");
            return response;
        }));
        for (int index = 1; index <= 4; index++)
        {
            try
            {
                var page = LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
                    [edge], malformed, TimeSpan.FromSeconds(3), null, null, default).GetAwaiter().GetResult();
                Assert(index is 1 or 4 && page.Items.Count == 1, "reject mismatched 304 and malformed catalog");
            }
            catch (HttpRequestException) when (index is 2 or 3) { }
        }

        var origins = new[]
        {
            new Uri("https://vi.ramirinko.top"),
            new Uri("https://vix.ramirinko.top"),
            new Uri("https://vi.ramirinko.cc"),
        };

        using var fallbackClient = new HttpClient(new RoutingWorkshopHandler(req =>
            {
                string host = req.RequestUri!.Host;
                seenHosts.Add(host);
                if (host == "vi.ramirinko.top")
                    throw new TaskCanceledException("Simulated 8s timeout on primary origin.");
                if (host == "vix.ramirinko.top")
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(validJson, Encoding.UTF8, "application/json"),
                };
            }));
        var result = LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
            origins, fallbackClient,
            TimeSpan.FromSeconds(8),
            cacheFile,
            onAttemptFailed: null,
            CancellationToken.None).GetAwaiter().GetResult();

        Assert(seenHosts.SequenceEqual(["vi.ramirinko.top", "vix.ramirinko.top", "vi.ramirinko.cc"]),
            $"unexpected origin attempt order: {string.Join(", ", seenHosts)}");
        Assert(result.Items.Count == 1 && result.Items[0].Id == "community.fallback-test", "fallback did not parse item");
        Assert(result.ThemeDownloads.TryGetValue("theme.demo", out int td) && td == 7, "fallback did not parse themeDownloads");
        Assert(File.Exists(cacheFile), "successful fetch must write local cache file");

        // All origins fail -> throws HttpRequestException listing attempted hosts, and cache can still be read back.
        bool threw = false;
        string errorMessage = string.Empty;
        try
        {
            using var deadClient = new HttpClient(new RoutingWorkshopHandler(_ => throw new HttpRequestException("offline")));
            LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
                origins, deadClient,
                TimeSpan.FromSeconds(8),
                cacheFile,
                onAttemptFailed: null,
                CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (HttpRequestException ex)
        {
            threw = true;
            errorMessage = ex.Message;
        }
        Assert(threw && errorMessage.Contains("vi.ramirinko.top") && errorMessage.Contains("vi.ramirinko.cc"),
            $"expected summary error with attempted hosts, got: {errorMessage}");

        Assert(LauncherWorkshopCatalogTransport.TryReadExtensionsCache(cacheFile, out var cachedItems, out var cachedDownloads, out var cachedUpdatedAt),
            "cache read failed after all-origin failure");
        Assert(cachedItems.Count == 1 && cachedItems[0].Id == "community.fallback-test" && cachedUpdatedAt == "2026-12-22T12:00:00Z",
            "cached catalog contents mismatch");
        Assert(cachedDownloads.TryGetValue("theme.demo", out int ctd) && ctd == 7, "cached themeDownloads mismatch");
        File.WriteAllText(cacheFile, validJson, Encoding.UTF8);
        Assert(LauncherWorkshopCatalogTransport.TryReadExtensionsCache(cacheFile, out _, out _, out _),
            "Read older extension caches with UTF-8 preamble");
        using (var file = File.OpenWrite(cacheFile)) file.SetLength(8 * 1024 * 1024 + 1);
        Assert(!LauncherWorkshopCatalogTransport.TryReadExtensionsCache(cacheFile, out _, out _, out _),
            "Discard oversized extension cache");

        // Caller cancellation must stop immediately without probing fallback origins.
        var cancelSeen = new List<string>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceled = false;
        try
        {
            using var canceledClient = new HttpClient(new RoutingWorkshopHandler(req =>
                {
                    cancelSeen.Add(req.RequestUri!.Host);
                    throw new OperationCanceledException(cts.Token);
                }));
            LauncherWorkshopCatalogTransport.FetchExtensionsFromOriginsAsync(
                origins, canceledClient,
                TimeSpan.FromSeconds(8),
                cacheFile,
                onAttemptFailed: null,
                cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        Assert(canceled && cancelSeen.Count <= 1, "caller cancellation must not continue probing fallback origins");
    });

}
finally
{
    try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true); } catch { }
}

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

sealed class MockZipHandler(Func<byte[]> payloadFactory) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] data = payloadFactory();
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data),
        };
        response.Content.Headers.ContentLength = data.Length;
        return Task.FromResult(response);
    }
}

sealed class RoutingWorkshopHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(responder(request));
    }
}
