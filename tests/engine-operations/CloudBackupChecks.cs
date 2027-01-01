using LauncherVI.Engine;
using System.Security.Cryptography;
using System.Text;

namespace LauncherVI;

// Headless host for the real launch scan, archive writer, exit session and module lifetime.
internal sealed record WindowSettings(LauncherSettings Current);
internal static class CloudSaveConsent
{
    internal static bool ShouldAsk(long? owner) => owner is null;
    internal static bool IsEnabled(long? owner, long uid) => uid > 0 && owner == uid;
    internal static bool Commit(WindowSettings settings, long? previous, long owner)
    {
        if (settings.Current.Saves.CloudBackupOwner != previous) return false;
        settings.Current.Saves.CloudBackupOwner = owner;
        return true;
    }
}

internal sealed class LauncherAuthorizationUnavailableException : Exception;
internal sealed record CloudSaveItem(string SlotId, string Sha256, DateTimeOffset CreatedAt);
internal sealed class LauncherCloudSaveClient
{
    internal LauncherCloudSaveClient? NativeClient { get; init; }
    internal LauncherCloudSaveClient ForRepository(string? repo) =>
        LauncherSaves.IsCnf(repo) ? NativeClient ?? this : this;
    internal long Uid { get; init; } = 7;
    internal bool IsCurrent { get; set; } = true;
    internal bool Online { get; set; } = true;
    internal int Uploads { get; private set; }
    internal int Lists { get; private set; }
    internal CloudSaveItem? LastPost { get; private set; }
    internal byte[]? LastBytes { get; private set; }
    internal Func<CancellationToken, Task<CloudSaveItem[]>>? ReadList { get; set; }
    internal Func<CancellationToken, Task<byte[]>>? Download { get; set; }
    internal Func<CancellationToken, Task> Transfer { get; set; } = _ => Task.CompletedTask;
    internal Task<CloudSaveItem[]> ListAsync(CancellationToken token)
    {
        Lists++;
        return ReadList?.Invoke(token) ?? Task.FromResult(Array.Empty<CloudSaveItem>());
    }
    internal Task<byte[]> DownloadAsync(CloudSaveItem item, CancellationToken token) =>
        Download?.Invoke(token) ?? throw new NotSupportedException();
    internal async Task<CloudSaveItem> UploadAsync(string slot, byte[] bytes, CancellationToken token, Action<long, long> report)
    {
        Uploads++;
        LastBytes = bytes;
        LastPost = new(slot, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), DateTimeOffset.UtcNow);
        report(0, bytes.Length);
        await Transfer(token);
        report(bytes.Length, bytes.Length);
        return new(slot, "", default);
    }
}

