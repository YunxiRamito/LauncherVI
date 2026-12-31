using System.IO.Compression;
using LauncherVI.Engine;

internal static class SaveActivationChecks
{
    private const string Slot = "SARC0015~f3ad35e1a05a7da0";

    internal static void Run(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        string work = Path.Combine(root, "activation");
        check(LauncherPaths.IsInside(root, LauncherPaths.DataDir), "activation checks stay inside the isolated data directory");
        var environment = new Dictionary<string, string>();
        var cancelled = new LauncherSettings();
        cancelled.Saves.Profile = 1;
        try
        {
            LauncherVI.LaunchSavePreparation.Apply(cancelled, "test", environment, "game.exe",
                () => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), new CancellationToken(true));
            throw new InvalidOperationException("cancelled save operation accepted");
        }
        catch (OperationCanceledException) { check(environment.Count == 0, "cancelled launch cannot route a profile"); }
        check(new LauncherVI.LaunchSavePreparation(false, SaveOperationResult.Fail("", "SaveConflict")).CanSkip &&
            !new LauncherVI.LaunchSavePreparation(false, SaveOperationResult.Fail("", "WriteFailed")).CanSkip,
            "only recoverable save errors offer a skip");
        foreach (int keep in new[] { 1, 10 })
        foreach (bool throws in new[] { false, true })
        {
            string repo = $"Test/Port-{keep}-{throws}";
            string dir = Path.Combine(work, repo);
            string origin = Path.Combine(dir, "origin"), game = Path.Combine(dir, "game");
            string current = fixture(game, Slot, "A");
            string source = fixture(origin, Slot, "B");
            var settings = new LauncherSettings();
            settings.Saves.ActiveSlots[repo] = Slot;
            settings.Saves.BackupDir = Path.Combine(dir, "archive");
            settings.Saves.KeepBackups = keep;
            settings.Saves.PendingSlotSources[repo] = origin; // 0.4.2 settings have no activation id.
            LauncherSettings? disk = null;
            int calls = 0;
            bool Persist()
            {
                // Match Normalize replacing dictionaries even when the following write fails.
                var saves = settings.Saves;
                saves.PendingSlotSources = new(saves.PendingSlotSources, StringComparer.OrdinalIgnoreCase);
                saves.PendingSlotActivations = new(saves.PendingSlotActivations, StringComparer.OrdinalIgnoreCase);
                if (++calls == 1)
                {
                    check(File.ReadAllText(current) == "A", "intent is persisted before replacing the runtime slot");
                    disk = new LauncherSettings();
                    disk.Saves.ActiveSlots[repo] = Slot;
                    disk.Saves.BackupDir = saves.BackupDir;
                    disk.Saves.KeepBackups = keep;
                    disk.Saves.PendingSlotSources[repo] = saves.PendingSlotSources[repo];
                    disk.Saves.PendingSlotActivations[repo] = saves.PendingSlotActivations[repo];
                    return true;
                }
                if (throws) throw new IOException("simulated write failure");
                return false;
            }
            var failed = LauncherSaves.ApplyPendingSlot(settings, repo, game, Persist);
            check(failed is { Ok: false, FailureOperation: "SavePersist" } && calls == 2 &&
                settings.Saves.PendingSlotSources[repo] == origin &&
                settings.Saves.PendingSlotActivations[repo] == disk!.Saves.PendingSlotActivations[repo] &&
                File.ReadAllText(current) == "B", "final settings failure preserves activation proof and pending state");
            string archive = Directory.GetFiles(settings.Saves.BackupDir, "*.zip").Single();
            File.WriteAllText(current, "C");
            File.Delete(source);
            var retry = throws ? settings : disk!;
            check(LauncherSaves.ApplyPendingSlot(retry, repo, Path.Combine(dir, "other"), () => true)
                is { FailureOperation: "SaveConflict" }, "never finalize a different runtime directory");
            var owner = Directory.GetParent(current)!.Parent!.Parent!;
            string user = owner.FullName;
            string other = user + "-other";
            Directory.Move(user, other);
            check(LauncherSaves.ApplyPendingSlot(retry, repo, game, () => true) is { FailureOperation: "SaveConflict" },
                "a different owner with the same slot cannot consume the completion proof");
            Directory.Move(other, user);
            var done = LauncherSaves.ApplyPendingSlot(retry, repo, game, () => true);
            check(done is { Ok: true } && !retry.Saves.PendingSlotSources.ContainsKey(repo) &&
                !retry.Saves.PendingSlotActivations.ContainsKey(repo) && File.ReadAllText(current) == "C",
                $"keep={keep} retry (reloaded={!throws}) preserves newer progress even when original source disappeared");
            check(Directory.GetFiles(settings.Saves.BackupDir, "*.zip").Single() == archive &&
                ReadArchive(archive) == "A", "pending retry preserves original backup bytes");
            check(LauncherSaves.ApplyPendingSlot(retry, repo, game, () => throw new Exception()) is null,
                "ordinary startup with no pending choice does not write");
            File.WriteAllText(source, "D");
            LauncherSaves.QueueSlotSource(retry, repo, origin);
            check(LauncherSaves.ApplyPendingSlot(retry, repo, game, () => true) is { Ok: true } &&
                File.ReadAllText(current) == "D", "explicitly reselecting the same slot is a new request");
        }

