using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

internal static class ModSyncChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        var reg = new LauncherWorkshopRegistry(Path.Combine(root, "mod-sync.json"));
        ModTargetBuild Build(string id, string repo = "test/sync")
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "sync", id)).FullName;
            File.WriteAllText(Path.Combine(dir, "game.exe"), "test");
            var b = LauncherInstalledBuilds.Record(new InstalledBuild { Directory = dir, FileName = "game.exe",
                SizeBytes = 4, Version = id, Repo = repo, BuildId = "default" });
            return new(b.Repo, b.Version, b.BuildId, dir, b.FileName);
        }

        var source = Build("one");
        var dest = Build("two");
        var other = Build("three", "other/sync");
        var catalog = new List<WorkshopItem>();
        byte[] archive = [];
        int requests = 0;
        using var http = new HttpClient(new MockZipHandler(() => { requests++; return archive; }));
        const string nativeId = "community.jf-pc-native-controls";
        WorkshopInstalledRecord Install(string name, params string[] deps)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            using (var member = zip.CreateEntry(name == nativeId ? "native_input.dll" : name + ".dll").Open()) member.WriteByte(1);
            archive = stream.ToArray();
            var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
            {
                items = new[] { new { id = name, kind = "mod", packageMode = "mod-package", version = "1.0",
                    installLayout = "mods-dir", package = new { url = "workshop/" + name + ".zip",
                        sha256 = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant(), sizeBytes = archive.Length } } }
            })).Items.Single() with { Dependencies = deps };
            catalog.Add(item);
            var result = LauncherWorkshopStore.SyncModAcrossReposAsync(item, [source], [], null, default, reg, http,
                _ => null).GetAwaiter().GetResult();
            Require(result.Ok, result.Summary);
            return Lookup(source, name)!;
        }
        WorkshopInstalledRecord? Lookup(ModTargetBuild build, string id) => reg.Load().SingleOrDefault(r =>
            r.Id == id && LauncherWorkshopStore.MatchesTargetBuild(r, build));
        IReadOnlyList<ModSyncStep> Plan(WorkshopInstalledRecord[] selected, params ModTargetBuild[] targets) =>
            LauncherWorkshopStore.PlanModSync(selected, targets, catalog, "en", reg);
        IReadOnlyList<ModSyncResult> RunSteps(IReadOnlyList<ModSyncStep> plan, bool cancel = false) =>
            LauncherWorkshopStore.RunModSyncAsync(plan, null, new CancellationToken(cancel), "en", reg, http, _ => null)
                .GetAwaiter().GetResult();

        var dep = Install("community.sync-loader");
        var child = Install("community.sync-child", dep.Id);
        var spare = Install("community.sync-spare");
        var second = Install("community.sync-second", dep.Id);
        int before = requests;
        var plan = Plan([child, second], dest, other, dest);
        Require(plan.Count == 6 && plan[0].IsDependency && plan[3].IsDependency &&
            plan.All(s => s.Action == "install" && s.Id != spare.Id), "dependencies or deduplication");
        Require(RunSteps(plan, true).Count == 0 && Lookup(dest, child.Id) == null, "cancelled preview mutated target");
        var applied = RunSteps(plan);
        Require(applied.Count == 6 && applied.All(r => r.Ok), string.Join(" / ", applied.Select(r => r.Message)));
        Require(requests == before && Lookup(other, child.Id) != null && Lookup(dest, spare.Id) == null, "cache or selection");
        Require(RunSteps(plan).All(r => !r.Ok) && Plan([child, dep], dest).All(s => !s.CanApply), "stale install or no-op");
        Require(Plan([spare, Lookup(dest, child.Id)!], other).All(s => !s.CanApply), "mixed source");
        Require(!Plan([spare], source).Single().CanApply, "same target");

        var file = Path.Combine(dest.Directory, "mods", child.Id + ".dll");
        string config = Path.ChangeExtension(file, "ini");
        File.WriteAllText(config, "player settings");
        File.Delete(file);
        plan = Plan([child], dest);
        Require(plan.Single().Action == "repair" && RunSteps(plan).Single().Ok && File.Exists(file) &&
            File.ReadAllText(config) == "player settings", "repair did not preserve settings");
        File.Delete(Path.Combine(dest.Directory, "mods", dep.Id + ".dll"));
        File.Delete(file);
        plan = Plan([child], dest);
        Require(plan is [{ IsDependency: true, Action: "repair" }, { Action: "repair" }] &&
            RunSteps(plan).All(r => r.Ok) && File.Exists(file), "missing prerequisite not restored");
        File.WriteAllText(file, "not the package");
        Require(!Plan([child], dest).Single().CanApply && File.ReadAllText(file) == "not the package", "changed files");
        plan = Plan([spare], dest);
        var occupied = Path.Combine(dest.Directory, "mods", spare.Id + ".dll");
        File.WriteAllText(occupied, "mine");
        Require(!Plan([spare], dest).Single().CanApply &&
            !RunSteps(plan).Single().Ok && File.ReadAllText(occupied) == "mine" &&
            Lookup(dest, spare.Id) == null, "unowned destination overwritten");

        Require(LauncherWorkshopStore.SetModEnabled(spare, false, reg, _ => null).Ok, "disable fixture");
        var off = Lookup(source, spare.Id)!;
        plan = Plan([off], other);
        Require(!plan.Single().Enabled && RunSteps(plan).Single().Ok && !Lookup(other, spare.Id)!.Enabled &&
            File.Exists(Path.Combine(other.Directory, "mods", spare.Id + ".dll.disabled")), "disabled install");
        Require(LauncherWorkshopStore.SetModEnabled(off, true, reg, _ => null).Ok, "enable fixture");
        plan = Plan([Lookup(source, spare.Id)!], other);
        Require(plan.Single().Action == "enable" && RunSteps(plan).Single().Ok && Lookup(other, spare.Id)!.Enabled,
            "toggle target");

        var fresh = Build("four");
        var localFile = Path.Combine(root, "mod-sync-local.dll");
        File.WriteAllText(localFile, "sample");
        Require(LauncherWorkshopStore.ImportLocalModToRepos(localFile, [source], registry: reg,
            runningProcessChecker: _ => null).Ok, "local import fixture");
        var local = reg.Load().Single(r => r.SourceType == "local");
        Require(!Plan([local], other).Single().CanApply && RunSteps(Plan([local], fresh)).Single().Ok &&
            Lookup(fresh, local.Id)?.SourceType == "local", "local build boundary");

        var native = Install(nativeId);
        static string NativeDir(ModTargetBuild build) => Path.Combine(build.Directory, "mods", "native-input");
        Directory.CreateDirectory(NativeDir(source));
        Directory.CreateDirectory(NativeDir(other));
        string[] preferences = ["native-bindings.ini", "bindings.ini", "native-input.ini"];
        foreach (string ini in preferences)
            File.WriteAllText(Path.Combine(NativeDir(source), ini), "Profile=" + ini);
        File.WriteAllText(Path.Combine(NativeDir(source), "native-input.log"), "diagnostics");
        File.WriteAllText(Path.Combine(NativeDir(other), "bindings.ini"), "Profile=existing");
        var synced = RunSteps(Plan([native], dest, other));
        Require(synced.Count == 2 && synced.All(r => r.Ok), string.Join(" / ", synced.Select(r => r.Message)));
        foreach (var target in new[] { dest, other })
        {
            foreach (string ini in preferences)
            {
                string expected = target == other && ini == "bindings.ini" ? "Profile=existing" : "Profile=" + ini;
                Require(File.ReadAllText(Path.Combine(NativeDir(target), ini)) == expected, "sync preferences " + ini);
            }
            Require(!File.Exists(Path.Combine(NativeDir(target), "native-input.log")), "sync copied native input log");
        }

        var original = catalog[1];
        catalog[1] = original with { TargetRepos = ["unsupported/repo"] };
        Require(!Plan([child], fresh).Single().CanApply, "unsupported root left an orphan dependency");
        string sameRepoFile = Path.Combine(dest.Directory, "mods", child.Id + ".dll");
        File.Delete(sameRepoFile);
        File.Delete(Path.Combine(other.Directory, "mods", child.Id + ".dll"));
        Require(!Plan([child], other).Single().CanApply &&
            Plan([child], dest).Single().Action == "repair" && RunSteps(Plan([child], dest)).Single().Ok &&
            File.Exists(sameRepoFile), "legacy repair must require same repository and matching manifests");
        catalog[1] = original with { Version = "2.0" };
        Require(!Plan([child], fresh).Single().CanApply, "silent version change");
        catalog[1] = original;
        catalog[0] = catalog[0] with { Dependencies = [child.Id] };
        Require(!Plan([child], fresh).Single().CanApply, "cyclic dependencies");

        IReadOnlyList<ModSyncStep> Upgrade(WorkshopInstalledRecord mod, ModTargetBuild target) =>
            LauncherWorkshopStore.PlanModSync([mod], [target], catalog, "en", reg, allowNewerPackages: true);
        var isolated = Build("five", "other/sync");
        var oldNative = catalog.Single(i => i.Id == nativeId);
        int index = catalog.IndexOf(oldNative);
        catalog[index] = oldNative with { Version = "0.9" };
        Require(!Upgrade(native, fresh).Single().CanApply, "opt-in allowed a downgrade");
        catalog[index] = oldNative with { PackageSha256 = new string('a', 64) };
        Require(!Upgrade(native, fresh).Single().CanApply, "opt-in allowed a same-version repack");
        using (var stream = new MemoryStream())
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            using (var member = zip.CreateEntry("native_input.dll").Open()) member.WriteByte(2);
            archive = stream.ToArray();
        }
        catalog[index] = oldNative with { Version = "1.1", SizeBytes = archive.Length,
            PackageSha256 = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant() };
        Require(!Upgrade(native, isolated).Single().CanApply && !Upgrade(native, dest).Single().CanApply &&
            !Plan([native], fresh).Single().CanApply, "version opt-in escaped its scope");
        Directory.CreateDirectory(NativeDir(fresh));
        File.WriteAllText(Path.Combine(NativeDir(fresh), "bindings.ini"), "Profile=target");
        plan = Upgrade(native, fresh);
        Require(plan.Single().Message.Contains("1.0 → 1.1") && RunSteps(plan, true).Count == 0 &&
            Lookup(fresh, nativeId) == null, "version preview or cancellation");
        var originalSkip = LauncherWorkshopStore.IsModVersionSkipped;
        try
        {
            LauncherWorkshopStore.IsModVersionSkipped = (id, version) => id == nativeId && version == "1.1";
            int priorRequests = requests;
            Require(!Upgrade(native, fresh).Single().CanApply && !RunSteps(plan).Single().Ok &&
                requests == priorRequests && Lookup(fresh, nativeId) == null,
                "a skipped version must invalidate the preview before download");
        }
        finally { LauncherWorkshopStore.IsModVersionSkipped = originalSkip; }
        var upgraded = RunSteps(plan).Single();
        Require(upgraded.Ok && Lookup(fresh, nativeId)?.Version == "1.1" && Lookup(source, nativeId)?.Version == "1.0" &&
            File.ReadAllText(Path.Combine(NativeDir(fresh), "bindings.ini")) == "Profile=target" &&
            File.ReadAllText(Path.Combine(NativeDir(fresh), "native-input.ini")) == "Profile=native-input.ini" &&
            File.ReadAllText(Path.Combine(NativeDir(source), "bindings.ini")) == "Profile=bindings.ini",
            "newer package or settings preservation: " + upgraded.Message);
        Require(!Upgrade(native, fresh).Single().CanApply, "already upgraded target was replaced");
        catalog[1] = original with { Dependencies = [nativeId] };
        Require(Upgrade(child, fresh) is [{ Action: "install", IsDependency: false }],
            "healthy newer prerequisite must stay in place");
    }
}
