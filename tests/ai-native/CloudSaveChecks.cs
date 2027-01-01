using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static LauncherVI.AiChatDrawerPane;

namespace LauncherVI;

// Compiled only in the isolated native test host. The account and slot are synthetic.
public sealed partial class LauncherRepositoryPane
{
    internal static async Task CheckCloudSavesAsync(Window window)
    {
        var runtime = Program.Runtime;
        var settings = runtime.Settings;
        settings.Saves.Dir = Path.Combine(Program.Root, "game", "7952987A", "saves");
        settings.Saves.BackupDir = Path.Combine(Program.Root, "backups");
        string slot = LauncherSaves.SaveFolderSlotId(0);
        string dir = Directory.CreateDirectory(Path.Combine(settings.Saves.Dir, "0009000000000001", "fixture-user", slot, "v1")).FullName;
        File.WriteAllText(Path.Combine(dir, "0"), "ASAV fixture");
        File.WriteAllBytes(Path.Combine(dir, "1"), [.. new byte[0x24], .. Encoding.Unicode.GetBytes("Fixture (42%)\0")]);
        File.WriteAllBytes(Path.Combine(dir, "blobs"), [2, 0, 0, 0]);
        using (var manifest = new BinaryWriter(File.Create(Path.Combine(dir, "manifest"))))
            foreach (var name in new[] { slot[..8], slot[..8], "Save Game Data", "Save Game Header" })
            {
                var bytes = Encoding.UTF8.GetBytes(name);
                manifest.Write(bytes.Length);
                manifest.Write(bytes);
            }

        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var origin = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        Environment.SetEnvironmentVariable("LAUNCHER_AUTH_ORIGIN", origin.AbsoluteUri);
        if (LauncherAccountClient.ResolveAuthOrigins().Single() != origin) throw new InvalidOperationException("Expected loopback only.");
        int login = 0, notices = 0;
        bool enabled = false;
        List<bool?> results = [];
        List<(long Sent, long Total)> uploads = [];
        var pane = new LauncherRepositoryPane
        {
            _access = new(() => settings, LauncherSettingsStore.ReloadLive, LauncherSettingsStore.TryCommit,
                LauncherSettingsChanges.PersistSaveSelection, () => settings.DiskRevision),
            _saveAccess = new(runtime.PortOperation, () => settings),
            _deployment = runtime.PortOperation,
            _transfers = runtime.UpdateCoordinator,
            CaptureCloudSaves = () => LauncherCloudSaveClient.Capture(new PreferenceAccess(() => LauncherAccountClient.CurrentSession, () => LauncherOnlineStatus.AccountRouting,
                () => LauncherOnlineStatus.Current, () => LauncherOnlineStatus.NetworkToken,
                () => { var site = LauncherConnectionRuntime.SiteRouteDecision; return (site.EffectiveSource, site.Automatic); },
                LauncherAccountClient.GetPreferencesAsync, LauncherAccountClient.SavePreferencesAsync), (_, _) => Task.FromResult(false)),
            ReadCloudSavesEnabled = () => enabled,
            SetCloudSavesEnabled = value =>
            {
                if (value && LauncherAccountClient.CurrentSession.Uid <= 0) login++;
                else enabled = value;
            },
            ShowCloudBackup = () => { notices++; uploads.Clear(); return ((sent, total) => uploads.Add((sent, total)), results.Add); },
        };
        window.Content = new Grid { Children = { pane } };
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 2050, 1400));
        window.AppWindow.Show(false);
        await Until(() => pane.IsLoaded, "save page loaded");
        await pane.CheckCloudPromptAsync();
        pane.ShowSection(true, true);
        await Until(() => pane.SaveRowsCurrent && pane._saveCards.Count == 1 && !pane._readingSlots, "single local save");
        Press(pane._saveCards.Single().Card);
        await Until(() => pane.CanUseSelectedSlot && pane.SavesExportButton.IsEnabled && pane.SavesImportToggle.IsEnabled,
            "local import and export available while signed out");
        foreach (var language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            pane.ApplyLanguage(language);
            pane.ApplyLocalization(text.Get);
            foreach (int width in new[] { 938, 440 })
            {
                pane.Width = width;
                pane.UpdateLayout();
                await Until(() => pane.CheckCloudLayout(width), $"{language} save controls fit at {width} DIP");
            }
        }
        ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(pane.XamlRoot)
            .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault();
        async Task Respond(Button button, string id, bool allow)
        {
            Press(button);
            await Until(() => Dialog() is { IsLoaded: true } d && AutomationProperties.GetAutomationId(d) == id, id);
            await ClickDialogAsync(Dialog()!, allow);
            await Until(() => !pane._savesBusy && Dialog() == null, $"{id} closed and released its action");
        }
        await Respond(pane.SaveCloudBackupButton, "SavesCloudSignIn", false);
        await Respond(pane.SavesCloudButton, "SavesCloudSignIn", true);
        if (login != 1 || enabled || notices != 0 || server.Pending()) throw new InvalidOperationException("Unexpected guest activity.");
        var account = new LauncherAccount("fixture", "Fixture", "", []) { Uid = 1 };
        LauncherAccountClient.ResumeStoredToken(LauncherAccountClient.CurrentSession, new("fixture", account, DateTimeOffset.UtcNow.AddHours(1)));
        pane.RefreshCloudSaveAccess();
        await Respond(pane.SaveCloudBackupButton, "SavesCloudEnable", false);
        if (enabled || server.Pending()) throw new InvalidOperationException("Cancellation must not enable backups.");
        pane.SavesCloudToggle.IsOn = true;
        await Until(() => enabled && pane.SavesCloudToggle.IsOn, "cloud preference enabled");
        await Respond(pane.SaveCloudBackupButton, "SavesCloudConfirmBackup", false);
        if (notices != 0 || server.Pending()) throw new InvalidOperationException("Unconfirmed backup started.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var receive = ReceiveCloudSaveAsync(server, slot, timeout.Token);
        await Respond(pane.SaveCloudBackupButton, "SavesCloudConfirmBackup", true);
        var (item, archive) = await receive;
        if (uploads.Count < 2 || uploads[0] != (0, archive.Length) || uploads[^1] != (archive.Length, archive.Length))
            throw new InvalidOperationException("Manual upload progress mismatch.");
        if (notices != 1 || results is not [true] || File.ReadAllText(Path.Combine(dir, "0")) != "ASAV fixture")
            throw new InvalidOperationException("Backup notification or original slot mismatch.");
        Program.Record("PASS confirmed single-slot upload and InfoHost callback");

        async Task<ContentDialog> WaitForDialog(string id)
        {
            await Until(() => Dialog() is { IsLoaded: true } d && AutomationProperties.GetAutomationId(d) == id, id);
            return Dialog()!;
        }
        async Task<ContentDialog> Browse()
        {
            Press(pane.SavesCloudButton);
            await SendCloudFixtureAsync(server, "", JsonSerializer.SerializeToUtf8Bytes(new { ok = true, items = new[] { item } }, LauncherData.Json), timeout.Token);
            return await WaitForDialog("SavesCloudList");
        }
        var list = await Browse();
        if (list.IsPrimaryButtonEnabled || list.IsSecondaryButtonEnabled) throw new InvalidOperationException("Unselected cloud item enabled.");
        FindCloudChoice(list, "SavesCloudItem_0")!.IsChecked = true;
        await ClickDialogAsync(list, true);
        await SendCloudFixtureAsync(server, "/" + item.Id, archive, timeout.Token);
        var targets = await WaitForDialog("SavesSlotTargets");
        if (FindCloudChoice(targets, "SavesTarget_1")?.IsChecked != true)
            throw new InvalidOperationException("Restore must suggest a free slot.");
        await ClickDialogAsync(targets, true);
        await Until(() => !pane._savesBusy && !pane._readingSlots && pane._saveCards.Count == 2, "cloud restore into free slot");
        var copy = pane._saveCards.Single(c => c.Choice.Slot.SlotNumber == 1).Choice.Slot;
        if (File.ReadAllText(Path.Combine(copy.Dir, copy.Version, "0")) != "ASAV fixture" || File.ReadAllText(Path.Combine(dir, "0")) != "ASAV fixture")
            throw new InvalidOperationException("Restored or original slot mismatch.");
        await Browse();
        LauncherAccountClient.ResumeStoredToken(LauncherAccountClient.CurrentSession, new("other", account with { Uid = 2 }));
        pane.RefreshCloudSaveAccess();
        await Until(() => !pane._savesBusy && Dialog() == null, "account switch closes old list");
        pane.SavesCloudToggle.IsOn = false;
        await Until(() => !enabled && pane.SavesExportButton.IsEnabled, "disabling cloud keeps local export available");

        // Replay an actual persisted decision and one normal exit through the same
        // loopback transport, without starting the game or using a personal profile.
        if (!CloudSaveConsent.Commit(pane._access, null, 0) || CloudSaveConsent.Commit(pane._access, null, 1) ||
            !CloudSaveConsent.Commit(pane._access, 0, 1) || LauncherSettingsStore.Reload().Saves.CloudBackupOwner != 1)
            throw new InvalidOperationException("Cloud preference must survive a reload and reject stale edits.");
        LauncherAccountClient.ResumeStoredToken(LauncherAccountClient.CurrentSession, new("fixture", account));
        var plan = new LaunchPlan { Env = { ["LARP_DATA_DIR"] = Path.Combine(Program.Root, "game") } };
        settings.Ui.SelectedRepo = "fixture";
        var progress = Path.Combine(dir, "0");
        File.WriteAllText(progress, "ASAV before");
        File.WriteAllText(Path.Combine(copy.Dir, copy.Version, "0"), "ASAV before");
        var baseline = CloudSaveRun.Capture(settings, "fixture", plan, timeout.Token)
            ?? throw new InvalidOperationException("Missing exit backup baseline.");
        using var modules = new ModuleManager(fault => Program.Fail(new InvalidOperationException(fault.ToString())));
        var session = new CloudSaveSession(pane._access, pane._saveAccess, modules.Save, pane.CaptureCloudSaves,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), () => { });
        if (!session.Enabled()) throw new InvalidOperationException("Save session lost its owner.");
        var automatic = new CloudBackupSession(baseline, pane.CaptureCloudSaves()!, 0);
        File.WriteAllText(progress, "ASAV fixture");
        var transfer = ReceiveCloudSaveAsync(server, slot, timeout.Token);
        if (await session.BackupAsync(automatic, pane.ShowCloudBackup) != CloudBackupResult.Succeeded ||
            session.CanRetry(automatic))
            throw new InvalidOperationException("The verified upload must complete the exit backup.");
        var (_, automaticArchive) = await transfer;
        if (uploads.Count < 2 || uploads[0] != (0, automaticArchive.Length) || uploads[^1] != (automaticArchive.Length, automaticArchive.Length))
            throw new InvalidOperationException("Automatic upload progress mismatch.");
        await session.BackupAsync(automatic, pane.ShowCloudBackup);
        if (notices != 2 || results is not [true, true] || server.Pending())
            throw new InvalidOperationException("Exit backup must upload one changed slot exactly once.");
        if (await session.BackupAsync(automatic with { Revision = -1 }, () => throw new InvalidOperationException())
            != CloudBackupResult.Invalidated) throw new InvalidOperationException("Accepted a stale backup.");
        Program.Record("PASS persisted opt-in, stale decision and automatic exit upload");
        // Consume the whole POST but close the connection before the receipt.
        // A retry must recover via the account list without sending a second ZIP.
        var faults = new List<ModuleFault>();
        using (var lost = new ModuleManager(faults.Add))
        {
            var retrySession = new CloudSaveSession(pane._access, pane._saveAccess, lost.Save, pane.CaptureCloudSaves,
                _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
                (_, _, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), () => { });
            var pending = new CloudBackupSession(baseline, pane.CaptureCloudSaves()!, 0);
            var received = ReceiveCloudSaveAsync(server, slot, timeout.Token, loseReceipt: true);
            if (await retrySession.BackupAsync(pending, pane.ShowCloudBackup, timeout.Token) != CloudBackupResult.Failed ||
                !retrySession.CanRetry(pending) || faults is not [{ Module: ModuleId.Save, Operation: "saves.backup-upload" }])
                throw new InvalidOperationException("An uncertain upload must offer a deliberate retry.");
            var (stored, _) = await received;
            var catalog = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, items = new[] { stored } }, LauncherData.Json);
            var query = SendCloudFixtureAsync(server, "", catalog, timeout.Token);
            var reconciled = await retrySession.BackupAsync(pending, pane.ShowCloudBackup, timeout.Token);
            await query;
            if (reconciled != CloudBackupResult.Succeeded || retrySession.CanRetry(pending) ||
                faults.Count != 1 || results is not [true, true, false, true] || server.Pending())
                throw new InvalidOperationException("The same confirmed archive must not be sent twice.");
            Program.Record("PASS lost upload response reconciled by slot and checksum without a second POST");
        }
        await pane.CheckCloudLaunchAsync(server, plan, item, archive, progress, Path.Combine(copy.Dir, copy.Version, "0"), account);
        LauncherAccountClient.ResumeStoredToken(LauncherAccountClient.CurrentSession, new("fixture", account));
        enabled = true;
        pane.RefreshCloudSaveAccess();
        await pane.CheckCnfSavesAsync(server, WaitForDialog, Respond);
        await SettingsPane.CheckGameExitAsync(window, pane.DialogTheme());
    }

    private async Task CheckCloudLaunchAsync(TcpListener server, LaunchPlan plan, CloudSaveItem item, byte[] archive,
        string first, string latest, LauncherAccount account)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var settings = _saveAccess.ReadSettings();
        // The source is slot 0. A newer manual save in slot 1 is the progress the game would load.
        File.WriteAllText(first, "ASAV earlier");
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddHours(-2));
        File.WriteAllText(latest, "ASAV fixture");
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(latest)!, "1"),
            [.. new byte[0x24], .. Encoding.Unicode.GetBytes("Local (51%)\0")]);
        File.SetLastWriteTimeUtc(latest, DateTime.UtcNow.AddHours(-1));
        var older = item with { Id = new string('b', 32), CreatedAt = item.CreatedAt.AddHours(-1) };
        var list = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, items = new[] { older, item } }, LauncherData.Json);
        int prompts = 0;
        async Task<CloudLaunchResult> Prepare(Func<CloudSaveConflict, Task<bool>>? choose = null, byte[]? payload = null, Func<bool>? current = null)
        {
            using var operation = _saveAccess.Operations.TryEnter() ?? throw new InvalidOperationException("Launch lease unavailable.");
            var client = CaptureCloudSaves!() ?? throw new InvalidOperationException("Expected synthetic login.");
            var pending = CloudSaveLaunch.PrepareAsync(_saveAccess, operation, "fixture", plan, client, () => true,
                conflict => { prompts++; return choose?.Invoke(conflict) ?? Task.FromResult(false); }, ct, current ?? (() => true));
            await SendCloudFixtureAsync(server, "", list, ct);
            await SendCloudFixtureAsync(server, "/" + item.Id, payload ?? archive, ct);
            return await pending;
        }

        using (var operation = _saveAccess.Operations.TryEnter() ?? throw new InvalidOperationException("Launch lease unavailable."))
        {
            var client = CaptureCloudSaves!() ?? throw new InvalidOperationException("Expected synthetic login.");
            LauncherOnlineStatus.SetManualOffline(true);
            try
            {
                var offline = await CloudSaveLaunch.PrepareAsync(_saveAccess, operation, "fixture", plan, client, () => true,
                    _ => { prompts++; return Task.FromResult(false); }, ct, () => true);
                if (offline.Stop || prompts != 0 || server.Pending()) throw new InvalidOperationException("Unexpected offline comparison.");
            }
            finally { LauncherOnlineStatus.SetManualOffline(false); }
        }
        Program.Record("PASS offline launch skips cloud requests and comparison");
        var equal = await Prepare();
        if (equal.Stop || equal.Notice is not null || equal.Run is null || prompts != 0)
            throw new InvalidOperationException("Matching payloads in different slots must not trigger a prompt.");
        File.WriteAllText(latest, "ASAV changed");
        var damaged = (byte[])archive.Clone();
        damaged[^1] ^= 1;
        var rejected = await Prepare(payload: damaged);
        if (rejected.Stop || rejected.Notice is null || prompts != 0 || File.ReadAllText(latest) != "ASAV changed")
            throw new InvalidOperationException("An invalid cloud archive must leave local progress playable.");
        Program.Record("PASS launch compares actual progress across slots and rejects a corrupt download");

        foreach (var language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            bool replace = language == "ja";
            var result = await Prepare(async conflict =>
            {
                if (conflict.Local?.SlotNumber != 1 || conflict.LocalHash is null || conflict.Cloud.SlotNumber != 0 || conflict.Target != 1 ||
                    conflict.UploadedAt != item.CreatedAt || conflict.LocalHash == conflict.CloudHash)
                    throw new Exception("Conflict preview chose the wrong slots or progress.");
                var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
                var dialog = CloudSaveConsent.CreateConflict(XamlRoot, DialogTheme(), text, conflict);
                var shown = LauncherDialog.ShowSerializedAsync(dialog, "saves");
                await Until(() => dialog.IsLoaded, $"{language} cloud comparison");
                dialog.UpdateLayout();
                if (dialog.DefaultButton != ContentDialogButton.Close || dialog.CloseButtonText != text.Get("savesCloudKeepLocal") ||
                    dialog.PrimaryButtonText != text.Get("savesCloudUseRemote"))
                    throw new Exception("Cloud replacement must require explicit approval.");
                CheckSummary("SavesCloudLocal", "Local (51%)", conflict.Local, conflict.LocalHash);
                CheckSummary("SavesCloudRemote", "Fixture (42%)", conflict.Cloud, conflict.CloudHash);
                await ClickDialogAsync(dialog, replace);
                return await shown == ContentDialogResult.Primary;

                void CheckSummary(string id, string title, SaveSlot slot, string hash)
                {
                    var panel = FindCloudControl<StackPanel>(dialog, id) ?? throw new Exception(id);
                    string labels = string.Join(" ", panel.Children.OfType<TextBlock>().Select(block => block.Text));
                    if (panel.ActualWidth <= 0 || !labels.Contains(title) || !labels.Contains(slot.ModifiedLabel) ||
                        !labels.Contains(slot.SizeLabel) || !labels.Contains(hash[..12]))
                        throw new Exception($"Incomplete progress summary {id} in {language}.");
                }
            });
            if (result.Stop || result.Run is null || result.Notice is not null || File.ReadAllText(first) != "ASAV earlier" ||
                File.ReadAllText(latest) != (replace ? "ASAV fixture" : "ASAV changed") || result.Run.LatestChange(settings, ct) is not null)
                throw new InvalidOperationException($"Unexpected local save or exit backup baseline in {language}.");
        }
        bool HasPreviousProgress(string file)
        {
            using var backup = ZipFile.OpenRead(file);
            var path = Path.GetRelativePath(settings.Saves.Dir, latest).Replace('\\', '/');
            if (backup.GetEntry(path) is not { } entry) return false;
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd() == "ASAV changed";
        }
        if (prompts != 4 || !Directory.EnumerateFiles(LauncherSaves.BackupDirOf(settings), "*.zip").Any(HasPreviousProgress))
            throw new InvalidOperationException("Expected a fresh comparison on each launch and a safety backup before replacement.");
        if ((await Prepare()).Stop || prompts != 4) throw new InvalidOperationException("A restored save must compare equal on the next launch.");
        Program.Record("PASS four-language launch comparison, keep local, confirmed replacement and fresh exit baseline");

        File.WriteAllText(latest, "ASAV changed");
        var changed = await Prepare(_ =>
        {
            var modified = File.GetLastWriteTimeUtc(latest);
            File.WriteAllText(latest, "ASAV revised");
            File.SetLastWriteTimeUtc(latest, modified);
            return Task.FromResult(true);
        });
        if (prompts != 5 || !changed.Stop || changed.Notice is null || File.ReadAllText(latest) != "ASAV revised")
            throw new InvalidOperationException("A changed local payload must invalidate the confirmation even with identical size and time.");
        bool selected = true;
        var stale = await Prepare(_ =>
        {
            selected = false;
            return Task.FromResult(true);
        }, current: () => DispatcherQueue.HasThreadAccess && selected);
        if (prompts != 6 || !stale.Stop || stale.Run != null || File.ReadAllText(latest) != "ASAV revised")
            throw new InvalidOperationException("Stale launch selection must invalidate cloud replacement.");
        Program.Record("PASS changed launch selection rejects cloud replacement");
        var switched = await Prepare(_ =>
        {
            LauncherAccountClient.ResumeStoredToken(LauncherAccountClient.CurrentSession, new("other", account with { Uid = 2 }));
            return Task.FromResult(true);
        });
        if (prompts != 7 || !switched.Stop || File.ReadAllText(latest) != "ASAV revised" || server.Pending())
            throw new InvalidOperationException("An account change must invalidate the open confirmation.");
        Program.Record("PASS changed progress and changed account invalidate a cloud confirmation");
    }

    private static RadioButton? FindCloudChoice(DependencyObject root, string id) => FindCloudControl<RadioButton>(root, id);

    private static T? FindCloudControl<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        if (root is T element && AutomationProperties.GetAutomationId(element) == id) return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindCloudControl<T>(VisualTreeHelper.GetChild(root, i), id) is { } result) return result;
        return null;
    }

    private async Task CheckCloudPromptAsync()
    {
        if (!CloudSaveConsent.ShouldAsk(null) || CloudSaveConsent.ShouldAsk(0) || CloudSaveConsent.ShouldAsk(1) ||
            CloudSaveConsent.IsEnabled(null, 1) || CloudSaveConsent.IsEnabled(0, 0) ||
            CloudSaveConsent.IsEnabled(1, 2) || !CloudSaveConsent.IsEnabled(1, 1))
            throw new InvalidOperationException("Cloud opt-in must be specific to one signed-in account.");
        var text = new LauncherText(CultureInfo.GetCultureInfo("en"), "en");
        foreach (bool signedIn in new[] { false, true })
        {
            var dialog = CloudSaveConsent.Create(XamlRoot, DialogTheme(), text, signedIn);
            if (dialog.PrimaryButtonText != text.Get(signedIn ? "savesCloudEnable" : "savesCloudSignInEnable") ||
                dialog.SecondaryButtonText != text.Get("savesCloudDecline") || dialog.CloseButtonText != text.Get("savesCloudLater"))
                throw new InvalidOperationException("Unexpected cloud prompt actions.");
            var result = LauncherDialog.ShowSerializedAsync(dialog, "saves");
            await Until(() => dialog.IsLoaded, $"first-run cloud choice, signed in = {signedIn}");
            await ClickDialogAsync(dialog, signedIn);
            if (await result != (signedIn ? ContentDialogResult.Primary : ContentDialogResult.None))
                throw new InvalidOperationException("Unexpected cloud prompt result.");
        }
    }

    private bool CheckCloudLayout(int width)
    {
        if (_readingSlots || !SaveRowsCurrent || Math.Abs(ActualWidth - width) > 1 ||
            Grid.GetRow(SavesCloudActions) != (width < 520 ? 1 : 0)) return false;
        var actions = SavesCloudActions.TransformToVisual(SavesCloudText).TransformPoint(default);
        if (actions.X + 1 < SavesCloudText.ActualWidth && actions.Y + 1 < SavesCloudText.ActualHeight) return false;
        var stops = FocusStops();
        foreach (Control control in new Control[] { SavesCloudToggle, SavesCloudButton, SaveCloudBackupButton, SavesExportButton })
        {
            var left = control.TransformToVisual(this).TransformPoint(default).X;
            if (!stops.Contains(control) || control.ActualWidth < 32 || left < -1 || left + control.ActualWidth > ActualWidth + 1 ||
                string.IsNullOrEmpty(AutomationProperties.GetName(control))) return false;
        }
        return !SaveCloudBackupLabel.IsTextTrimmed && !SavesCloudLabel.IsTextTrimmed && !SavesCloudEnabledLabel.IsTextTrimmed;
    }

    private static async Task<(CloudSaveItem Item, byte[] Archive)> ReceiveCloudSaveAsync(TcpListener server,
        string slot, CancellationToken ct, bool loseReceipt = false, string? nativeEntry = null)
    {
        using var client = await server.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1, false, leaveOpen: true);
        if (await reader.ReadLineAsync(ct) != "POST /api/launcher/cloud-saves HTTP/1.1") throw new InvalidDataException("Unexpected request.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
        {
            string[] pair = line.Split(':', 2);
            headers.Add(pair[0], pair[1].Trim());
        }
        int length = int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture);
        if (length is <= 0 or > 65536 || headers["Authorization"] != "Bearer fixture" || headers["X-Save-Slot"] != slot)
            throw new InvalidDataException("Unexpected upload metadata.");
        string? format = nativeEntry is null ? null : "cnf-v1";
        if (headers.GetValueOrDefault("X-Save-Format") != format) throw new InvalidDataException("Unexpected save format.");
        var body = new char[length];
        if (await reader.ReadBlockAsync(body.AsMemory(), ct) != length) throw new EndOfStreamException();
        var bytes = Encoding.Latin1.GetBytes(body);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var data = new StreamReader(zip.GetEntry(nativeEntry ?? "0")!.Open());
        if (zip.Entries.Count != (nativeEntry is null ? 4 : 3) || data.ReadToEnd() != "ASAV fixture") throw new InvalidDataException("Unexpected save payload.");
        var item = new CloudSaveItem(new string('a', 32), DateTimeOffset.UtcNow, length,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), slot, format);
        if (loseReceipt) return (item, bytes);
        var reply = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, item, format }, LauncherData.Json);
        await WriteCloudResponseAsync(stream, reply, "application/json", format, ct);
        return (item, bytes);
    }

    private static async Task SendCloudFixtureAsync(TcpListener server, string suffix, byte[] reply, CancellationToken ct,
        bool cnf = false, bool delete = false)
    {
        using var client = await server.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1, false, leaveOpen: true);
        string method = delete ? "DELETE" : "GET";
        if (await reader.ReadLineAsync(ct) != $"{method} /api/launcher/cloud-saves{suffix} HTTP/1.1")
            throw new InvalidDataException("Unexpected cloud request.");
        string? format = null;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            if (line.StartsWith("X-Save-Format:", StringComparison.OrdinalIgnoreCase)) format = line.Split(':')[1].Trim();
        if (format != (cnf ? "cnf-v1" : null)) throw new InvalidDataException("Unexpected cloud format.");
        await WriteCloudResponseAsync(stream, reply, delete || suffix.Length == 0 ? "application/json" : "application/zip", format, ct);
    }

    private static async Task WriteCloudResponseAsync(Stream stream, byte[] reply, string type, string? format, CancellationToken ct)
    {
        var marker = format is null ? "" : $"X-Save-Format: {format}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {reply.Length}\r\nContent-Type: {type}\r\n{marker}Connection: close\r\n\r\n"), ct);
        await stream.WriteAsync(reply, ct);
    }
}

