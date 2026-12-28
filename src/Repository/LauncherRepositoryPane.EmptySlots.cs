using System.IO;
using LauncherVI.Engine;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane
{
    private void EnableSaveDrop(UIElement surface, int? slot = null)
    {
        surface.AllowDrop = true;
        bool Ready(DragEventArgs e) => SavePageVisible && _saveTab == SaveTab.Game &&
            !_savesBusy && !_readingSlots && SaveRowsCurrent && e.DataView.Contains(StandardDataFormats.StorageItems);
        surface.DragOver += (_, e) =>
        {
            e.Handled = true;
            if (!Ready(e)) { e.AcceptedOperation = DataPackageOperation.None; return; }
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = slot is int n ? string.Format(Get("savesDropTarget"), LauncherSaves.ManualSlotLabel(n))
                : Get("savesBrowseImport");
        };
        surface.Drop += async (_, e) =>
        {
            e.Handled = true;
            if (!Ready(e)) return;
            int generation = _saveViewGeneration;
            var snapshot = SaveSnapshot(LauncherRuntime.Settings);
            var deferral = e.GetDeferral();
            string? path = null;
            bool archive = false;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                if (items.Count == 1 && items[0] is StorageFolder or StorageFile)
                {
                    archive = items[0] is StorageFile;
                    if (!archive || SaveArchiveExtensions.Contains(Path.GetExtension(items[0].Path), StringComparer.OrdinalIgnoreCase))
                        path = items[0].Path;
                }
            }
            catch (Exception ex) when (IsFolderError(ex)) { }
            finally { deferral.Complete(); }
            if (!IsCurrentSaveView(generation) || _saveTab != SaveTab.Game || !SameSaveContext(snapshot)) return;
            if (string.IsNullOrWhiteSpace(path)) { ShowSavesNotice("savesDropInvalid"); return; }
            await RunSaveFolderAsync(import: true, path: path, fromArchive: archive, preferredSlot: slot);
        };
    }

    private static string NoteKey(LauncherSaves.SlotChoice choice)
    {
        var settings = LauncherRuntime.Settings;
        return LauncherSaves.ReservationScope(settings.Ui.SelectedRepo, settings.Saves.Profile, choice.Slot.Dir);
    }

    private string SlotTitleWithNote(LauncherSaves.SlotChoice choice, string title)
    {
        string? note = LauncherRuntime.Settings.Saves.LocalSlotNotes.GetValueOrDefault(NoteKey(choice));
        return string.IsNullOrWhiteSpace(note) ? title : note;
    }

    private async Task EditSlotNoteAsync()
    {
        if (_selectedSaveView?.Choice is not { } choice || !CanUseSelectedSlot || !BeginSaveWork()) return;
        try
        {
            int generation = _saveViewGeneration;
            var live = LauncherRuntime.Settings;
            string key = NoteKey(choice);
            var input = new TextBox { Text = live.Saves.LocalSlotNotes.GetValueOrDefault(key) ?? "",
                MaxLength = 48, Header = Get("savesNoteHint"), PlaceholderText = choice.Slot.CleanTitle };
            AutomationProperties.SetName(input, Get("savesEditNote"));
            var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get("savesEditNote"), input,
                primaryButtonText: Get("savesSaveNote"), closeButtonText: Get("cancel"));
            ApplySaveDialogPalette(dialog);
            dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
            if (await LauncherDialog.ShowSerializedAsync(dialog, "saves") != ContentDialogResult.Primary ||
                !IsCurrentSaveView(generation) || !ReferenceEquals(live, LauncherRuntime.Settings) ||
                !SaveRowsCurrent || NoteKey(choice) != key) return;
            string note = input.Text.Trim();
            var previous = live.Saves.LocalSlotNotes;
            var next = new Dictionary<string, string>(previous);
            if (note.Length == 0) next.Remove(key);
            else next[key] = note;
            live.Saves.LocalSlotNotes = next;
            bool saved = false;
            try { saved = LauncherSettingsStore.Save(live); }
            finally { if (!saved) live.Saves.LocalSlotNotes = previous; }
            if (!saved) ShowSavesNotice("savesPreferenceFailed");
            RefreshSaves();
        }
        catch (Exception ex) when (IsFolderError(ex)) { ShowSavesNotice("savesPreferenceFailed"); }
        finally { EndSaveWork(); }
    }

    private int ReservedSlotMask()
    {
        var live = LauncherRuntime.Settings;
        var scope = LauncherSaves.ReservationScope(live.Ui.SelectedRepo, live.Saves.Profile, _currentSavesDir);
        return live.Saves.ReservedManualSlots.GetValueOrDefault(scope);
    }

    private bool IsReservedSlot(int zeroBasedSlot) =>
        zeroBasedSlot is >= 0 and < LauncherSaves.ManualSlotCount &&
        (ReservedSlotMask() & (1 << zeroBasedSlot)) != 0;

    private Task OpenEmptySlotAsync(int? zeroBasedSlot = null) => ChooseEmptySlotAsync(zeroBasedSlot, null);

    private Task CopySelectedToEmptyAsync() => CanUseSelectedSlot && _selectedSaveView != null
        ? ChooseEmptySlotAsync(null, _selectedSaveView.Choice) : Task.CompletedTask;

    private async Task ChooseEmptySlotAsync(int? requested, LauncherSaves.SlotChoice? source)
    {
        if (XamlRoot == null || !BeginSaveWork()) return;
        int generation = _saveViewGeneration;
        var live = LauncherRuntime.Settings;
        var snapshot = SaveSnapshot(live);
        string root = _currentSavesDir;
        bool Current() => IsCurrentSaveView(generation) && ReferenceEquals(live, LauncherRuntime.Settings) &&
            SameSaveContext(snapshot) && string.Equals(root, SavesDirNow(), StringComparison.OrdinalIgnoreCase);
        bool Busy() => PortInUse?.Invoke() == true || McpToolHelpers.DetectRunningGameProcesses(live).Running;
        int importTarget = -1;
        bool archive = false;
        try
        {
            if (!Current()) return;
            if (Busy()) { ShowSavesNotice("shaderCleanupBusy"); return; }
            var occupied = await Task.Run(() => LauncherSaves.OccupiedManualSlots(root));
            if (!Current()) return;
            if (source != null && (source.Ambiguous ||
                !string.Equals(source.RootDir, root, StringComparison.OrdinalIgnoreCase))) return;
            bool copying = source != null;
            string scope = LauncherSaves.ReservationScope(snapshot.Ui.SelectedRepo, snapshot.Saves.Profile, root);
            var free = Enumerable.Range(0, LauncherSaves.ManualSlotCount)
                .Where(n => !occupied[n] && (requested == null || requested == n))
                .OrderByDescending(n => copying == IsReservedSlot(n)).ToArray();
            if (free.Length == 0)
            {
                ShowSavesNotice(requested == null ? "savesNoFreeSlot" : "savesFolderChanged");
                RefreshSaves();
                return;
            }

            var body = new StackPanel { Spacing = 12 };
            if (source != null) body.Children.Add(FolderLabel(SlotDescription(source.Slot), 14));
            var picker = new LauncherComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            ApplySlotPickerPalette(picker);
            AutomationProperties.SetAutomationId(picker, "EmptyManualSlot");
            AutomationProperties.SetName(picker, Get("savesSlotChoose"));
            foreach (int n in free)
            {
                string label = string.Format(Get("savesSlotManualBadgeFormat"), LauncherSaves.ManualSlotLabel(n));
                if (IsReservedSlot(n)) label += " · " + Get("savesReservedBadge");
                picker.Items.Add(new ComboBoxItem { Content = label, Tag = n });
            }
            picker.SelectedIndex = 0;
            body.Children.Add(picker);
            var choice = new LauncherComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            if (!copying)
            {
                ApplySlotPickerPalette(choice);
                AutomationProperties.SetName(choice, Get("savesEmptyAction"));
                AutomationProperties.SetAutomationId(choice, "EmptyManualSlotAction");
                choice.Items.Add(new ComboBoxItem { Content = Get("savesStartPrologue") });
                choice.Items.Add(new ComboBoxItem { Content = Get("savesImportAction") });
                choice.Items.Add(new ComboBoxItem { Content = Get("savesFolderAction") });
                choice.Items.Add(new ComboBoxItem());
                choice.SelectedIndex = 0;
                body.Children.Add(choice);
            }
            var hint = FolderLabel("", 13, muted: true);
            body.Children.Add(hint);
            var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get(copying ? "savesCopySlot" : "savesEmptyTitleAction"),
                body, primaryButtonText: Get("savesCopySlot"), closeButtonText: Get("cancel"));
            ApplySaveDialogPalette(dialog);
            void Update()
            {
                if (picker.SelectedItem is not ComboBoxItem { Tag: int n }) return;
                if (copying)
                {
                    hint.Text = Get("savesCopyHint");
                    return;
                }
                bool reserved = IsReservedSlot(n);
                ((ComboBoxItem)choice.Items[3]).Content = Get(reserved ? "savesReleaseSlot" : "savesReserveSlot");
                if (choice.SelectedIndex == 0)
                {
                    dialog.PrimaryButtonText = Get("savesTemplateConfirm");
                    hint.Text = Get("savesPrologueHint");
                    return;
                }
                dialog.PrimaryButtonText = choice.SelectedIndex is 1 or 2 ? Get("savesBrowseImport")
                    : Get(reserved ? "savesReleaseSlot" : "savesReserveSlot");
                hint.Text = Get(choice.SelectedIndex is 1 or 2 ? "savesImportTargetHint" :
                    reserved ? "savesReleaseHint" : "savesReserveHint");
            }
            picker.SelectionChanged += (_, _) => Update();
            choice.SelectionChanged += (_, _) => Update();
            Update();
            if (await LauncherDialog.ShowSerializedAsync(dialog, "saves") != ContentDialogResult.Primary ||
                !Current() || picker.SelectedItem is not ComboBoxItem { Tag: int slot }) return;
            var latest = await Task.Run(() => LauncherSaves.OccupiedManualSlots(root));
            if (!Current()) return;
            if (Busy()) { ShowSavesNotice("shaderCleanupBusy"); return; }
            if (latest[slot])
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaves();
                return;
            }
            if (source != null)
            {
                var result = await WithFolderProgressAsync("savesCopySlot", ct =>
                    Current() && !Busy()
                        ? LauncherSaves.CopyToEmptySlotAsync(snapshot, root, source.Slot, slot, ct)
                        : Task.FromResult(SaveOperationResult.Fail("", "SaveChanged")));
                if (!Current()) return;
                ShowSavesNotice(result.Ok ? "savesCopyDone" : result.FailureOperation switch
                {
                    "SaveBusy" => "shaderCleanupBusy",
                    "SaveChanged" or "SaveConflict" => "savesFolderChanged",
                    _ => "savesFolderCopyFailed",
                });
                RefreshSaves();
            }
            else if (choice.SelectedIndex == 0)
            {
                try
                {
                    var result = await WithFolderProgressAsync("savesStartPrologue", async ct =>
                    {
                        using var preview = await Task.Run(() => LauncherSaves.StagePrologueAsync(snapshot, ct), ct);
                        ct.ThrowIfCancellationRequested();
                        if (!Current() || preview.ReservationKey != scope)
                            return SaveOperationResult.Fail("", "SaveChanged");
                        if (Busy()) return SaveOperationResult.Fail("", "SaveBusy");
                        return await preview.ImportAsync(slot, ct);
                    });
                    if (!Current()) return;
                    if (!result.Ok || result.Imported != 1)
                        ShowSavesNotice(result.FailureOperation == "SaveBusy" ? "shaderCleanupBusy" : "savesFolderChanged");
                    else
                    {
                        bool active = LauncherSaves.TryMarkActiveSlot(live, live.Ui.SelectedRepo, root,
                            LauncherSaves.SaveFolderSlotId(slot), () => LauncherSettingsStore.Save(live));
                        ShowSavesNoticeText(string.Format(Get(active ? "savesPrologueDone" : "savesPrologueInactive"),
                            LauncherSaves.ManualSlotLabel(slot)));
                    }
                    RefreshSaves();
                }
                catch (WorkshopSaveProfileException) { if (Current()) ShowSavesNotice("savesTemplateProfile"); }
                catch (InvalidDataException) { if (Current()) ShowSavesNotice("savesTemplateInvalid"); }
            }
            else if (choice.SelectedIndex is 1 or 2)
            {
                importTarget = slot;
                archive = choice.SelectedIndex == 1;
            }
            else
            {
                // A reservation is a UI preference, never a fake container or a request to load a missing file.
                var previous = live.Saves.ReservedManualSlots;
                bool reserve = !IsReservedSlot(slot);
                int mask = LauncherSaves.ReserveManualSlot(ReservedSlotMask(), slot, reserve, latest);
                var next = new Dictionary<string, int>(previous);
                if (mask == 0) next.Remove(scope);
                else next[scope] = mask;
                live.Saves.ReservedManualSlots = next;
                bool saved = false;
                try { saved = LauncherSettingsStore.Save(live); }
                finally { if (!saved) live.Saves.ReservedManualSlots = previous; }
                ShowSavesNotice(!saved ? "savesPreferenceFailed" : reserve ? "savesReservedDone" : "savesReleasedDone");
                RefreshSaves();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFolderError(ex))
        {
            if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderChanged");
        }
        finally { EndSaveWork(); }

        if (importTarget >= 0 && Current())
            await RunSaveFolderAsync(import: true, fromArchive: archive, preferredSlot: importTarget);
    }
}
