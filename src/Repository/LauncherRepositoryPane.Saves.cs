using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// Saves management: import an archive, export the selected slot (or the current set),
/// restore a backup, mark a slot as the default that gets loaded on launch, and delete a slot.
///
/// The engine (LauncherSaves) already implements every one of these; this partial
/// wires them to grouped WinUI 3 / Fluent 2 actions cleanly without duplicate export buttons.
/// </summary>
public sealed partial class LauncherRepositoryPane
{
    private sealed class SaveSlotCardView
    {
        public required LauncherSaves.SlotChoice Choice { get; init; }
        public required string RootDir { get; init; }
        public required string SlotId { get; init; }
        public required string SlotDir { get; init; }
        public required string DisplayTitle { get; init; }
        public string? SlotBadgeText { get; init; }
        public required bool IsAutosave { get; init; }
        public required bool IsActive { get; init; }
        public required Button Card { get; init; }
        public required bool IsLocal { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MetaText { get; init; }
    }

    internal event Action<string, string>? ShareSaveRequested;
    private bool _savesBusy;
    private bool _readingSlots;
    private bool _refreshSlotsAgain;
    private bool _canBackup;
    private LauncherSettings? _displayedSaveContext;
    // Restore checks this generation on a worker. Never access XAML from that callback.
    private volatile int _saveViewGeneration;
    private bool _hasSaveRoots;
    private bool _currentSavesDirExists;
    private string _currentSavesDir = string.Empty;
    private string _selectedSaveRoot = string.Empty;
    private string _selectedSaveId = string.Empty;
    private string _selectedSaveDir = string.Empty;
    private string _selectedSaveTitle = string.Empty;
    private string? _selectedSaveBadge;
    private SaveSlotCardView? _selectedSaveView;
    private readonly List<SaveSlotCardView> _saveCards = [];
    private readonly List<Control> _saveRowStops = [];

    private void InitSavesActions()
    {
        InitSlotPage();
        Loaded += (_, _) => RefreshCloudSaveAccess();
        SavesCloudToggle.Toggled += (_, _) =>
        {
            if (!_readingCloudPreference && SavePageVisible && !_savesBusy)
                RequestCloudSavePreference(SavesCloudToggle.IsOn);
        };
        SavesCloudButton.Click += async (_, _) => await RunCloudSaveAsync(backup: false);
        SaveCloudBackupButton.Click += async (_, _) => await RunCloudSaveAsync(backup: true);
        SavesImportButton.Click += (_, _) => _ = ImportSavesAsync();
        SavesImportFolderButton.Click += (_, _) => _ = RunSaveFolderAsync(import: true);
        SavesRepairButton.Click += (_, _) => _ = RunSaveFolderAsync(import: false, _currentSavesDir);
        Unloaded += (_, _) => InvalidateSaveView();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => InvalidateSaveView());
        SavesExportButton.Click += (_, _) => _ = ExportUnifiedSavesAsync();
        SavesRestoreButton.Click += (_, _) => _ = RestoreSavesAsync();
        SavesBackupButton.Click += SavesBackup_Click;
        SavesRefreshButton.Click += SavesRefresh_Click;
        SavesBrowseButton.Click += (_, _) => _ = RunSaveFolderAsync(import: false);
        SaveRevealActionButton.Click += SaveRevealActionButton_Click;
        SaveSetActiveActionButton.Click += SaveSetActiveActionButton_Click;
        SaveDeleteActionButton.Click += SaveDeleteActionButton_Click;
        SaveShareActionButton.Click += (_, _) =>
        {
            if (SavePageVisible && !_savesBusy && !_readingSlots && SaveRowsCurrent && CanUseSelectedSlot && _selectedSaveDir.Length > 0)
                ShareSaveRequested?.Invoke(_selectedSaveRoot, _selectedSaveDir);
        };
    }

    private bool SavePageVisible => IsLoaded && _showSaves && Visibility == Visibility.Visible;
    private bool SaveRowsCurrent => _displayedSaveContext is { } snapshot && SameSaveContext(snapshot);
    private bool IsCurrentSaveView(int generation) => generation == _saveViewGeneration && SavePageVisible;

    private void InvalidateSaveView()
    {
        ++_saveViewGeneration;
        _displayedSaveContext = null;
        _saveFolderHint?.Cancel();
        _cloudSaveWork?.Cancel();
        RefreshSaveHistory(false);
    }

