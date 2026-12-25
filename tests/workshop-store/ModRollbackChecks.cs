using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class ModRollbackChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string testRoot)
    {
        var registry = LauncherWorkshopRegistry.Default();
        var original = registry.Load();
        string dir = Directory.CreateDirectory(Path.Combine(testRoot, "rollback")).FullName;
        string dll = Path.Combine(dir, "mod.dll");
        string ini = Path.Combine(dir, "settings.ini");
        string old = Path.Combine(dir, "old.dat");
        string added = Path.Combine(dir, "added.dat");
        WorkshopInstalledRecord Install(string version, string extra)
        {
            File.WriteAllText(dll, version);
            File.WriteAllText(ini, "default");
            File.WriteAllText(extra, version);
            var record = new WorkshopInstalledRecord
            {
                Id = "test.rollback", Kind = "mod", Version = version, InstalledPath = dir,
                TargetRepo = "example/test", Files = ["mod.dll", "settings.ini", Path.GetFileName(extra)],
            };
            foreach (string rel in record.Files)
                record.FileHashes.Add(rel, LauncherWorkshopStore.ComputeFileSha256(Path.Combine(dir, rel)));
            registry.Save([record]);
            return record;
        }

        try
        {
            var previous = Install("1", old);
            Require(LauncherModRollback.CaptureBeforeUpdate(previous, "2"), "capture failed");
            File.Delete(old);
            var current = Install("2", added);
            File.WriteAllText(ini, "edited");
            var snapshot = LauncherModRollback.FindSnapshot(current) ?? throw new Exception("missing snapshot");
            string backup = LauncherModRollback.SnapshotDirFor(snapshot.Key);
            string saved = Path.Combine(backup, "files", "mod.dll");
            string metadata = Path.Combine(backup, "snapshot.json");
            string json = File.ReadAllText(metadata);
            ModRollbackResult Restore() => LauncherModRollback.RollbackAsync(current).GetAwaiter().GetResult();
            void Reject(string reason)
            {
                Require(!Restore().Ok, reason);
                Require(File.ReadAllText(dll) == "2" && File.ReadAllText(added) == "2" &&
                    File.ReadAllText(ini) == "edited" && registry.Load().Single().Version == "2" &&
                    File.Exists(metadata), $"destructive failure: {reason}");
            }
            snapshot.Key = "../other";
            File.WriteAllText(metadata, JsonSerializer.Serialize(snapshot));
            Reject("foreign snapshot key accepted");
            File.WriteAllText(metadata, json);
            File.Delete(saved);
            Reject("missing backup accepted");
            File.WriteAllText(saved, "corrupt");
            Reject("corrupt backup accepted");
            File.WriteAllText(saved, "1");
            File.WriteAllText(old, "unowned");
            Reject("unowned destination overwritten");
            File.Delete(old);
            current.InstalledAt = "stale";
            Reject("stale ledger accepted");
            current.InstalledAt = "";
            // Force a failure after other files have been staged. The ledger and all new files must survive.
            using (File.Open(added, FileMode.Open, FileAccess.Read, FileShare.Read)) Reject("locked file replaced");
            File.Move(dll, dll + LauncherWorkshopStore.DisabledSuffix);
            current.Enabled = false;
            current.DisabledFiles = ["mod.dll" + LauncherWorkshopStore.DisabledSuffix];
            registry.Save([current]);
            var result = Restore();
            var restored = registry.Load().Single();
            Require(result.Ok && !restored.Enabled && restored.Version == "1" &&
                File.ReadAllText(dll + LauncherWorkshopStore.DisabledSuffix) == "1" &&
                File.ReadAllText(ini) == "edited" && File.ReadAllText(old) == "1" && !File.Exists(added) &&
                !Directory.Exists(backup) && LauncherRuntime.Settings.Updates.SkippedModVersions[current.Id] == "2",
                "rollback did not preserve settings, enablement, version or skip: " + result.Message);
        }
        finally
        {
            registry.Save(original);
            LauncherRuntime.Settings.Updates.SkippedModVersions.Clear();
        }
    }

    internal static async Task ScheduleAsync()
    {
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"sample","version":"1","package":{"url":"workshop/mods/sample.zip"}}]}
            """).Items.Single();
        var build = new ModTargetBuild("example/test", "1", "id", "dir");
        WorkshopModUpdate Update(string id, params string[] prerequisites) =>
            new(item with { Id = id, Dependencies = prerequisites }, new WorkshopInstalledRecord(), build);
        var source = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var task = LauncherWorkshopStore.RunModUpdatesAsync(
            [Update("a"), Update("b", "a"), Update("c", "b"), Update("d"), Update("e", "f"), Update("f", "e")],
            "dependency", (entry, _) =>
            {
                calls.Add(entry.Item.Id);
                return entry.Item.Id == "a" ? source.Task : Task.FromResult((true, ""));
            }, default);
        Require(calls.SequenceEqual(["a", "d"]), "dependent launched before its prerequisite finished");
        source.SetResult((false, "failed"));
        var results = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(calls.SequenceEqual(["a", "d"]) && results.Count == 6 &&
            results.Count(r => r.Message == "dependency") == 4, "cycle or transitive failure was not isolated");
        using var stop = new CancellationTokenSource();
        calls.Clear();
        var cancelled = await LauncherWorkshopStore.RunModUpdatesAsync([Update("a"), Update("b")],
            "dependency", (entry, _) =>
            {
                calls.Add(entry.Item.Id);
                stop.Cancel();
                return Task.FromCanceled<(bool, string)>(stop.Token);
            }, stop.Token);
        Require(cancelled.Count == 0 && calls.SequenceEqual(["a"]), "queued update escaped cancellation");
    }
}
