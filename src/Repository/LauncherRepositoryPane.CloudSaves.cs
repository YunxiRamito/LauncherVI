using System.IO;
using System.Net;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane
{
    internal Func<LauncherCloudSaveClient?>? CaptureCloudSaves { get; set; }
    internal Func<bool>? ReadCloudSavesEnabled { get; set; }
    internal Action<bool>? SetCloudSavesEnabled { get; set; }
    internal Func<(Action<long, long> Report, Action<bool?> Finish)>? ShowCloudBackup { get; set; }
    internal CancellationToken SaveLifetime { get; set; }
    internal FrameworkElement CloudPreferenceTarget => SavesCloudToggle;
    private bool _readingCloudPreference;
    private LauncherCloudSaveClient? _cloudSession;
    private CancellationTokenSource? _cloudSaveWork;

    private void RequestCloudSavePreference(bool enabled)
    {
        try { SetCloudSavesEnabled?.Invoke(enabled); }
        catch (Exception error) when (IsFolderError(error)) { ShowSavesNotice("savesPreferenceFailed"); }
        finally { RefreshCloudSaveAccess(); }
    }

    internal void RefreshCloudSaveAccess()
    {
        bool enabled = ReadCloudSavesEnabled?.Invoke() == true;
        if (_cloudSession is not null && (!enabled || !_cloudSession.IsCurrent)) _cloudSaveWork?.Cancel();
        _readingCloudPreference = true;
        try { SavesCloudToggle.IsOn = enabled; }
        finally { _readingCloudPreference = false; }
        bool online = CaptureCloudSaves?.Invoke() is not null;
        void Describe(Button button, string label, string hint)
        {
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, Get(!online ? "savesCloudLogin" : enabled ? hint : "savesCloudEnabledHint"));
        }
        Describe(SavesCloudButton, SavesCloudLabel.Text, "savesCloudTitle");
        Describe(SaveCloudBackupButton, SaveCloudBackupLabel.Text, "savesCloudConsent");
    }

    // A queued dialog must never reveal an old account's list after sign-out or navigation.
    private async Task<ContentDialogResult> ShowSlotDialogAsync(ContentDialog dialog, CancellationToken ct)
    {
        if (!ct.CanBeCanceled) return await LauncherDialog.ShowSerializedAsync(dialog, "saves");
        var queue = DispatcherQueue;
        dialog.Opened += (_, _) => { if (ct.IsCancellationRequested) dialog.Hide(); };
        using var close = ct.Register(() => queue.TryEnqueue(() =>
        {
            if (dialog.IsLoaded) dialog.Hide();
        }));
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "saves", () => !ct.IsCancellationRequested);
        ct.ThrowIfCancellationRequested();
        return result ?? ContentDialogResult.None;
    }

    private ContentDialog CloudDialog(string id, string title, StackPanel body, string? action, string? secondary = null)
    {
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get(title), body,
            primaryButtonText: action is null ? null : Get(action),
            secondaryButtonText: secondary is null ? null : Get(secondary),
            closeButtonText: Get(action is null || secondary is not null ? "errorDialogClose" : "cancel"),
            defaultButton: ContentDialogButton.Close);
        ApplySaveDialogPalette(dialog);
        AutomationProperties.SetAutomationId(dialog, id);
        dialog.Opened += (_, _) => AnimateSlotCard(body);
        return dialog;
    }

    private async Task RunCloudSaveAsync(bool backup)
    {
        if (XamlRoot is null || SaveLifetime.IsCancellationRequested || (backup && !CanUseSelectedSlot) ||
            !BeginSaveWork(requireRows: backup)) return;
        int generation = _saveViewGeneration;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(SaveLifetime);
        _cloudSaveWork = work;
        try
        {
            var client = CaptureCloudSaves?.Invoke();
            if (client is null)
            {
                if (LauncherOnlineStatus.ManualOffline) { ShowSavesNotice("contentCheckOffline"); return; }
                if (LauncherOnlineStatus.AccountsDisabled) { ShowSavesNotice("accountIpDisabled"); return; }
                var signIn = CloudDialog("SavesCloudSignIn", "savesCloudTitle",
                    new StackPanel { Spacing = 8, Children =
                    {
                        FolderLabel(Get("savesCloudLogin"), 14),
                        FolderLabel(Get("savesCloudEnabledHint"), 13, muted: true),
                    } }, "savesCloudSignInEnable");
                if (await ShowSlotDialogAsync(signIn, work.Token) == ContentDialogResult.Primary && IsCurrentSaveView(generation))
                    RequestCloudSavePreference(true);
                return;
            }
            if (ReadCloudSavesEnabled?.Invoke() != true)
            {
                var enable = CloudDialog("SavesCloudEnable", "savesCloudEnabled",
                    new StackPanel { Children = { FolderLabel(Get("savesCloudEnabledHint"), 14) } }, "savesCloudEnabled");
                if (await ShowSlotDialogAsync(enable, work.Token) != ContentDialogResult.Primary || !client.IsCurrent) return;
                RequestCloudSavePreference(true);
                if (!client.IsCurrent || ReadCloudSavesEnabled?.Invoke() != true) return;
            }
            _cloudSession = client;
            if (backup) await BackupCloudSlotAsync(client, work.Token);
            else await BrowseCloudSavesAsync(client, work.Token);
        }
        catch (Exception error)
        {
            if (!IsCurrentSaveView(generation) || SaveLifetime.IsCancellationRequested) return;
            string reason = error switch
            {
                LauncherAuthorizationUnavailableException => "accountNeedsSignIn",
                OperationCanceledException when _cloudSession is { IsCurrent: false } => "savesCloudFailed",
                OperationCanceledException => "savesFolderCanceled",
                WorkshopSaveProfileException => "savesCloudProfile",
                WorkshopSaveChangedException => "savesFolderChanged",
                HttpRequestException { StatusCode: HttpStatusCode.Conflict } => "savesCloudFull",
                HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity }
                    or InvalidDataException => "savesCloudInvalid",
                InvalidOperationException => "shaderCleanupBusy",
                _ => "savesCloudFailed",
            };
            ShowSavesNotice(reason);
        }
        finally
        {
            _cloudSession = null;
            _cloudSaveWork = null;
            EndSaveWork();
        }
    }

    private async Task BackupCloudSlotAsync(LauncherCloudSaveClient client, CancellationToken ct)
    {
        if (_selectedSaveView is not { } view || !CanUseSelectedSlot) return;
        var settings = _access.Current;
        var scope = WorkshopSaveScope.Capture(settings);
        var slot = view.Choice.Slot;
        var body = new StackPanel { Spacing = 8, Children =
        {
            FolderLabel(SlotDescription(slot), 14), FolderLabel(Get("savesCloudConsent"), 13, muted: true),
        } };
        var dialog = CloudDialog("SavesCloudConfirmBackup", "savesCloudBackup", body, "savesCloudBackup");
        if (await ShowSlotDialogAsync(dialog, ct) != ContentDialogResult.Primary) return;
        if (!client.IsCurrent) throw new LauncherAuthorizationUnavailableException();
        if (!SaveRowsCurrent || !ReferenceEquals(view, _selectedSaveView) || !scope.Matches(_access.Current))
            throw new WorkshopSaveChangedException();
        if (PortInUse?.Invoke() == true) { ShowSavesNotice("shaderCleanupBusy"); return; }
        var notice = ShowCloudBackup?.Invoke();
        bool? outcome = null;
        try
        {
            ShowSavesNotice("savesCloudUploading");
            byte[] bytes = await Task.Run(() => LauncherSaves.PackCloudSave(_saveAccess, settings, scope, slot, ct), ct);
            if (ReadCloudSavesEnabled?.Invoke() != true) throw new OperationCanceledException();
            if (!scope.Matches(_access.Current)) throw new WorkshopSaveChangedException();
            await client.UploadAsync(slot.Id, bytes, ct, notice?.Report);
            ct.ThrowIfCancellationRequested();
            if (!client.IsCurrent) throw new LauncherAuthorizationUnavailableException();
            outcome = true;
            ShowSavesNotice("savesCloudUploaded");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            outcome = false;
            throw;
        }
        finally { notice?.Finish(ct.IsCancellationRequested || !client.IsCurrent ? null : outcome); }
    }

    private string CloudSlotLabel(CloudSaveItem item)
    {
        var slot = new SaveSlot { Id = item.SlotId };
        return slot.IsAutosave ? Get("savesSlotAutosaveBadge") :
            string.Format(Get("savesSlotManualBadgeFormat"), LauncherSaves.ManualSlotLabel(slot.SlotNumber!.Value));
    }

    private static string CloudSlotDetails(CloudSaveItem item) =>
        $"{item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {LauncherPaths.FormatBytes(item.Bytes)}";

    private async Task BrowseCloudSavesAsync(LauncherCloudSaveClient client, CancellationToken ct)
    {
        var entries = await WithFolderProgressAsync("savesCloudLoading", client.ListAsync, ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!client.IsCurrent) throw new LauncherAuthorizationUnavailableException();
            if (entries.Count == 0)
            {
                var empty = new StackPanel { Children = { FolderLabel(Get("savesCloudEmpty"), 14) } };
                await ShowSlotDialogAsync(CloudDialog("SavesCloudEmpty", "savesCloudTitle", empty, null), ct);
                return;
            }
            var list = SlotList();
            var body = new StackPanel { Spacing = 10, Children =
            {
                FolderLabel(string.Format(Get("savesCloudCount"), entries.Count), 13, muted: true), ScrollSlots(list),
            } };
            var dialog = CloudDialog("SavesCloudList", "savesCloudTitle", body, "savesCloudRestore", "savesDeleteAction");
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            CloudSaveItem? selected = null;
            foreach (var entry in entries.OrderByDescending(i => i.CreatedAt))
            {
                string label = CloudSlotLabel(entry), details = CloudSlotDetails(entry);
                var radio = new RadioButton
                {
                    GroupName = "CloudSaveChoice", HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = new StackPanel { Spacing = 2, Children = { FolderLabel(label, 14), FolderLabel(details, muted: true) } },
                };
                SetFocusBrushes(radio, _accentBrush, _accentSoftBrush);
                AutomationProperties.SetAutomationId(radio, $"SavesCloudItem_{list.Children.Count}");
                AutomationProperties.SetName(radio, $"{label} · {details}");
                radio.Checked += (_, _) =>
                {
                    selected = entry;
                    dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = true;
                };
                list.Children.Add(SlotCard(radio));
            }
            var action = await ShowSlotDialogAsync(dialog, ct);
            if (action == ContentDialogResult.None || selected is null) return;
            if (!client.IsCurrent) throw new LauncherAuthorizationUnavailableException();
            if (action == ContentDialogResult.Primary)
            {
                if (await RestoreCloudSlotAsync(client, selected, ct)) return;
                continue;
            }
            var confirm = new StackPanel { Spacing = 8, Children =
            {
                FolderLabel($"{CloudSlotLabel(selected)} · {CloudSlotDetails(selected)}", 14),
                FolderLabel(Get("savesCloudDeleteBody"), 13),
            } };
            var delete = CloudDialog("SavesCloudConfirmDelete", "savesCloudDeleteTitle", confirm, "savesDeleteAction");
            if (await ShowSlotDialogAsync(delete, ct) != ContentDialogResult.Primary) continue;
            await WithFolderProgressAsync("savesCloudDeleting", async token =>
            {
                await client.DeleteAsync(selected, token);
                return true;
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (client.IsCurrent) ShowSavesNotice("savesCloudDeleted");
            return;
        }
    }

    // False means Back in the shared target picker. The verified staging area is
    // disposed before the cloud list can open again, including on cancellation.
    private async Task<bool> RestoreCloudSlotAsync(LauncherCloudSaveClient client, CloudSaveItem item, CancellationToken ct)
    {
        var settings = _access.Current;
        var snapshot = SaveSnapshot(settings);
        var scope = WorkshopSaveScope.Capture(settings);
        bool Current() => client.IsCurrent && !ct.IsCancellationRequested && ReadCloudSavesEnabled?.Invoke() == true
            && ReferenceEquals(settings, _access.Current)
            && SameSaveContext(snapshot) && scope.Matches(settings);
        if (PortInUse?.Invoke() == true) { ShowSavesNotice("shaderCleanupBusy"); return true; }
        using var stage = await WithFolderProgressAsync("savesCloudDownloading", async token =>
        {
            var bytes = await client.DownloadAsync(item, token);
            if (!Current()) throw new WorkshopSaveChangedException();
            return await Task.Run(() => LauncherSaves.StageCloudSaveAsync(_saveAccess, bytes, item.Sha256,
                item.SlotId, settings, token, scope), token);
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (!Current()) throw new WorkshopSaveChangedException();
        var options = stage.Targets(settings.Saves.ReservedManualSlots.GetValueOrDefault(stage.ReservationKey));
        if (options.Count == 0) throw new WorkshopSaveProfileException();
        var hashes = options.Where(m => m.Existing is not null)
            .ToDictionary(m => m.RelativePath, m => m.DestinationHash, StringComparer.OrdinalIgnoreCase);
        var row = new SlotChoices(stage.Source, options, options.FirstOrDefault(m => m.Existing is null)?.SlotNumber, hashes);
        var selection = await PickImportTargetsAsync(scope.Root, [row], ct);
        if (selection is null) return false;
        if (selection is not [{ TargetSlot: int number } chosen]) return true;
        var result = await WithFolderProgressAsync("savesImportWorking", token =>
        {
            if (!Current()) throw new WorkshopSaveChangedException();
            if (PortInUse?.Invoke() == true) return Task.FromResult(SaveOperationResult.Fail("", "SaveBusy"));
            return TrackSaveAsync("savesCloudRestore", () => stage.ImportAsync(number, token, chosen.Replace));
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (!Current()) throw new WorkshopSaveChangedException();
        RefreshSaves();
        ShowImportResult(result);
        return true;
    }
}