public sealed partial class SettingsPane
{
    // Reuse the off-screen, non-activating cloud fixture. Only the general settings
    // surface is visible in its XAML tree and the edit transaction stays in memory.
    internal static async Task CheckGameExitAsync(Window window, LauncherDialogTheme theme)
    {
        var live = new LauncherSettings();
        int writes = 0;
        bool accept = false;
        bool Commit(Func<LauncherSettings, bool> edit, Action<LauncherSettings, LauncherSettings> publish)
        {
            writes++;
            var draft = new LauncherSettings();
            draft.Launch.ExitAfterGame = live.Launch.ExitAfterGame;
            draft.Launch.MemoryCleanup = live.Launch.MemoryCleanup;
            if (!edit(draft)) throw new InvalidOperationException("Unexpected general preference rejection.");
            bool exitChanged = draft.Launch.ExitAfterGame != live.Launch.ExitAfterGame;
            bool memoryChanged = draft.Launch.MemoryCleanup != live.Launch.MemoryCleanup;
            if (exitChanged == memoryChanged)
                throw new InvalidOperationException("A picker should change exactly one preference.");
            if (!accept) return false;
            publish(live, draft);
            return true;
        }

        var pane = new SettingsPane
        {
            _access = new(() => live, () => throw new NotSupportedException(), Commit,
                (_, _) => throw new NotSupportedException(), () => null),
            _personalizationTheme = theme, _isOpen = true, _reduceMotion = true,
            Width = 938, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Visible
        };
        pane._selectedIndex = Array.IndexOf(pane._categories, pane.GeneralButton);
        pane.DetailHost.Visibility = pane.DetailPane.Visibility = pane.GeneralSettingsScrollViewer.Visibility = Visibility.Visible;
        pane.OverlayRoot.Opacity = 1;
        pane.DrawerTranslation.X = 0;
        window.Content = new Grid { Children = { pane } };
        await Until(() => pane.IsLoaded && pane.XamlRoot != null, "exit preferences loaded in the cloud test window");

        var combo = pane.GameExitComboBox;
        var memory = pane.MemoryCleanupComboBox;
        foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            string Label(string key) => text.Get(key) is { Length: > 0 } value && value != key
                ? value : throw new InvalidOperationException($"{language}: missing {key}");
            int before = writes;
            pane._launcherText = text;
            pane._text = text.Get;
            pane.UpdateAppearanceLabels();
            pane.UpdateAppearanceControls();
            if (live.Launch.ExitAfterGame || combo.SelectedIndex != 0 || pane.GameExitSaveError.IsOpen ||
                writes != before || combo.Items.Count != 2 ||
                combo.Items[0] is not ComboBoxItem { Tag: "show" } show || !Equals(show.Content, Label("settingsGameExitShow")) ||
                combo.Items[1] is not ComboBoxItem { Tag: "exit" } quit || !Equals(quit.Content, Label("settingsGameExitQuit")) ||
                pane.GameExitLabel.Text != Label("settingsGameExitLabel") ||
                pane.GameExitDescription.Text != Label("settingsGameExitDescription") ||
                AutomationProperties.GetAutomationId(combo) != "GameExitComboBox" ||
                AutomationProperties.GetLabeledBy(combo) != pane.GameExitLabel ||
                AutomationProperties.GetHelpText(combo) != pane.GameExitDescription.Text)
                throw new InvalidOperationException($"{language}: exit preference default, labels or accessibility");
            if (live.Launch.MemoryCleanup != MemoryCleanupMode.LowMemory || memory.SelectedIndex != 1 ||
                pane.MemoryCleanupSaveError.IsOpen || memory.Items.Count != 3 ||
                memory.Items[0] is not ComboBoxItem { Tag: "off" } off || !Equals(off.Content, Label("memoryCleanupOff")) ||
                memory.Items[1] is not ComboBoxItem { Tag: "low" } low || !Equals(low.Content, Label("memoryCleanupLow")) ||
                memory.Items[2] is not ComboBoxItem { Tag: "always" } always || !Equals(always.Content, Label("memoryCleanupAlways")) ||
                pane.MemoryCleanupLabel.Text != Label("memoryCleanupLabel") ||
                pane.MemoryCleanupDescription.Text != Label("memoryCleanupDescription") ||
                AutomationProperties.GetAutomationId(memory) != "MemoryCleanupComboBox" ||
                AutomationProperties.GetLabeledBy(memory) != pane.MemoryCleanupLabel ||
                AutomationProperties.GetHelpText(memory) != pane.MemoryCleanupDescription.Text)
                throw new InvalidOperationException($"{language}: memory cleanup default, labels or accessibility");

            accept = true;
            combo.SelectedIndex = 1;
            await Until(() => live.Launch.ExitAfterGame && writes == before + 1, $"{language} choose quit after game");
            pane.UpdateAppearanceControls();
            if (combo.SelectedIndex != 1 || writes != before + 1)
                throw new InvalidOperationException($"{language}: reloading the choice must not write it again.");
            accept = false;
            combo.SelectedIndex = 0;
            await Until(() => combo.SelectedIndex == 1 && live.Launch.ExitAfterGame && writes == before + 2 &&
                pane.GameExitSaveError.IsOpen && pane.GameExitSaveError.Message == Label("settingsGameExitSaveFailed"),
                $"{language} rejected edit restores the last saved choice");
            foreach (int width in new[] { 938, 440 })
            {
                pane.Width = width;
                pane.UpdateLayout();
                await Until(() => pane.CheckGeneralPickerLayout(width, pane.GameExitCard, combo, pane.GameExitLabel,
                    pane.GameExitDescription, pane.GameExitSaveError), $"{language} exit option and error fit at {width} DIP");
            }
            accept = true;
            memory.SelectedIndex = 2;
            await Until(() => live.Launch.MemoryCleanup == MemoryCleanupMode.Always &&
                live.Launch.ExitAfterGame && writes == before + 3, $"{language} opt in to cleanup on every launch");
            pane.UpdateAppearanceControls();
            if (memory.SelectedIndex != 2 || combo.SelectedIndex != 1 || writes != before + 3)
                throw new InvalidOperationException($"{language}: preference reload issued a write or lost the exit choice.");
            accept = false;
            memory.SelectedIndex = 0;
            await Until(() => memory.SelectedIndex == 2 && live.Launch.MemoryCleanup == MemoryCleanupMode.Always &&
                live.Launch.ExitAfterGame && writes == before + 4 && pane.MemoryCleanupSaveError.IsOpen &&
                pane.MemoryCleanupSaveError.Message == Label("memoryCleanupSaveFailed"),
                $"{language} rejected cleanup edit restores the previous choice");
            foreach (int width in new[] { 938, 440 })
            {
                pane.Width = width;
                pane.UpdateLayout();
                await Until(() => pane.CheckGeneralPickerLayout(width, pane.MemoryCleanupCard, memory,
                    pane.MemoryCleanupLabel, pane.MemoryCleanupDescription, pane.MemoryCleanupSaveError),
                    $"{language} cleanup option and error fit at {width} DIP");
            }
            accept = true;
            memory.SelectedIndex = 0;
            await Until(() => live.Launch.MemoryCleanup == MemoryCleanupMode.Off && !pane.MemoryCleanupSaveError.IsOpen &&
                live.Launch.ExitAfterGame && writes == before + 5, $"{language} disable cleanup without changing exit");
            combo.SelectedIndex = 0;
            await Until(() => !live.Launch.ExitAfterGame && !pane.GameExitSaveError.IsOpen && writes == before + 6,
                $"{language} successful edit clears the inline error");
            var review = pane.ReviewPage(pane.GeneralButton);
            if (review.Changes.Count != 1 || review.Changes[0].Title != Label("memoryCleanupLabel") ||
                review.Changes[0].Current != Label("memoryCleanupOff") ||
                review.Changes[0].Default != Label("memoryCleanupLow") || !review.Reset())
                throw new InvalidOperationException($"{language}: review must reset memory cleanup to low memory only.");
            pane.UpdateAppearanceControls();
            if (live.Launch.MemoryCleanup != MemoryCleanupMode.LowMemory || memory.SelectedIndex != 1 ||
                live.Launch.ExitAfterGame || combo.SelectedIndex != 0 || writes != before + 7)
                throw new InvalidOperationException($"{language}: reset must be a single write.");

            var unavailable = GameBackupDialog.Create(pane.XamlRoot, theme, text, canRetry: false);
            if (!string.IsNullOrEmpty(unavailable.PrimaryButtonText) ||
                unavailable.SecondaryButtonText != Label("gameExitAnyway") ||
                unavailable.CloseButtonText != Label("gameExitReturn") || unavailable.DefaultButton != ContentDialogButton.Close ||
                unavailable.Content is not ScrollViewer { Content: TextBlock message } || message.Text != Label("gameExitCloudUnavailable"))
                throw new InvalidOperationException($"{language}: a missing save baseline cannot be retried.");
            var dialog = GameBackupDialog.Create(pane.XamlRoot, theme, text);
            if (AutomationProperties.GetAutomationId(dialog) != "GameExitCloudFailed" ||
                dialog.Title is not TextBlock title || title.Text != Label("gameExitCloudFailedTitle") ||
                dialog.Content is not ScrollViewer { Content: TextBlock body } || body.Text != Label("gameExitCloudFailedBody") ||
                dialog.PrimaryButtonText != Label("gameExitCloudRetry") || dialog.SecondaryButtonText != Label("gameExitAnyway") ||
                dialog.CloseButtonText != Label("gameExitReturn") || dialog.DefaultButton != ContentDialogButton.Close)
                throw new InvalidOperationException($"{language}: unsafe or untranslated cloud failure actions.");
            var shown = LauncherDialog.ShowSerializedAsync(dialog, "saves");
            await Until(() => dialog.IsLoaded, $"{language} cloud failure offers retry, quit and return");
            await ClickDialogAsync(dialog, false);
            if (await shown != ContentDialogResult.None)
                throw new InvalidOperationException($"{language}: closing the dialog must return to the launcher.");
            foreach (var (canRetry, retry) in new[] { (true, true), (true, false), (false, false) })
            {
                var choice = GameBackupDialog.Create(pane.XamlRoot, theme, text, canRetry);
                var decision = LauncherDialog.ShowSerializedAsync(choice, "saves");
                string name = retry ? "PrimaryButton" : "SecondaryButton";
                await Until(() => FindButton(choice, name) is { IsEnabled: true, Visibility: Visibility.Visible },
                    $"{language} {name} available (retry offered = {canRetry})");
                Press(FindButton(choice, name)!);
                if (await decision != (retry ? ContentDialogResult.Primary : ContentDialogResult.Secondary))
                    throw new InvalidOperationException($"{language}: unexpected retry or explicit quit action.");
            }
        }
    }

    private bool CheckGeneralPickerLayout(int width, Border card, ComboBox combo, TextBlock title,
        TextBlock description, InfoBar alert)
    {
        bool stacked = width == 440;
        if (Math.Abs(ActualWidth - width) > 1 || card.ActualWidth <= 0 || combo.ActualWidth < 100 ||
            alert.ActualHeight <= 0 || description.ActualHeight <= 0 || title.IsTextTrimmed || description.IsTextTrimmed ||
            Grid.GetRow(combo) != (stacked ? 1 : 0)) return false;
        var field = combo.TransformToVisual(card).TransformPoint(default);
        var label = description.TransformToVisual(card).TransformPoint(default);
        var error = alert.TransformToVisual(card).TransformPoint(default);
        double end = label.Y + description.ActualHeight;
        return field.X >= -1 && field.X + combo.ActualWidth <= card.ActualWidth + 1 &&
            (stacked ? field.Y + 1 >= end : field.X + 1 >= label.X + description.ActualWidth) &&
            error.Y + 1 >= Math.Max(end, field.Y + combo.ActualHeight) &&
            error.X >= -1 && error.X + alert.ActualWidth <= card.ActualWidth + 1;
    }
}
