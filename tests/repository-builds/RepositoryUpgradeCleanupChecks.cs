using System.Security.Cryptography;
using LauncherVI.Engine;

internal static class RepositoryUpgradeCleanupChecks
{
    // The final plan reads protected paths after hashing both executables. Interleave a
    // competing write here without depending on file size, timers or a production hook.
    private sealed class LateProtection(string path, Action probe) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => index == 0 ? path : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<string> GetEnumerator()
        {
            probe();
            yield return path;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var settings = new LauncherSettings();
        const string repo = "test/upgrade";
        byte[] bytes = [1, 2, 3];
        InstalledBuild Register(string version, string id = "desktop")
        {
            string directory = settings.RepoDirFor(repo, version, id);
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "sample.exe"), bytes);
            return LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = repo, Version = version, BuildId = id, Directory = directory, FileName = "sample.exe",
                InstalledAt = DateTime.UtcNow.ToString("O"), SizeBytes = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            });
        }
        RepositoryVersion Version(InstalledBuild build) => new()
        {
            Name = build.Version, Builds = [new RepositoryBuild { Id = build.BuildId, Asset = new RepositoryBuildAsset
            { FileName = build.FileName, SizeBytes = build.SizeBytes, Sha256 = build.Sha256, AssetId = "sample" } }],
        };
        void Use(InstalledBuild build, string source = "repository") =>
            settings.Port = new(build.Version, build.Directory, build.FileName, source);
        var old = Register("2.4.0");
        var next = Register("3.1.0");
        var catalog = new RepositoryCatalog { Repositories = [new RepositoryRecord { Repo = repo, Versions = [Version(old), Version(next)] }] };
        RepositoryUpgradeCleanup? Capture(InstalledBuild build) => RepositoryUpgradeCleanup.Capture(settings, catalog, build);
        RepositoryUpgradeCleanup? Resolve() => RepositoryUpgradeCleanup.Resolve(settings, repo, LauncherInstalledBuilds.ReadForRemoval());
        Use(old);
        check(Capture(next) == null, "disabled by default");
        settings.Preferences["removeOld"] = "1";
        check(Capture(old) == null, "reinstall is not an upgrade");
        Use(next);
        check(Capture(old) == null, "downgrade is not an upgrade");
        Use(old, "adopt");
        check(Capture(next) == null, "adopted executable is not removable");
        Use(old, "build");
        check(Capture(next) == null, "source build is not removable");
        Use(old);
        var candidate = Capture(next) ?? throw new InvalidOperationException("missing upgrade candidate");
        Use(next);
        check(Resolve() == null && Directory.Exists(old.Directory), "unconfirmed or cancelled update leaves no pending action");
        settings.Preferences[RepositoryExtras.PreviousBuildKey] = candidate.Token;
        check(Resolve()?.CanRemove(settings) == true && Directory.Exists(old.Directory), "pending action alone never removes files");
        Use(old);
        check(Resolve() == null, "returning to previous version invalidates review");
        Use(next);
        settings.Preferences["removeOld"] = "0";
        check(Resolve() == null, "disabling invalidates review");
        settings.Preferences["removeOld"] = "1";
        var alternate = new InstalledBuild { Repo = repo, Version = old.Version, BuildId = "other", Directory = old.Directory + "-other" };
        check(RepositoryUpgradeCleanup.Resolve(settings, repo, [old, alternate, next]) == null, "same version with another build invalidates review");
        string original = next.InstalledAt;
        next.InstalledAt = "later";
        check(RepositoryUpgradeCleanup.Resolve(settings, repo, [old, next]) == null, "replaced current build invalidates review");
        next.InstalledAt = original;
        InstalledVersionSnapshot Snapshot(InstalledBuild build, bool current) => new(build.Version, build.Version, "", build.InstalledAt,
            [build.BuildId], [build.Directory], [], current, true);
        VersionRemovalPlan Plan(params string[] protect) => LauncherRepositoryRemoval.PlanVersionRemoval(repo,
            [Snapshot(old, false), Snapshot(next, true)], old.Version, [], [], false, true, false,
            LauncherPaths.DataDir, "", new RemovalProtection(settings.EffectivePortsDir, protect));
        check(!candidate.MatchesPlan(Plan(old.Directory)), "protected path blocks previous version deletion");
        var confirmed = Plan();
        check(candidate.MatchesPlan(confirmed), "exact old version only");
        async Task Reject(string message, VersionRemovalPlan? plan = null)
        {
            try { await candidate.ExecuteAsync(settings, plan ?? confirmed); check(false, message); }
            catch (IOException) { check(File.Exists(Path.Combine(old.Directory, old.FileName)) &&
                                       File.Exists(Path.Combine(next.Directory, next.FileName)), message); }
        }
        string player = Path.Combine(old.Directory, "player.ini");
        File.WriteAllText(player, "keep");
        await Reject("new player data after confirmation");
        check(File.ReadAllText(player) == "keep", "player data retained");
        File.Delete(player);
        string exe = Path.Combine(old.Directory, old.FileName);
        File.WriteAllBytes(exe, [9, 9, 9]);
        await Reject("same-size content change after confirmation");
        File.WriteAllBytes(exe, bytes);
        string currentExe = Path.Combine(next.Directory, next.FileName);
        File.WriteAllBytes(currentExe, [9, 9, 9]);
        await Reject("same-size change to current version preserves fallback");
        File.WriteAllBytes(currentExe, bytes);
        VersionRemovalPlan WithGuard(string path, Action probe) => confirmed with
        {
            DiskPlan = confirmed.DiskPlan with
            {
                Protection = new RemovalProtection(settings.EffectivePortsDir, new LateProtection(path, probe)),
            },
        };
        bool probed = false;
        var guarded = WithGuard(old.Directory, () =>
        {
            probed = true;
            foreach (string file in new[] { currentExe, exe })
            {
                try { File.WriteAllBytes(file, [8, 8, 8]); }
                catch (IOException) { }
            }
        });
        await Reject("late protected path preserves both versions", guarded);
        check(probed && File.ReadAllBytes(currentExe).SequenceEqual(bytes), "current executable stays locked after hashing");
        check(probed && File.ReadAllBytes(exe).SequenceEqual(bytes), "old executable stays locked after hashing");
        await Reject("late player data cancels removal after hashing", WithGuard(next.Directory, () =>
        {
            foreach (var build in new[] { old, next })
            {
                string moved = build.Directory + "-moved";
                try { Directory.Move(build.Directory, moved); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                bool replaced = Directory.Exists(moved);
                if (replaced) Directory.Move(moved, build.Directory);
                check(!replaced, $"directory pinned through final review {build.Version}");
            }
            File.WriteAllText(player, "late");
        }));
        check(File.ReadAllText(player) == "late", "late player data retained");
        File.Delete(player);
        foreach (string file in new[] { currentExe, exe })
        {
            using var occupied = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await Reject("non-exclusive executable preserves both versions");
        }
        Directory.Move(old.Directory, old.Directory + "-kept");
        Directory.CreateDirectory(old.Directory);
        File.WriteAllBytes(exe, bytes);
        check(!Resolve()!.MatchesPlan(Plan()), "same-content directory replacement before review");
        await Reject("same-content directory replacement after confirmation");
        File.Delete(exe);
        Directory.Delete(old.Directory);
        Directory.Move(old.Directory + "-kept", old.Directory);
        var result = await candidate.ExecuteAsync(settings, Plan());
        check(result.Ok && !Directory.Exists(old.Directory) && File.Exists(Path.Combine(next.Directory, next.FileName)),
            "confirmed cleanup removes only old executable and empty folder");
    }
}