internal static class CloudBackupChecks
{
    internal static async Task RunAsync(LauncherSettings settings, LaunchPlan plan, string file, Action<bool, string> check)
    {
        var client = new LauncherCloudSaveClient();
        var faults = new List<ModuleFault>();
        using var modules = new ModuleManager(faults.Add);
        bool broken = false;
        Action? beforeRead = null;
        var access = new SaveAccess(new(), () =>
        {
            beforeRead?.Invoke();
            return broken ? throw new IOException() : settings;
        });
        var session = new CloudSaveSession(new(settings), access, modules.Save, () => client,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            (_, _, _) => throw new NotSupportedException(), (_, _) => throw new NotSupportedException(), () => { });
        settings.Saves.CloudBackupOwner = client.Uid;
        var results = new List<bool?>();
        int changes = 0, reports = 0;
        (Action<long, long>, Action<bool?>) Show() => ((_, _) => reports++, results.Add);
        async Task<CloudBackupSession> Start(bool change = true)
        {
            using var lease = access.Operations.TryEnter() ?? throw new Exception("Launch lease unavailable.");
            var launch = await session.PrepareAsync(settings.Ui.SelectedRepo, plan, lease, () => true, default);
            if (change) File.WriteAllText(file, $"ASAV exit-{++changes:D2}");
            return launch.Backup ?? throw new Exception("No exit baseline.");
        }

        async Task<CloudBackupSession> LockedBaseline()
        {
            using var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
            return await Start(false);
        }

        var unavailable = await LockedBaseline();
        File.WriteAllText(file, "ASAV after locked scan");
        check(unavailable.Run == null && await session.BackupAsync(unavailable, Show) == CloudBackupResult.Unavailable &&
            session.CanFinish(unavailable) && !session.CanRetry(unavailable) &&
            await session.BackupAsync(unavailable, Show) == CloudBackupResult.Invalidated &&
            results.Count == 0 && reports == 0 && client.Uploads == 0,
            "locked launch baseline requires a decision and never uploads or retries later progress");
        client.IsCurrent = false;
        check(!session.CanFinish(unavailable), "a new login invalidates the unavailable-baseline prompt");
        client.IsCurrent = true;
        check(!session.CanFinish(unavailable), "an obsolete notice cannot resume after login recovery");

        var differentBuild = await LockedBaseline();
        string previousVersion = settings.Ui.SelectedVersion;
        settings.Ui.SelectedVersion = "other";
        check(await session.BackupAsync(differentBuild, Show) == CloudBackupResult.Invalidated &&
            !session.CanFinish(differentBuild), "an unreadable baseline remains tied to the original build");
        settings.Ui.SelectedVersion = previousVersion;
        var withdrawn = await LockedBaseline();
        await session.SetAsync(false, default);
        await session.SetAsync(true, default);
        check(await session.BackupAsync(withdrawn, Show) == CloudBackupResult.Invalidated &&
            !session.CanFinish(withdrawn), "re-enabling backups cannot revive a prior unavailable baseline");
        var superseded = await LockedBaseline();
        var same = await Start(false);
        check(await session.BackupAsync(superseded, Show) == CloudBackupResult.Invalidated &&
            !session.CanFinish(superseded), "a later launch invalidates the old baseline warning");
        check(await session.BackupAsync(same, Show) == CloudBackupResult.Skipped &&
            !session.CanRetry(same) && results.Count == 0 && client.Uploads == 0, "unchanged progress skips without an upload");
        var busy = await Start();
        int beforePacking = client.Lists;
        using (access.Operations.TryEnter())
            check(await session.BackupAsync(busy, Show) == CloudBackupResult.Failed && session.CanRetry(busy) &&
                faults is [{ Module: ModuleId.Save, Operation: "saves.backup-pack" }] && results is [false],
                "archive failure is logged by Save and preserves the retry");
        check(await session.BackupAsync(busy, Show) == CloudBackupResult.Succeeded && !session.CanRetry(busy) &&
            await session.BackupAsync(busy, Show) == CloudBackupResult.Invalidated && results is [false, true] &&
            client.Uploads == 1 && client.Lists == beforePacking, "retry consumes the same change exactly once");

        var readFailure = await Start();
        broken = true;
        check(await session.BackupAsync(readFailure, Show) == CloudBackupResult.Failed &&
            faults[^1].Operation == "saves.backup-settings", "settings failures cannot be mistaken for unchanged progress");
        broken = false;
        check(session.CanRetry(readFailure) && await session.BackupAsync(readFailure, Show) == CloudBackupResult.Succeeded,
            "retry after a transient settings error can still scan the original launch");

        foreach (bool packing in new[] { false, true })
        {
            var blocked = await Start();
            using var close = new CancellationTokenSource();
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            beforeRead = () =>
            {
                if (access.Operations.IsBusy != packing) return;
                waiting.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            };
            try
            {
                var pending = session.BackupAsync(blocked, Show, close.Token);
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                close.Cancel();
                check(await pending.WaitAsync(TimeSpan.FromSeconds(2)) == CloudBackupResult.Invalidated &&
                    !session.CanRetry(blocked), $"cancellation releases the exit flow during {(packing ? "packing" : "settings read")}");
            }
            finally { beforeRead = null; release.TrySetResult(); }
            using var gateTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (access.Operations.IsBusy) await Task.Delay(10, gateTimeout.Token);
        }

        var timeout = await Start();
        client.Transfer = _ => throw new OperationCanceledException();
        check(await session.BackupAsync(timeout, Show) == CloudBackupResult.Failed && session.CanRetry(timeout) &&
            faults[^1].Operation == "saves.backup-upload" && results[^1] == false,
            "a transport timeout without owner cancellation remains a failure");
        client.Transfer = _ => Task.CompletedTask;
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "ASAV exit-99");
        File.SetLastWriteTimeUtc(file, stamp);
        int before = client.Uploads;
        check(await session.BackupAsync(timeout, Show) == CloudBackupResult.Invalidated &&
            !session.CanRetry(timeout) && client.Uploads == before, "a retry never uploads changed bytes with the same timestamp");