        // A sync client can change progress after validation, before the selection is applied.
        foreach (bool copy in new[] { true, false })
        {
            var changed = new LauncherSettings();
            string dir = Path.Combine(work, "changed-during-selection-" + copy);
            string local = Path.Combine(dir, "local");
            string source = copy ? Path.Combine(dir, "source") : local;
            string progress = fixture(source, Slot, "playable");
            string original = copy ? fixture(local, Slot, "original") : progress;
            changed.Saves.BackupDir = Path.Combine(dir, "history");
            changed.Saves.ActiveSlot = Slot;
            LauncherSaves.QueueSlotSource(changed, "", source);
            int writes = 0;
            var missing = LauncherSaves.ApplyPendingSlot(changed, "Other/Port", local, () =>
            {
                if (++writes == 1)
                {
                    if (copy) File.WriteAllText(progress, "");
                    else File.Delete(progress);
                }
                return true;
            });
            check(missing is { Ok: false, FailureOperation: "SaveCopy" } && writes == 1 &&
                changed.Saves.PendingSlotSources.ContainsKey("") && (!copy || File.ReadAllText(original) == "original"),
                $"changed progress cannot mark a slot as activated or replace a good copy (copy={copy})");
        }

        var test = new LauncherSettings();
        const string key = ""; // Global selection, inherited by a repository with no override.
        string target = Path.Combine(work, "target"), from = Path.Combine(work, "from");
        string runtimeFile = fixture(target, Slot, "original");
        test.Saves.ActiveSlot = Slot;
        test.Saves.BackupDir = Path.Combine(work, "backup");
        SaveOperationResult? Apply(Func<bool> persist) => LauncherSaves.ApplyPendingSlot(test, "Other/Port", target, persist);
        LauncherSaves.QueueSlotSource(test, key, "../relative");
        check(Apply(() => true)?.FailureOperation == "SaveInvalid", "reject relative save path");
        LauncherSaves.QueueSlotSource(test, key, from);
        check(Apply(() => true)?.FailureOperation == "SaveSourceMissing" &&
            test.Saves.PendingSlotActivations.Count == 0, "missing source can be retried without stale intent");
        fixture(from, Slot, "replacement");
        File.WriteAllText(test.Saves.BackupDir, "block");
        check(Apply(() => true)?.FailureOperation == "SaveBackup" && test.Saves.PendingSlotActivations.Count == 0,
            "backup failure does not start activation");
        File.Delete(test.Saves.BackupDir);
        check(Apply(() => false)?.FailureOperation == "SavePersist" && test.Saves.PendingSlotActivations.Count == 0 &&
            File.ReadAllText(runtimeFile) == "original", "intent write failure leaves original slot untouched");
        test.Saves.PendingSlotActivations[key] = Guid.NewGuid().ToString("N");
        var interrupted = Apply(() => true);
        check(interrupted?.FailureOperation == "SaveConflict" && interrupted?.DiagnosticReason == "interrupted-intent" &&
            File.ReadAllText(runtimeFile) == "original",
            "interrupted intent alone neither replays nor claims success and records diagnostic reason");
        check(!LauncherSaves.ClearPendingSlot(test, "Other/Port", () => false) &&
            test.Saves.PendingSlotSources.ContainsKey(key) && test.Saves.PendingSlotActivations.ContainsKey(key),
            "ClearPendingSlot rolls back when settings persistence fails");
        check(LauncherSaves.ClearPendingSlot(test, "Other/Port", () => true) &&
            !test.Saves.PendingSlotSources.ContainsKey(key) && !test.Saves.PendingSlotActivations.ContainsKey(key) &&
            test.Saves.ActiveSlot == Slot && File.ReadAllText(runtimeFile) == "original" &&
            Apply(() => true) is null,
            "ClearPendingSlot clears stuck pending activation without deleting active slot or save files");
        LauncherSaves.QueueSlotSource(test, key, from);
        check(Apply(() => true) is { Ok: true } && File.ReadAllText(runtimeFile) == "replacement",
            "explicit reselection after interrupted intent permits activation");
        var provider = Directory.GetParent(runtimeFile)!.Parent!.Parent!.Parent!.Name;
        Directory.CreateDirectory(Path.Combine(from, provider, "another-user", Slot, "v1"));
        LauncherSaves.QueueSlotSource(test, key, from);
        var duplicateSource = Apply(() => throw new Exception());
        check(duplicateSource?.FailureOperation == "SaveConflict" &&
            duplicateSource?.DiagnosticReason is "source-duplicate-slot" or "source-incomplete-slot" &&
            test.Saves.PendingSlotActivations.Count == 0 && File.ReadAllText(runtimeFile) == "replacement",
            "an empty duplicate slot cannot win source selection");
        check(LauncherPortRegistry.KnownProcessNames.Contains("victory-amd", StringComparer.OrdinalIgnoreCase),
            "KnownProcessNames includes victory-amd");
        LauncherSaves.QueueSlotSource(test, key, target);
        check(Apply(() => true) is { Ok: true } && File.ReadAllText(runtimeFile) == "replacement",
            "selecting the existing runtime slot can still touch and finalize it");
        TestRuntimeRoute(work, check, fixture);
        TestSkippedActivation(work, check, fixture);
        TestSelection(work, check, fixture);
    }

    private static void TestRuntimeRoute(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string repo = "Test/Suspect";
        string home = Path.Combine(work, "profile"), profile = LauncherSaves.ProfileSaves(home);
        string original = Path.Combine(work, "original");
        string runtime = Path.Combine(original, "7952987A", "saves");
        string file = fixture(runtime, Slot, "original");
        fixture(profile, Slot, "profile");
        foreach (string exe in new[] { "suspect-classic.exe", "victory-suspect.exe" })
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SUSPECTCLASSIC_DATA_DIR"] = original,
                ["SUSPECT_DATA_DIR"] = original,
                ["XDG_CACHE_HOME"] = original,
            };
            check(LauncherSaves.RouteProfile(env, home, LauncherVersionContract.PortEnvPrefix(exe)) &&
                env["SUSPECT_DATA_DIR"] == Path.Combine(home, "data") && env["XDG_CACHE_HOME"] == original &&
                LauncherSaves.ResolveRuntimeSavesDir(env, work) == profile,
                "Suspect profile routing updates the real contract key and agrees with the cloud baseline");
        }
        var settings = new LauncherSettings();
        LauncherSaves.TryMarkActiveSlot(settings, repo, profile, Slot, () => true);
        var result = LauncherVI.LaunchSavePreparation.Apply(settings, repo, new() { ["SUSPECT_DATA_DIR"] = original },
            "suspect-classic.exe", () => throw new InvalidOperationException(), _ => { }, CancellationToken.None);
        check(result is { CanSkip: true, Failure.FailureOperation: "SaveConflict" } && File.ReadAllText(file) == "original" &&
            LauncherSaves.PendingSlotSourceFor(settings, repo) == profile, "launch refuses to overwrite a different runtime save");
        string slotDir = Directory.GetParent(file)!.Parent!.FullName;
        Directory.Move(slotDir, slotDir + ".gone");
        check(LauncherSaves.ApplyPendingSlot(settings, repo, runtime, () => true, createOnly: true) is { FailureOperation: "SaveConflict" }
            && !Directory.Exists(slotDir), "a tombstoned runtime slot is not a free destination");
        Directory.Move(slotDir + ".gone", slotDir);
        var other = Path.Combine(work, "new-profile");
        check(LauncherSaves.ApplyPendingSlot(settings, repo, other, () => true, createOnly: true) is { Ok: true } &&
            LauncherSaves.ListSlots(other).Single().Id == Slot && File.ReadAllText(file) == "original",
            "an empty runtime can receive the slot without replacing existing progress");
    }

    private static void TestSkippedActivation(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string repo = "Owner/Skip";
        string dir = Path.Combine(work, "skip");
        string source = Path.Combine(dir, "source"), target = Path.Combine(dir, "target");
        var settings = new LauncherSettings();
        settings.Saves.Dir = source;
        settings.Saves.BackupDir = Path.Combine(dir, "backups");
        fixture(source, Slot, "replacement");
        string original = fixture(target, Slot, "original");
        string container = Directory.GetParent(original)!.Parent!.FullName;
        string incomplete = Path.Combine(Directory.CreateDirectory(Path.Combine(container, "v2")).FullName, "0");
        File.WriteAllText(incomplete, "");
        var files = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
        bool Unchanged() => files.Count == Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length &&
            files.All(entry => File.Exists(entry.Key) &&
                (File.ReadAllText(entry.Key), File.GetLastWriteTimeUtc(entry.Key)) == entry.Value) &&
            !Directory.Exists(settings.Saves.BackupDir);

        LauncherSaves.TryMarkActiveSlot(settings, repo, source, Slot, () => true);
        var failed = LauncherSaves.ApplyPendingSlot(settings, repo, target, () => true);
        check(failed?.DiagnosticReason == "target-incomplete-slot" &&
            LauncherSaves.ClearPendingSlot(settings, repo, () => true) &&
            !LauncherSaves.TryMigrateLegacySlot(settings, repo, target, failed) && Unchanged(),
            "skipping a conflict ends this launch's save writes");
        var next = LauncherSaves.ApplyPendingSlot(settings, repo, target, () => true);
        check(next is null && !LauncherSaves.TryMigrateLegacySlot(settings, repo, target, next) && Unchanged(),
            "next launch keeps the older version and empty latest version byte-for-byte with timestamps");

        string rollback = container + $".rollback-{Guid.NewGuid():N}";
        Directory.Move(container, rollback);
        check(!LauncherSaves.TryMigrateLegacySlot(settings, repo, target, null) && Directory.Exists(rollback) &&
            !Directory.Exists(container), "a displaced slot is not a free legacy migration destination");
        string fresh = Path.Combine(dir, "fresh");
        check(!LauncherSaves.TryMigrateLegacySlot(settings, repo, fresh, failed) && !Directory.Exists(fresh),
            "a skipped request cannot fall through even when the runtime slot is genuinely missing");
        check(LauncherSaves.TryMigrateLegacySlot(settings, repo, fresh, null) &&
            File.ReadAllText(Path.Combine(fresh, Path.GetRelativePath(target, original))) == "replacement",
            "legacy settings can still populate a genuinely empty slot");
    }

    private static void TestSelection(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string a = "Owner/A", b = "Owner/B", other = "SARC0020~f3ad35e1a05a7da0";
        string first = Path.Combine(work, "first"), second = Path.Combine(work, "second");
        string original = fixture(first, Slot, "first");
        string foreign = fixture(second, Slot, "second");
        var settings = new LauncherSettings();
        var saves = settings.Saves;
        bool Select(string repo, string root, string slot) =>
            LauncherSaves.TryMarkActiveSlot(settings, repo, root, slot, () => true);
        SaveOperationResult Delete(string root, Func<bool> save) =>
            LauncherSaves.DeleteSelectedSlot(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, "owner/a", first, root, Slot, save);
        Select(a, first, Slot);
        saves.PendingSlotActivations[a] = "intent";
        Select(b, second, other);
        saves.BackupDir = Path.Combine(first, "nested-backup");
        check(Delete(first, () => true).FailureOperation == "SaveBackup" && File.Exists(original) &&
            saves.PendingSlotActivations[a] == "intent", "deletion stops before detaching a save if backup overlaps the group");
        saves.BackupDir = Path.Combine(work, "delete-history");
        bool Fail()
        {
            saves.ActiveSlots = new(saves.ActiveSlots, StringComparer.OrdinalIgnoreCase);
            saves.PendingSlotSources = new(saves.PendingSlotSources, StringComparer.OrdinalIgnoreCase);
            saves.PendingSlotActivations = new(saves.PendingSlotActivations, StringComparer.OrdinalIgnoreCase);
            throw new IOException();
        }
        bool StillSelected() => saves.ActiveSlot == other && saves.ActiveSlots[a] == Slot &&
            saves.PendingSlotSources[a] == first && saves.PendingSlotActivations[a] == "intent";
        check(!LauncherSaves.TryMarkActiveSlot(settings, a, second, other, Fail) && StillSelected(),
            "failed selection restores the former slot, source and in-flight id");
        check(Delete(first, () => false).FailureOperation == "SavePersist" && StillSelected() && File.Exists(original) &&
            Delete(first, Fail).FailureOperation == "SavePersist" && StillSelected() && File.Exists(original),
            "failed deletion settings commit never deletes the slot or forgets a pending activation");
        string version = Path.GetDirectoryName(original)!;
        foreach (string name in new[] { "manifest", "1", "blobs" })
            File.WriteAllText(Path.Combine(version, name), name);
        bool persistedBeforeDelete = false;
        using (File.OpenRead(original))
        {
            check(!Delete(first, () => persistedBeforeDelete = true).Ok && !persistedBeforeDelete &&
                StillSelected() && Directory.GetFiles(version).Length == 4 && File.ReadAllText(original) == "first",
                "locked deletion preserves every file and the original pending activation");
        }
        using (LauncherRuntime.PortOperation.TryEnter())
            check(Delete(first, () => true).FailureOperation == "SaveBusy" && StillSelected() && File.Exists(original),
                "a concurrent port operation prevents deletion");
        string user = Directory.GetParent(version)!.Parent!.FullName;
        bool PersistWithRollback()
        {
            var staged = Directory.GetDirectories(user, Slot + ".rollback-*").Single();
            return persistedBeforeDelete = File.ReadAllText(Path.Combine(staged, "v1", "0")) == "first" &&
                !saves.PendingSlotSources.ContainsKey(a);
        }
        check(Delete(first, PersistWithRollback).Ok &&
            persistedBeforeDelete && !File.Exists(original) && !saves.PendingSlotActivations.ContainsKey(a) &&
            LauncherSaves.ActiveSlotFor(settings, a) == "" && LauncherSaves.ActiveSlotFor(settings, b) == other &&
            saves.ActiveSlot == other && saves.PendingSlotSources[b] == second,
            "deleting A/X preserves B/Y and prevents A from inheriting Y");
        check(Directory.EnumerateFiles(saves.BackupDir, "*-before-delete.zip")
            .Any(file => LauncherSaves.InspectBackup(file).SlotCount == 1), "deleting a slot retains a readable group checkpoint");
        fixture(first, Slot, "new");
        Select(a, first, Slot);
        Select(b, second, Slot);
        Select("", second, Slot);
        check(Delete(first, () => true).Ok && File.Exists(foreign) && LauncherSaves.ActiveSlotFor(settings, a) == "" &&
            saves.ActiveSlots[b] == Slot && saves.PendingSlotSources[b] == second &&
            LauncherSaves.PendingSlotSourceFor(settings, "Other/Port") == second &&
            LauncherSaves.ApplyPendingSlot(settings, a, first, () => true) is null,
            "same-id selections from another root survive, including global requests, without reviving the deleted slot");
        fixture(first, Slot, "new");
        Select(a, second, Slot);
        check(Delete(first, () => false).Ok && saves.PendingSlotSources[a] == second,
            "deleting unrelated same-id progress needs no settings write");
        check(Delete(second, () => true).Ok && saves.ActiveSlot == "" && saves.PendingSlotSources.Count == 0 &&
            !File.Exists(foreign), "deleting the shared source clears the bound global and per-repository requests");
    }

    private static string ReadArchive(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var input = new StreamReader(zip.Entries.Single(e => e.FullName.EndsWith("/0")).Open());
        return input.ReadToEnd();
    }
}