    private string ProfileLabel(int id) => LauncherSaves.ProfileName(
        LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, id),
        id == 0 ? Get("savesOriginal") : string.Format(Get("savesProfile"), id));

    private void RefreshProfiles(int current)
    {
        var ids = new SortedSet<int> { 0, current };
        try
        {
            if (Directory.Exists(LauncherSaves.ProfilesDir))
                foreach (string path in Directory.EnumerateDirectories(LauncherSaves.ProfilesDir))
                    if (int.TryParse(Path.GetFileName(path), out int id) && id > 0 &&
                        LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, id) == path)
                        ids.Add(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowSavesNoticeText(error.Message);
        }
        if (!SaveProfiles.Items.OfType<ComboBoxItem>().Select(item => (int)item.Tag).SequenceEqual(ids))
        {
            SaveProfiles.Items.Clear();
            foreach (int id in ids)
                SaveProfiles.Items.Add(new ComboBoxItem { Tag = id });
        }
        foreach (ComboBoxItem item in SaveProfiles.Items)
            item.Content = ProfileLabel((int)item.Tag);
        RenameProfileButton.Content = Get("savesRename");
        DeleteProfileButton.Content = Get("savesDeleteAction");
        SaveProfiles.SelectedIndex = ids.ToList().IndexOf(current);
        SaveCurrentProfile.Text = ProfileLabel(current);
        SaveCurrentProfile.Visibility = ids.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(SaveProfiles, Get("savesSwitch"));
    }

    private async void EditProfileClicked(object sender, RoutedEventArgs args)
    {
        if (!SavePageVisible || _savesBusy || _readingSlots) return;
        int generation = _saveViewGeneration;
        bool create = ReferenceEquals(sender, NewSaveProfileButton);
        int current = _access.Current.Saves.Profile;
        string parent = LauncherSaves.ProfilesDir;
        int id = create ? LauncherSaves.NextProfile(parent) : current;
        var input = new TextBox { MaxLength = 40, Text = ProfileLabel(id), Header = Get("savesName") };
        AutomationProperties.SetAutomationId(input, "ProfileNameInput");
        string action = create ? NewSaveProfileText.Text : Get("savesRename");
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), action, input,
            primaryButtonText: action, closeButtonText: Get("cancel"), defaultButton: ContentDialogButton.Primary);
        void Validate()
        {
            string name = input.Text.Trim();
            dialog.IsPrimaryButtonEnabled = name.Length > 0 && !name.Any(char.IsControl) &&
                !SaveProfiles.Items.OfType<ComboBoxItem>().Any(item => (int)item.Tag != id &&
                    string.Equals(item.Content as string, name, StringComparison.OrdinalIgnoreCase));
        }
        input.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        Validate();
        ApplySaveDialogPalette(dialog);
        if (await LauncherDialog.ShowSerializedAsync(dialog, "saves") != ContentDialogResult.Primary ||
            !IsCurrentSaveView(generation) || _savesBusy || _readingSlots ||
            current != _access.Current.Saves.Profile) return;
        try
        {
            string home = LauncherSaves.ProfileHome(parent, id);
            if (create)
            {
                string stage = Path.Combine(parent, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(LauncherSaves.ProfileSaves(stage));
                File.WriteAllText(Path.Combine(stage, "name.txt"), input.Text.Trim());
                Directory.Move(stage, home);
                SwitchProfile(id);
            }
            else
            {
                LauncherPaths.WriteAllTextAtomic(Path.Combine(home, "name.txt"), input.Text.Trim());
                RefreshSaves();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private async void DeleteProfileClicked(object sender, RoutedEventArgs args)
    {
        var settings = _access.Current;
        int id = settings.Saves.Profile;
        if (!SavePageVisible || _savesBusy || _readingSlots || id <= 0) return;
        int generation = _saveViewGeneration;
        var theme = DialogTheme();
        var dialog = LauncherDialog.Create(XamlRoot, theme, Get("savesDeleteAction"),
            LauncherDialog.Text(string.Format(Get("savesRemoveProfile"), ProfileLabel(id)), theme),
            primaryButtonText: Get("savesDeleteConfirm"), closeButtonText: Get("cancel"),
            defaultButton: ContentDialogButton.Close);
        ApplySaveDialogPalette(dialog);
        if (await LauncherDialog.ShowSerializedAsync(dialog, "saves") != ContentDialogResult.Primary ||
            !IsCurrentSaveView(generation) || _savesBusy || _readingSlots ||
            !ReferenceEquals(settings, _access.Current) || settings.Saves.Profile != id) return;
        var result = LauncherSaves.RemoveProfile(_saveAccess, settings, LauncherSaves.ProfilesDir,
            () => _access.PersistSaveSelection(settings, false));
        if (!result.Ok)
        {
            ShowSavesNoticeText(result.Error);
            return;
        }
        ClearSaveSelection();
        RefreshSaves();
        ShowSavesNotice("savesDeleteDone");
    }

    private void SaveProfileChanged(object sender, SelectionChangedEventArgs args)
    {
        if (SaveProfiles.SelectedItem is ComboBoxItem { Tag: int id } && id != _access.Current.Saves.Profile)
            SwitchProfile(id);
    }

    private void SwitchProfile(int id)
    {
        var settings = _access.Current;
        int previous = settings.Saves.Profile;
        if (_savesBusy || _readingSlots)
        {
            RefreshProfiles(previous);
            return;
        }
        settings.Saves.Profile = id;
        bool saved = _access.PersistSaveSelection(settings, false);
        if (!saved)
            settings.Saves.Profile = previous;
        ClearSaveSelection();
        RefreshSaves();
        ShowSavesNoticeText(saved ? string.Format(Get("savesSwitched"), ProfileLabel(id)) : Get("savesProfileUnavailable"));
    }

    private string ResolveRevealDir()
    {
        if (_selectedSaveDir.Length > 0 && Directory.Exists(_selectedSaveDir))
            return _selectedSaveDir;
        if (_selectedSaveRoot.Length > 0 && Directory.Exists(_selectedSaveRoot))
            return _selectedSaveRoot;
        if (_currentSavesDirExists && _currentSavesDir.Length > 0)
            return _currentSavesDir;
        return string.Empty;
    }

    private void SaveRevealActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (!SavePageVisible || _savesBusy || _readingSlots || !SaveRowsCurrent) return;
        string target = ResolveRevealDir();
        if (target.Length == 0)
        {
            string current = SavesDirNow();
            if (current.Length > 0 && Directory.Exists(current))
                target = current;
        }
        if (target.Length > 0)
            LauncherPaths.RevealInExplorer(target);
        else
            ShowSavesNotice("savesUnavailableTitle");
    }

    private void SaveSetActiveActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanUseSelectedSlot)
            return;
        if (!BeginSaveWork()) return;
        try
        {
            if (_selectedSaveView is not { } view || !LauncherSaves.IsCurrentChoice(view.Choice))
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaves();
                return;
            }
            MarkActiveSlot(_selectedSaveRoot, _selectedSaveId);
        }
        finally { EndSaveWork(); }
    }

    private async void SaveDeleteActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanUseSelectedSlot)
            return;
        if (_selectedSaveView?.IsAutosave == true) return;
        string root = _selectedSaveRoot;
        string id = _selectedSaveId;
        if (!BeginSaveWork()) return;
        try { await DeleteSlotAsync(root, id); }
        finally { EndSaveWork(); }
    }

    private void SelectSave(SaveSlotCardView view)
    {
        if (_selectedSaveView is not null && !ReferenceEquals(_selectedSaveView, view))
            ApplyCardVisualState(_selectedSaveView, selected: false);

        _selectedSaveRoot = view.RootDir;
        _selectedSaveId = view.SlotId;
        _selectedSaveDir = view.SlotDir;
        _selectedSaveTitle = view.DisplayTitle;
        _selectedSaveBadge = view.SlotBadgeText;
        _selectedSaveView = view;
        ApplyCardVisualState(view, selected: true);
        UpdateSaveSelectionActions();
    }

    private void ClearSaveSelection()
    {
        if (_selectedSaveView is not null)
            ApplyCardVisualState(_selectedSaveView, selected: false);
        _selectedSaveRoot = string.Empty;
        _selectedSaveId = string.Empty;
        _selectedSaveDir = string.Empty;
        _selectedSaveTitle = string.Empty;
        _selectedSaveBadge = null;
        _selectedSaveView = null;
        UpdateSaveSelectionActions();
    }

    private bool IsHighContrastPalette() =>
        _textBrush is SolidColorBrush text && _accentBrush is SolidColorBrush accent && text.Color == accent.Color;

    private void ApplyCardVisualState(SaveSlotCardView view, bool selected)
    {
        bool highContrastSelected = selected && IsHighContrastPalette();
        view.Card.Background = selected ? _accentSoftBrush : (Brush)Resources["RepositoryControlBrush"];
        view.Card.BorderBrush = selected || view.IsActive ? _accentBrush : (Brush)Resources["RepositoryControlStrokeBrush"];
        view.TitleText.Foreground = highContrastSelected ? _onAccentSoftBrush : _textBrush;
        view.MetaText.Foreground = highContrastSelected ? _onAccentSoftBrush : _mutedBrush;
        SetFocusBrushes(view.Card, _accentBrush, _accentSoftBrush);
    }

    private void ApplySaveCardsPalette()
    {
        foreach (var view in _saveCards)
            ApplyCardVisualState(view, ReferenceEquals(view, _selectedSaveView));
    }

    private void UpdateSavesDirSummary()
    {
        string displayPath = _currentSavesDir.Length > 0
            ? _currentSavesDir
            : Loc("savesCurrentDirEmpty", "未检测到存档目录");
        SavesDirPathText.Text = displayPath;
        ToolTipService.SetToolTip(SavesDirPathText, displayPath);
        SavesBrowseButton.Style = (Style)Resources[_hasSaveRoots ? "SavesSecondaryButtonStyle" : "SavesAccentButtonStyle"];
        UpdateSaveWorkButtons();
    }

    private void UpdateSaveSelectionActions()
    {
        bool has = _selectedSaveId.Length > 0;
        bool active = _selectedSaveView?.IsActive == true;
        string setActiveLabel = Get(active ? "savesReapplyAction" : "savesSetActiveAction");
        SavesSelectedLabel.Text = _selectedSaveBadge ?? Loc("savesSelectedSlotLabel", "已选存档");
        SavesSelectedTitle.Text = _selectedSaveTitle;
        SavesSelectedTitle.Foreground = _textBrush;
        SavesSelectedMeta.Text = _selectedSaveView?.MetaText.Text ?? string.Empty;
        SavesSelectionBar.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SaveSetActiveActionButton.Visibility = SaveNoteButton.Visibility = SaveCopyButton.Visibility =
            SaveShareActionButton.Visibility = CanUseSelectedSlot ? Visibility.Visible : Visibility.Collapsed;
        SaveCloudBackupButton.Visibility = CanBackupSelectedSlot ? Visibility.Visible : Visibility.Collapsed;
        SaveDeleteActionButton.Visibility = CanUseSelectedSlot && _selectedSaveView?.IsAutosave == false
            ? Visibility.Visible : Visibility.Collapsed;
        ConfigureResponsiveSavesLayout(SavesSection.ActualWidth);

        SaveSetActiveActionText.Text = setActiveLabel;
        SaveSetActiveActionIcon.Glyph = active ? "\uE895" : "\uE734";
        SaveSetActiveActionButton.Style = (Style)Resources[has && !active ? "SavesAccentButtonStyle" : "SavesSecondaryButtonStyle"];
        UpdateSaveWorkButtons();
        string exportTooltip = has
            ? string.Format(CultureInfo.CurrentCulture, Loc("savesExportSelectedTooltip", "将当前所选存档「{0}」导出为 ZIP 压缩包"), _selectedSaveTitle)
            : Loc("savesExportAllTooltip", "将当前目录的全部存档导出为 ZIP 压缩包");
        ToolTipService.SetToolTip(SavesExportButton, exportTooltip);

        AutomationProperties.SetName(SaveRevealActionButton, SaveRevealActionText.Text);
        AutomationProperties.SetName(SavesExportButton, $"{SavesExportText.Text} · {exportTooltip}");
        AutomationProperties.SetName(SaveSetActiveActionButton, setActiveLabel);
        AutomationProperties.SetName(SaveDeleteActionButton, Get("savesDeleteAction"));
    }

    private Task ExportUnifiedSavesAsync() => WriteSaveArchiveAsync(backup: false);

    // The file picker and the worker yield the UI thread. Capture only the scalar inputs
    // used by directory discovery and backup rotation, never the mutable settings tree.
    private static LauncherSettings SaveSnapshot(LauncherSettings settings) => new()
    {
        GameDir = settings.GameDir,
        Ui = { SelectedRepo = settings.Ui.SelectedRepo },
        Saves = { Profile = settings.Saves.Profile, Dir = settings.Saves.Dir, BackupDir = settings.Saves.BackupDir,
            KeepBackups = settings.Saves.KeepBackups },
    };

    private bool SameSaveContext(LauncherSettings snapshot)
    {
        var live = _access.Current;
        return live.Ui.SelectedRepo == snapshot.Ui.SelectedRepo && live.GameDir == snapshot.GameDir
            && live.Saves.Profile == snapshot.Saves.Profile
            && live.Saves.Dir == snapshot.Saves.Dir && live.Saves.BackupDir == snapshot.Saves.BackupDir
            && live.Saves.KeepBackups == snapshot.Saves.KeepBackups;
    }

    private bool CnfSaveView => _access is not null && LauncherSaves.IsCnf(_access.Current.Ui.SelectedRepo);

    private bool CanUseSelectedSlot => !CnfSaveView && CanBackupSelectedSlot;

    private bool CanBackupSelectedSlot => _selectedSaveView is { IsLocal: true, Choice.Ambiguous: false };

    private void UpdateSaveWorkButtons()
    {
        // Localization and palette updates can fire before the XAML parent attaches services.
        if (_access is null) return;
        bool idle = !_savesBusy && !_readingSlots;
        // Keep Refresh and Browse usable on failure, but never act on rows from an old scan.
        bool ready = idle && SaveRowsCurrent;
        bool writable = ready && !CnfSaveView;
        SaveRevealActionButton.IsEnabled = ready && ResolveRevealDir().Length > 0;
        foreach (var card in _saveRowStops) card.IsEnabled = ready;
        bool selected = ready && _selectedSaveId.Length > 0;
        SaveShareActionButton.IsEnabled = SaveSetActiveActionButton.IsEnabled = selected && CanUseSelectedSlot;
        SaveDeleteActionButton.IsEnabled = selected && CanUseSelectedSlot && _selectedSaveView?.IsAutosave != true;
        SaveNoteButton.IsEnabled = selected && CanUseSelectedSlot;
        SaveCopyButton.IsEnabled = selected && CanUseSelectedSlot && _occupiedManualSlots.Contains(false);
        SavesExportButton.IsEnabled = selected;
        SavesCloudButton.IsEnabled = SavesCloudToggle.IsEnabled = idle;
        SaveCloudBackupButton.IsEnabled = selected && CanBackupSelectedSlot;
        SaveExportAllButton.IsEnabled = ready && _canBackup;
        NewSaveButton.IsEnabled = writable && _occupiedManualSlots.Contains(false);
        SavesImportToggle.IsEnabled = writable;
        SavesReadProgress.IsIndeterminate = _readingSlots;
        SavesReadProgress.Visibility = _readingSlots ? Visibility.Visible : Visibility.Collapsed;
        SetSaveHistoryEnabled(ready);
        SavesBackupButton.IsEnabled = ready && _canBackup;
        SavesImportButton.IsEnabled = SavesImportFolderButton.IsEnabled = writable;
        SavesRestoreButton.IsEnabled = ready;
        SavesRepairButton.IsEnabled = writable;
        bool original = _access.Current.Saves.Profile == 0;
        SavesRefreshButton.IsEnabled = idle;
        SavesBrowseButton.IsEnabled = idle && original && !CnfSaveView;
        SaveProfiles.IsEnabled = NewSaveProfileButton.IsEnabled = RenameProfileButton.IsEnabled = idle && !CnfSaveView;
        SaveDetailsClose.IsEnabled = idle;
        SavesExpandButton.IsEnabled = ready;
        SavesGameTab.IsEnabled = SavesHistoryTab.IsEnabled = SavesSettingsTab.IsEnabled = !_savesBusy;
        DeleteProfileButton.IsEnabled = idle && !original && !CnfSaveView;
    }

    private bool BeginSaveWork(bool requireRows = true)
    {
        if (!SavePageVisible || _savesBusy || _readingSlots) return false;
        if (requireRows && !SaveRowsCurrent)
        {
            ShowSavesNotice("savesFolderChanged");
            RefreshSaves();
            return false;
        }
        _savesBusy = true;
        UpdateSaveWorkButtons();
        return true;
    }

    private void EndSaveWork()
    {
        _savesBusy = false;
        FinishSaveRefresh();
    }

    private string SavesDirNow()
    {
        var settings = _access.Current;
        return LauncherSaves.ResolveSavesDir(settings);
    }

    private static async Task<string?> PickOpenFileAsync(string[] extensions, string startFolder = "")
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        foreach (string extension in extensions)
            picker.FileTypeFilter.Add(extension);
        if (startFolder.Length > 0 && Directory.Exists(startFolder))
        {
            try
            {
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
            }
        }
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private static readonly string[] SaveArchiveExtensions =
    [
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".tbz",
        ".xz", ".txz", ".zst", ".tzst", ".lzma", ".tlz", ".cab", ".iso", ".lzh", ".lha", ".cpio",
    ];

    private Task ImportSavesAsync() => RunSaveFolderAsync(import: true, fromArchive: true);

    // Begin tracking only after the picker and confirmation. The task history is
    // visible in other pages, so keep paths, profile names and errors on this page.
    private async Task<SaveOperationResult> TrackSaveAsync(string title, Func<Task<SaveOperationResult>> run)
    {
        using var job = _transfers.Track("save", Get(title), Get("savesHeading"),
            isUpdate: false, canCancel: false);
        try
        {
            var result = await run();
            job.Complete(result.Ok, Get(result.Ok ? "consoleStateDone" : "consoleStateFailed"));
            return result;
        }
        catch (OperationCanceledException)
        {
            job.Cancelled(Get("consoleStateCancelled"));
            throw;
        }
    }

    private async Task WriteSaveArchiveAsync(bool backup, bool all = false)
    {
        if (!BeginSaveWork()) return;
        int generation = _saveViewGeneration;
        try
        {
            var snapshot = SaveSnapshot(_access.Current);
            // The selected provider/user/slot and the destination path are plain strings.
            // Never read WinRT StorageFile or a card from the worker.
            string id = backup || all ? string.Empty : _selectedSaveId;
            string source = _selectedSaveRoot;
            string directory = _selectedSaveDir;
            string? destination = null;
            if (!backup)
            {
                string safeSlot = string.Concat(id.Take(32).Select(c =>
                    char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = id.Length > 0
                        ? $"vi-save-{safeSlot}-{DateTime.Now:yyyyMMdd-HHmm}"
                        : $"vi-saves-{DateTime.Now:yyyyMMdd-HHmm}",
                };
                picker.FileTypeChoices.Add("ZIP", [".zip"]);
                if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                var file = await picker.PickSaveFileAsync();
                if (file is null || !IsCurrentSaveView(generation)) return;
                if (!SameSaveContext(snapshot))
                {
                    ShowSavesNotice("savesFolderChanged");
                    RefreshSaves();
                    return;
                }
                destination = file.Path;
            }

            if (PortInUse?.Invoke() == true)
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }
            SaveOperationResult WriteArchive()
            {
                if (id.Length > 0)
                    return LauncherSaves.Export(snapshot, source, destination!, [id], directory);
                string root = LauncherSaves.ResolveSavesDirFor(snapshot, snapshot.Ui.SelectedRepo);
                return backup ? LauncherSaves.Backup(snapshot, root) : LauncherSaves.Export(snapshot, root, destination!);
            }
            var result = await TrackSaveAsync(backup ? "savesBackupAction" : "savesExportAction",
                () => LauncherSaves.RunArchiveAsync(_saveAccess, WriteArchive));
            if (!IsCurrentSaveView(generation)) return;
            if (!SameSaveContext(snapshot))
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaves();
                return;
            }
            if (!result.Ok)
                ShowSavesNoticeText(result.FailureOperation == "SaveBusy" ? Get("shaderCleanupBusy") : result.Error);
            else if (backup)
            {
                RefreshSaves();
                ShowSavesNotice("savesBackupDone");
            }
            else
                ShowSavesNoticeText(string.Format(Get("savesExportDone"), result.Imported));
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderCanceled");
        }
        catch (Exception error) when (IsFolderError(error))
        {
            if (IsCurrentSaveView(generation)) ShowSavesNoticeText(error.Message);
        }
        finally { EndSaveWork(); }
    }

    private async Task RestoreSavesAsync(SaveHistoryEntry? history = null)
    {
        if (!BeginSaveWork()) return;
        int generation = _saveViewGeneration;
        try
        {
            var settings = _access.Current;
            var snapshot = SaveSnapshot(settings);
            string target = SavesDirNow();
            var sameSelection = LauncherSaves.WatchSelection(settings);
            bool StillCurrent() => generation == _saveViewGeneration && ReferenceEquals(settings, _access.Current)
                && sameSelection() && SameSaveContext(snapshot) && string.Equals(target, SavesDirNow(), StringComparison.OrdinalIgnoreCase);
            if (PortInUse?.Invoke() == true)
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }
            string? archive = history?.File ?? await PickOpenFileAsync([".zip"], LauncherSaves.BackupDirOf(settings));
            if (archive is null || !IsCurrentSaveView(generation))
                return;

            if (!StillCurrent())
            {
                ShowSavesNotice("savesFolderChanged");
                return;
            }
            if (PortInUse?.Invoke() == true)
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }
            bool cnf = LauncherSaves.IsCnf(snapshot.Ui.SelectedRepo);
            // Native saves use the fixed player path, even when an unrelated custom folder is configured.
            if (!cnf && !CanWriteSaveArchive(settings, target))
                return;

            var backupInfo = await Task.Run(() => LauncherSaves.InspectBackup(archive)).ConfigureAwait(true);
            if (!IsCurrentSaveView(generation)) return;
            if (!StillCurrent())
            {
                ShowSavesNotice("savesFolderChanged");
                return;
            }
            if (PortInUse?.Invoke() == true)
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }
            if (history != null && !HistoryMatches(history, backupInfo, settings))
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaveHistory(_saveTab == SaveTab.History);
                return;
            }
            if (backupInfo.Status == "multiple_roots")
            {
                ShowSavesNotice("savesRestoreMultiRoot");
                return;
            }
            if (backupInfo.Status is "invalid_zip" or "unreadable")
            {
                ShowSavesNoticeText(Loc(
                    backupInfo.Status == "invalid_zip" ? "savesRestoreInvalidArchive" : "savesRestoreUnreadableArchive",
                    backupInfo.Status == "invalid_zip"
                        ? "该备份压缩包已损坏或包含不安全路径，已取消还原。"
                        : "无法读取所选备份压缩包，请确认文件未被占用或有读取权限。"));
                return;
            }

            if (cnf != (backupInfo.Status == "cnf"))
            {
                ShowSavesNotice("savesCnfWrongFormat");
                return;
            }
            var theme = DialogTheme();
            var confirmBody = new StackPanel { Spacing = 8 };
            confirmBody.Children.Add(LauncherDialog.Text(
                string.Format(CultureInfo.CurrentCulture,
                    Loc("savesRestoreConfirmArchive", "备份文件：{0}"), Path.GetFileName(archive)),
                theme));
            confirmBody.Children.Add(LauncherDialog.Text(
                string.Format(CultureInfo.CurrentCulture,
                    Loc("savesRestoreConfirmTarget", "目标目录：{0}"), target),
                theme, fontSize: 12, monospace: true));
            confirmBody.Children.Add(LauncherDialog.Text(
                string.Format(CultureInfo.CurrentCulture,
                    Loc("savesRestoreConfirmStats", "包内内容：{0} 个有效存档槽位，共 {1} 个文件（解压约 {2}）"),
                    backupInfo.SlotCount,
                    backupInfo.FileCount,
                    LauncherPaths.FormatBytes(backupInfo.TotalUncompressedBytes)),
                theme));
            if (backupInfo.SuspiciouslyEmpty)
            {
                confirmBody.Children.Add(LauncherDialog.Text(
                    Loc("savesRestoreConfirmEmptyWarning", "警告：该压缩包内未检测到有效存档槽位，继续还原可能清空或覆盖现有存档。"),
                    theme with { Text = (_dangerBrush as SolidColorBrush)?.Color ?? theme.Accent }));
            }
            confirmBody.Children.Add(LauncherDialog.Text(
                cnf ? Get("savesCnfRestoreNote") : Loc("savesRestoreConfirmBackupNote", "还原会替换当前存档组的全部进度。备份中没有的槽位将从当前组移除。启动器会先备份现有进度，备份失败时停止还原。"),
                theme with { Text = theme.Muted }, fontSize: 12));
            if (!cnf)
                confirmBody.Children.Add(LauncherDialog.Text(Get("savesRestoreSelectionNote"),
                    theme with { Text = theme.Muted }, fontSize: 12));

            var confirmDialog = LauncherDialog.Create(
                XamlRoot,
                theme,
                Loc("savesRestoreConfirmTitle", "确认还原存档备份"),
                LauncherDialog.Scroll(confirmBody, 280),
                primaryButtonText: Loc("savesRestoreConfirmAction", "备份并还原"),
                closeButtonText: Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            ApplySaveDialogPalette(confirmDialog);
            AutomationProperties.SetAutomationId(confirmDialog, "SavesRestoreConfirmDialog");

            if (await LauncherDialog.ShowSerializedAsync(confirmDialog, "saves") != ContentDialogResult.Primary)
                return;
            if (!IsCurrentSaveView(generation)) return;
            if (!StillCurrent())
            {
                ShowSavesNotice("savesFolderChanged");
                return;
            }
            if (PortInUse?.Invoke() == true)
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }

            if (history != null && !HistoryMatches(history, backupInfo, settings))
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaveHistory(_saveTab == SaveTab.History);
                return;
            }
            ShowSavesNotice("savesRestoreWorking");
            var result = await TrackSaveAsync("savesRestoreAction", () => LauncherSaves.RestoreBackupAsync(_saveAccess,
                settings, archive, target, null, CancellationToken.None, StillCurrent,
                persistSelection: cnf ? null : () => _access.PersistSaveSelection(settings, false), confirmed: backupInfo));
            if (!IsCurrentSaveView(generation) || !SameSaveContext(snapshot)) return;
            ShowRestoreResult(result);
            RefreshSaves();
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderCanceled");
        }
        catch (Exception error) when (IsFolderError(error))
        {
            if (IsCurrentSaveView(generation)) ShowSavesNoticeText(error.Message);
        }
        finally { EndSaveWork(); }
    }

    private void ShowRestoreResult(SaveOperationResult result) => ShowSavesNoticeText(result.Ok
        ? string.Format(Get("savesRestoreDone"), result.Imported)
        : result.FailureOperation switch
        {
            "SaveBusy" => Get("shaderCleanupBusy"),
            "SaveChanged" or "SaveConflict" => Get("savesFolderChanged"),
            "SaveInvalid" => Get(CnfSaveView ? "savesCloudCnfBlocked" : "savesRestoreInvalidTarget"),
            "SaveMultipleRoots" => Get("savesRestoreMultiRoot"),
            "SavePersist" => Get("savesSelectionSaveFailed"),
            "SaveBackup" => Get("savesRestoreBackupFailed"),
            _ => result.Error,
        });

    /// <summary>Queue the selected source for the next launch, when the port's actual save root is known.</summary>
    internal bool MarkActiveSlot(string sourceSavesDir, string slotId, bool refreshUi = true)
    {
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        if (!LauncherSaves.TryMarkActiveSlot(settings, repo, sourceSavesDir, slotId,
                () => _access.PersistSaveSelection(settings, false)))
        {
            ShowSavesNotice("savesSelectionSaveFailed");
            return false;
        }
        string label = _selectedSaveView is { } selected && selected.RootDir == sourceSavesDir && selected.SlotId == slotId
            ? selected.SlotBadgeText ?? selected.DisplayTitle : slotId;
        ShowSavesNoticeText(string.Format(Get("savesActiveDone"), label));
        if (refreshUi)
            RefreshSaves();
        return true;
    }

    private async Task DeleteSlotAsync(string sourceSavesDir, string slotId)
    {
        int generation = _saveViewGeneration;
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        string currentRoot = SavesDirNow();
        string targetDir = string.IsNullOrEmpty(sourceSavesDir) ? currentRoot : sourceSavesDir;
        try
        {
            string title = Get("savesDeleteTitle");
            string slotLabel = slotId;
            if (_selectedSaveView is { } view && string.Equals(view.SlotId, slotId, StringComparison.OrdinalIgnoreCase))
            {
                var parts = new List<string>(3);
                if (!string.IsNullOrWhiteSpace(view.DisplayTitle)) parts.Add(view.DisplayTitle);
                if (!string.IsNullOrWhiteSpace(view.SlotBadgeText)) parts.Add(view.SlotBadgeText);
                if (!string.IsNullOrWhiteSpace(view.MetaText.Text)) parts.Add(view.MetaText.Text);
                if (parts.Count > 0)
                    slotLabel = $"{string.Join(" · ", parts)} ({slotId})";
            }
            string body = string.Format(Get("savesDeleteBody"), slotLabel);
            string confirm = Get("savesDeleteConfirm");
            string cancel = Get("cancel");
            ContentDialog dialog;
            try
            {
                // No picker controls here. Keep the dialog's own palette.
                var theme = DialogTheme();
                dialog = LauncherDialog.Create(XamlRoot, theme, title, LauncherDialog.Text(body, theme),
                    primaryButtonText: confirm, closeButtonText: cancel, defaultButton: ContentDialogButton.Close);
            }
            catch (COMException error)
            {
                LauncherLog.Write("saves", $"Using system delete confirmation (0x{error.HResult:X8}).");
                dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = title, Content = body,
                    PrimaryButtonText = confirm, CloseButtonText = cancel, DefaultButton = ContentDialogButton.Close
                };
            }
            var answer = await LauncherDialog.TryShowSerializedAsync(dialog, "saves");
            if (!IsCurrentSaveView(generation)) return;
            if (answer is null)
            {
                ShowSavesNotice("savesDeleteFailed");
                return;
            }
            if (answer != ContentDialogResult.Primary) return;

            if (!SaveRowsCurrent || !ReferenceEquals(settings, _access.Current) ||
                !string.Equals(repo, settings.Ui.SelectedRepo, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(currentRoot, SavesDirNow(), StringComparison.OrdinalIgnoreCase) ||
                _selectedSaveId != slotId || _selectedSaveRoot != sourceSavesDir ||
                !CanUseSelectedSlot || _selectedSaveView is not { IsAutosave: false } current ||
                !LauncherSaves.IsCurrentChoice(current.Choice))
            {
                ShowSavesNotice("savesFolderChanged");
                RefreshSaves();
                return;
            }
            var result = LauncherSaves.DeleteSelectedSlot(_saveAccess, settings, repo, currentRoot, targetDir, slotId,
                () => _access.PersistSaveSelection(settings, false));
            if (!result.Ok)
            {
                ShowSavesNotice(result.FailureOperation switch
                {
                    "SavePersist" => "savesSelectionSaveFailed",
                    "SaveBusy" => "shaderCleanupBusy",
                    "SaveBackup" => "savesDeleteBackupFailed",
                    "SaveChanged" or "SaveConflict" => "savesFolderChanged",
                    _ => "savesDeleteFailed",
                });
                return;
            }
            ShowSavesNotice("savesDeleteDone");
            RefreshSaves();
        }
        catch (COMException error)
        {
            LauncherLog.Write("saves", $"Delete dialog unavailable (0x{error.HResult:X8}).");
            ShowSavesNotice("savesDeleteFailed");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private string ActiveSlotForCurrentRepo()
    {
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        return LauncherSaves.ActiveSlotFor(settings, repo);
    }
}