        var replaced = await Start();
        check(await session.BackupAsync(replaced, () =>
        {
            var written = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "ASAV exit-88");
            File.SetLastWriteTimeUtc(file, written);
            return Show();
        }) == CloudBackupResult.Invalidated && client.Uploads == before && results[^1] is null,
            "the scanned progress must match the actual ZIP payload");

        var queued = await Start();
        check(await session.BackupAsync(queued, () =>
        {
            beforeRead = () => { if (!access.Operations.IsBusy) settings.Ui.SelectedVersion = "new"; };
            return Show();
        }) == CloudBackupResult.Invalidated && client.Uploads == before,
            "the queued upload checks its owner after releasing the archive lease");
        beforeRead = null;
        settings.Ui.SelectedVersion = "";

        foreach (string kind in new[] { "version", "folder", "account", "revoke", "installed" })
        {
            var changed = await Start();
            var original = settings.Saves.Dir;
            switch (kind)
            {
                case "version": settings.Ui.SelectedVersion = "other"; break;
                case "folder": settings.Saves.Dir += ".other"; break;
                case "account": client.IsCurrent = false; break;
                case "revoke": await session.SetAsync(false, default); await session.SetAsync(true, default); break;
                case "installed": settings.Installed[settings.Ui.SelectedRepo] = new() { Version = "other" }; break;
            }
            check(await session.BackupAsync(changed, Show) == CloudBackupResult.Invalidated &&
                !session.CanRetry(changed) && client.Uploads == before, $"discard stale exit after {kind} change");
            settings.Saves.Dir = original;
            settings.Ui.SelectedVersion = "";
            settings.Installed.Clear();
            client.IsCurrent = true;
        }

        var revoked = await Start();
        client.Transfer = _ => { client.IsCurrent = false; return Task.CompletedTask; };
        check(await session.BackupAsync(revoked, Show) == CloudBackupResult.Invalidated &&
            results[^1] is null && !session.CanRetry(revoked), "a late receipt after account change cannot authorize exit");
        client.IsCurrent = true;
        var duringUpload = await Start();
        client.Transfer = _ => { File.WriteAllText(file, "ASAV new progress"); return Task.CompletedTask; };
        check(await session.BackupAsync(duringUpload, Show) == CloudBackupResult.Invalidated &&
            results[^1] is null && !session.CanRetry(duringUpload), "a receipt for superseded progress cannot authorize exit");
        var afterUpload = await Start();
        client.Transfer = _ => { broken = true; return Task.CompletedTask; };
        check(await session.BackupAsync(afterUpload, Show) == CloudBackupResult.Invalidated &&
            !session.CanRetry(afterUpload) && faults[^1].Operation == "saves.backup-verify",
            "a failed local check after a verified receipt cannot replay an upload");
        broken = false;

        using var abandoned = new CancellationTokenSource();
        var failed = await Start();
        client.Transfer = _ => throw new HttpRequestException();
        check(await session.BackupAsync(failed, Show, abandoned.Token) == CloudBackupResult.Failed &&
            session.CanRetry(failed), "transport failure permits an explicit retry");
        abandoned.Cancel();
        check(!session.CanRetry(failed) && await session.BackupAsync(failed, Show) == CloudBackupResult.Invalidated,
            "cancellation during a retry prompt invalidates the failed attempt");

        using var cancel = new CancellationTokenSource();
        var cancelled = await Start();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Transfer = _ => { entered.TrySetResult(); return hanging.Task; };
        var old = session.BackupAsync(cancelled, Show, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        check(await old.WaitAsync(TimeSpan.FromSeconds(5)) == CloudBackupResult.Invalidated &&
            !session.CanRetry(cancelled) && results[^1] is null, "cancellation does not wait for an unresponsive upload");
        var next = await Start();
        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = session.BackupAsync(next, Show);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int previousReports = reports;
        check(await session.BackupAsync(cancelled, Show) == CloudBackupResult.Invalidated && !latest.IsCompleted,
            "a stale retry cannot cancel a newer transfer");
        hanging.SetResult();
        check(await latest == CloudBackupResult.Succeeded && reports == previousReports + 1 && results[^1] == true,
            "only the current transfer publishes late progress or success");

        async Task<(CloudBackupSession Launch, CloudSaveItem Receipt)> LoseReceipt()
        {
            client.ReadList = null;
            var launch = await Start();
            int reads = client.Lists;
            client.Transfer = _ => throw new HttpRequestException("response lost");
            if (await session.BackupAsync(launch, Show) != CloudBackupResult.Failed || !session.CanRetry(launch) ||
                client.Lists != reads || client.LastPost is not { } receipt)
                throw new Exception("Expected one unconfirmed POST without an automatic lookup.");
            client.Transfer = _ => Task.CompletedTask;
            return (launch, receipt);
        }

        var (lost, saved) = await LoseReceipt();
        int posts = client.Uploads, lists = client.Lists;
        client.ReadList = _ => throw new HttpRequestException("list unavailable");
        check(await session.BackupAsync(lost, Show) == CloudBackupResult.Failed && session.CanRetry(lost) &&
            faults[^1].Operation == "saves.backup-reconcile" && client.Uploads == posts && client.Lists == lists + 1,
            "a failed receipt lookup preserves the choice and never resubmits the ZIP");
        client.Online = false;
        check(await session.BackupAsync(lost, Show) == CloudBackupResult.Failed && session.CanRetry(lost) &&
            client.Uploads == posts && client.Lists == lists + 1, "an offline retry cannot replay an uncertain upload");
        client.Online = true;
        var listed = new TaskCompletionSource<CloudSaveItem[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ReadList = _ => { reading.TrySetResult(); return listed.Task; };
        var reconciling = session.BackupAsync(lost, Show);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(await session.BackupAsync(lost, Show) == CloudBackupResult.Invalidated &&
            client.Lists == lists + 2 && !reconciling.IsCompleted, "a second retry cannot overlap the receipt lookup");
        listed.SetResult([saved with { SlotId = "other" }, saved]);
        check(await reconciling == CloudBackupResult.Succeeded && !session.CanRetry(lost) &&
            client.Uploads == posts && results[^1] == true && lost.UnconfirmedSha256 == null,
            "a matching slot and original ZIP digest confirm a lost receipt without another POST");

        var (absent, missingReceipt) = await LoseReceipt();
        posts = client.Uploads;
        client.ReadList = _ => Task.FromResult(new[] { missingReceipt with { SlotId = "other" },
            missingReceipt with { Sha256 = new string('0', 64) } });
        check(await session.BackupAsync(absent, Show) == CloudBackupResult.Succeeded && client.Uploads == posts + 1,
            "neither the slot nor digest alone is a receipt, a confirmed miss permits one explicit POST");

        var (changedLocal, oldReceipt) = await LoseReceipt();
        posts = client.Uploads;
        client.ReadList = _ =>
        {
            File.WriteAllText(file, "ASAV changed during lookup");
            return Task.FromResult(new[] { oldReceipt });
        };
        check(await session.BackupAsync(changedLocal, Show) == CloudBackupResult.Invalidated &&
            !session.CanRetry(changedLocal) && client.Uploads == posts && results[^1] is null,
            "a matching receipt cannot confirm newer local progress");

        var (changedLogin, oldLoginReceipt) = await LoseReceipt();
        posts = client.Uploads;
        client.ReadList = _ => { client.IsCurrent = false; return Task.FromResult(new[] { oldLoginReceipt }); };
        check(await session.BackupAsync(changedLogin, Show) == CloudBackupResult.Invalidated &&
            !session.CanFinish(changedLogin) && client.Uploads == posts,
            "a late receipt after changing login cannot confirm or replay an upload");
        client.IsCurrent = true;

        foreach (bool sameAccount in new[] { true, false })
        {
            var original = client = new LauncherCloudSaveClient();
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<CloudSaveItem[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            original.ReadList = _ => { requested.TrySetResult(); return reply.Task; };
            CloudBackupSession? obsolete;
            bool stop;
            using (var lease = access.Operations.TryEnter() ?? throw new Exception("Launch lease unavailable."))
            {
                var preparing = session.PrepareAsync(settings.Ui.SelectedRepo, plan, lease, () => true, default);
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
                original.IsCurrent = false;
                client = new LauncherCloudSaveClient { Uid = sameAccount ? original.Uid : original.Uid + 1 };
                if (sameAccount) reply.SetResult([]);
                else reply.SetException(new LauncherAuthorizationUnavailableException());
                (obsolete, stop) = await preparing.WaitAsync(TimeSpan.FromSeconds(5));
            }
            File.WriteAllText(file, $"ASAV after login change {sameAccount}");
            int previousResults = results.Count;
            check(!stop && obsolete != null &&
                await session.BackupAsync(obsolete, Show) == CloudBackupResult.Invalidated &&
                !session.CanFinish(obsolete) && !session.CanRetry(obsolete) &&
                original.Uploads == 0 && client.Uploads == 0 && results.Count == previousResults,
                $"{(sameAccount ? "re-login" : "account switch")} during launch comparison permits play but never uploads or authorizes quit");
        }

        client = new LauncherCloudSaveClient();
        using (var lease = access.Operations.TryEnter() ?? throw new Exception("Launch lease unavailable."))
        {
            broken = true;
            var failedScan = await session.PrepareAsync(settings.Ui.SelectedRepo, plan, lease, () => true, default);
            broken = false;
            check(!failedScan.Stop && failedScan.Backup is { } unsafeRun &&
                await session.BackupAsync(unsafeRun, Show) == CloudBackupResult.Invalidated &&
                !session.CanFinish(unsafeRun) && client.Uploads == 0 && faults[^1].Operation == "saves.prepare",
                "a failed initial settings read cannot authorize an automatic quit");
        }
        client.ReadList = _ => Task.FromResult(new[] { saved });
        client.Download = _ => { client.Online = false; return Task.FromResult(Array.Empty<byte>()); };
        var disconnected = await Start();
        client.Online = true;
        check(disconnected.Run != null && await session.BackupAsync(disconnected, Show) == CloudBackupResult.Succeeded &&
            client.Uploads == 1, "disconnect during download preserves the local baseline for exit after reconnect");

        try { await CheckCnfAsync(check); }
        finally { LauncherSaves.CnfTestRoot.Value = null; }
    }

    private static async Task CheckCnfAsync(Action<bool, string> check)
    {
        const string repo = "recklessfish/cnf-v2";
        string root = Path.Combine(LauncherPaths.DataDir, "cnf-cloud-checks");
        void UsePlayer(string name)
        {
            string player = Path.Combine(root, name, "GameSave", "000900002C4E0001");
            LauncherSaves.CnfTestRoot.Value = player;
            if (LauncherSaves.CnfSavesDir != player || Directory.Exists(player))
                throw new InvalidOperationException("Expected a fresh isolated CNF profile.");
        }
        UsePlayer("source");
        var native = new LauncherCloudSaveClient();
        var ordinary = new LauncherCloudSaveClient { NativeClient = native };
        var settings = new LauncherSettings();
        settings.Ui.SelectedRepo = repo;
        settings.Saves.CloudBackupOwner = native.Uid;
        settings.Saves.BackupDir = Path.Combine(root, "backups");
        settings.Saves.Dir = Path.Combine(root, "ordinary");
        var plan = new LaunchPlan { Exe = "cnf.exe", Env = { ["CNF_DATA_DIR"] = settings.Saves.Dir } };
        var access = new SaveAccess(new(), () => settings);
        var faults = new List<ModuleFault>();
        using var modules = new ModuleManager(faults.Add);
        var prompts = new List<CloudSaveConflict>();
        var notices = new List<string>();
        Func<bool> choose = () => true;
        var session = new CloudSaveSession(new(settings), access, modules.Save, () => ordinary,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            (conflict, current, _) =>
            {
                prompts.Add(conflict);
                return Task.FromResult(current() && choose());
            }, (_, key) => notices.Add(key), () => { });
        static (Action<long, long>, Action<bool?>) Show() => ((_, _) => { }, _ => { });
        async Task<(CloudBackupSession? Backup, bool Stop)> Prepare()
        {
            using var lease = access.Operations.TryEnter() ?? throw new Exception("Launch lease unavailable.");
            return await session.PrepareAsync(repo, plan, lease, () => true, default);
        }
        async Task<CloudBackupSession> Start()
        {
            var launch = await Prepare();
            if (launch.Stop || launch.Backup?.Run is null || launch.Backup.Client != native)
                throw new Exception("Missing CNF exit baseline.");
            return launch.Backup;
        }
        static string Put(int number, string progress)
        {
            string id = LauncherSaves.SaveFolderSlotId(number);
            var path = Directory.CreateDirectory(Path.Combine(LauncherSaves.CnfSavesDir, "scid-test%5F1", id[9..], "v0")).FullName;
            using var writer = new BinaryWriter(File.Create(Path.Combine(path, "manifest")));
            void Name(string name)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(name);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            Name(id[..8]);
            Name("");
            writer.Write(2);
            Name("Save Game Header");
            Name("Save Game Data");
            File.WriteAllBytes(Path.Combine(path, "0"), [.. new byte[0x24], .. Encoding.Unicode.GetBytes("CNF (42%)\0")]);
            string data = Path.Combine(path, "1");
            File.WriteAllText(data, progress);
            return data;
        }
        string Data(int number) => LauncherSaves.CloudDataPath(WorkshopSaveScope.Capture(settings).CloudSlots()
            .Single(slot => slot.SlotNumber == number));

        var empty = await Start();
        Put(15, "ASAV cloud");
        native.Transfer = _ => throw new HttpRequestException("response lost");
        check(await session.BackupAsync(empty, Show) == CloudBackupResult.Failed && session.CanRetry(empty) &&
            native.LastPost?.SlotId == LauncherSaves.SaveFolderSlotId(15) && native.Uploads == 1,
            "CNF captures the first autosave, hashes blob 1 and uploads the protocol slot");
        var receipt = native.LastPost!;
        byte[] archive = native.LastBytes!;
        native.Transfer = _ => Task.CompletedTask;
        native.ReadList = _ => Task.FromResult(new[] { receipt });
        native.Download = _ => Task.FromResult(archive);
        check(await session.BackupAsync(empty, Show) == CloudBackupResult.Succeeded && native.Uploads == 1,
            "CNF reconciles a lost receipt in the same repository without a second POST");
        UsePlayer("target");
        var restored = await Start();
        check(prompts is [{ Native: true, Local: null, LocalHash: null, Target: 15, Cloud.IsAutosave: true }] &&
            File.ReadAllText(Data(15)) == "ASAV cloud" && await session.BackupAsync(restored, Show) == CloudBackupResult.Skipped,
            "CNF restores into a missing player after consent and captures a new baseline");
        string autosave = Data(15);
        File.WriteAllText(autosave, "ASAV local");
        string manual = Put(3, "ASAV manual");
        File.SetLastWriteTimeUtc(manual, DateTime.UtcNow.AddMinutes(1));
        choose = () => false;
        var declined = await Start();
        check(prompts.Count == 2 && prompts[^1] is { Target: 15, Local.IsAutosave: true } pair &&
            pair.LocalHash == Convert.ToHexString(SHA256.HashData("ASAV local"u8)) &&
            pair.CloudHash == Convert.ToHexString(SHA256.HashData("ASAV cloud"u8)) &&
            File.ReadAllText(autosave) == "ASAV local" && await session.BackupAsync(declined, Show) == CloudBackupResult.Skipped,
            "CNF compares the actual target instead of a newer unrelated manual slot and honors decline");
        choose = () =>
        {
            var stamp = File.GetLastWriteTimeUtc(autosave);
            File.WriteAllText(autosave, "ASAV newer");
            File.SetLastWriteTimeUtc(autosave, stamp);
            return true;
        };
        check((await Prepare()).Stop && File.ReadAllText(autosave) == "ASAV newer",
            "CNF detects a same-length change during confirmation despite preserved timestamps");
        choose = () => true;
        var replaced = await Start();
        check(File.ReadAllText(Data(15)) == "ASAV cloud" && File.ReadAllText(manual) == "ASAV manual" &&
            await session.BackupAsync(replaced, Show) == CloudBackupResult.Skipped,
            "CNF restores only the original autosave and does not re-upload the restore");
        int shown = prompts.Count;
        var changed = await Start();
        string olderAuto = Data(15);
        File.WriteAllText(olderAuto, "ASAV autosave changed");
        File.SetLastWriteTimeUtc(olderAuto, DateTime.UtcNow.AddMinutes(-1));
        File.WriteAllText(manual, "ASAV manual changed");
        check(prompts.Count == shown && await session.BackupAsync(changed, Show) == CloudBackupResult.Succeeded &&
            native.Uploads == 2 && native.LastPost?.SlotId == LauncherSaves.SaveFolderSlotId(3),
            "CNF skips matching progress and uploads only the newest of two changed slots despite unchanged headers");
        receipt = native.LastPost!;
        archive = native.LastBytes!;
        UsePlayer("manual");
        choose = () => { Put(3, "ASAV locally created"); return true; };
        check((await Prepare()).Stop && prompts[^1] is { Local: null, Target: 3 } &&
            File.ReadAllText(Data(3)) == "ASAV locally created", "CNF cannot replace a slot created after an empty preview");
        choose = () => true;
        var manualRestore = await Start();
        check(prompts[^1] is { Local.SlotNumber: 3, Target: 3 } &&
            File.ReadAllText(Data(3)) == "ASAV manual changed" &&
            await session.BackupAsync(manualRestore, Show) == CloudBackupResult.Skipped,
            "CNF manual restores preserve the original slot without an immediate upload");

        UsePlayer("deleted");
        string history = Put(3, "ASAV deleted");
        string container = new FileInfo(history).Directory!.Parent!.FullName;
        string deleted = Directory.CreateDirectory(Path.Combine(container, "v1")).FullName;
        string changedMarker = Path.Combine(container, "v2");
        shown = prompts.Count;
        choose = () => { Directory.CreateDirectory(changedMarker); return true; };
        check((await Prepare()).Stop && prompts.Count == shown + 1 &&
            prompts[^1] is { Native: true, Local: null, LocalHash: null, Target: 3 } &&
            File.ReadAllText(history) == "ASAV deleted" && !Directory.EnumerateFileSystemEntries(deleted).Any() &&
            !Directory.EnumerateFileSystemEntries(changedMarker).Any(),
            "CNF rejects a new empty version during consent even though both previews show an empty slot");
        choose = () => true;
        var undeleted = await Start();
        check(prompts.Count == shown + 2 && prompts[^1] is { Native: true, Local: null, LocalHash: null, Target: 3 } &&
            File.ReadAllText(Data(3)) == "ASAV manual changed" &&
            await session.BackupAsync(undeleted, Show) == CloudBackupResult.Skipped,
            "CNF restores a deleted slot with history only after fresh consent and resets the exit baseline");
        var stale = await Start();
        settings.Ui.SelectedRepo = "recklessfish/CNF-Larp";
        check(await session.BackupAsync(stale, Show) == CloudBackupResult.Invalidated && ordinary.Lists == 0 &&
            ordinary.Uploads == 0 && !Directory.Exists(settings.Saves.Dir) && notices.Count == 0 &&
            faults is [{ Operation: "saves.backup-upload" }], "CNF never uses the ordinary client or save root, including on retry");
    }
}
