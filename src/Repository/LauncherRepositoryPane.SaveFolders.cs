using System.IO;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane
{
    private CancellationTokenSource? _saveFolderHint;

    private static async Task<string?> PickSaveDirectoryAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    // A legacy path can point inside Player~…\vN. Only suggest a correction here.
    // The user must review the chosen root before the setting is persisted.
    private async Task CheckConfiguredFolderAsync(string path, LauncherSettings snapshot)
    {
        using var hint = new CancellationTokenSource();
        _saveFolderHint = hint;
        List<SaveFolderScan> roots;
        try
        {
            var result = await Task.Run(() => LauncherSaves.IsValidSaveTarget(path, _access.Current)
                ? null : LauncherSaves.ScanSaveFolders(path, hint.Token));
            if (result is null)
                return;
            roots = result;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (IsFolderError(error)) { roots = []; }
        finally
        {
            if (ReferenceEquals(_saveFolderHint, hint))
                _saveFolderHint = null;
        }

        if (hint.IsCancellationRequested || !SavePageVisible || !SameSaveContext(snapshot) || path != _currentSavesDir)
            return;
        SavesStatusCard.Visibility = Visibility.Collapsed;
        SavesDirInfoGrid.Visibility = Visibility.Visible;
        SavesEmptyCard.Visibility = Visibility.Visible;
        SavesEmptyTitle.Text = Get("savesFolderWrongLevel");
        SavesEmptyBody.Text = roots.Count switch
        {
            0 => Get("savesFolderNoRoot"),
            1 => string.Format(Get("savesFolderSuggestion"), roots[0].Root),
            _ => string.Format(Get("savesFolderSuggestions"), roots.Count),
        };
        SavesRepairButton.Visibility = roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_reduceMotion)
        {
            var offset = new TranslateTransform();
            SavesEmptyCard.RenderTransform = offset;
            AnimatePair(SavesEmptyCard, offset, 0, 1, 5, 0, 0, 170);
        }
    }

    private static bool IsFolderError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException
        or System.Runtime.InteropServices.COMException;

    // Archive import can create the default root. Only reject a manually
    // configured, invalid path (for example a legacy Player~…\vN selection).
    private bool CanWriteSaveArchive(LauncherSettings settings, string target)
    {
        if (settings.Saves.Dir.Length == 0 || LauncherSaves.IsValidSaveTarget(target, _access.Current))
            return true;
        ShowSavesNotice("savesFolderInvalidTarget");
        return false;
    }

    private async Task RunSaveFolderAsync(bool import, string? path = null, bool fromArchive = false, int? preferredSlot = null)
    {
        if (CnfSaveView || XamlRoot is null || (!import && _access.Current.Saves.Profile != 0) ||
            !BeginSaveWork(requireRows: import || path is not null))
            return;
        string? work = null;
        int generation = _saveViewGeneration;
        try
        {
            var settings = _access.Current;
            var snapshot = SaveSnapshot(settings);
            string previous = settings.Saves.Dir;
            string target = SavesDirNow();
            bool StillCurrent() => IsCurrentSaveView(generation) && ReferenceEquals(settings, _access.Current)
                && SameSaveContext(snapshot)
                && string.Equals(target, SavesDirNow(), StringComparison.OrdinalIgnoreCase);
            bool Busy() => PortInUse?.Invoke() == true || McpToolHelpers.DetectRunningGameProcesses(settings).Running;

            if (Busy())
            {
                ShowSavesNotice("shaderCleanupBusy");
                return;
            }
            if (import && !await Task.Run(() => LauncherSaves.IsValidSaveTarget(target, _access.Current)))
            {
                if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderInvalidTarget");
                return;
            }

            if (!StillCurrent()) return;
            path ??= fromArchive ? await PickOpenFileAsync(SaveArchiveExtensions) : await PickSaveDirectoryAsync();
            if (string.IsNullOrWhiteSpace(path) || !StillCurrent())
                return;

            if (!import)
            {
                var roots = await WithFolderProgressAsync("savesFolderScanning", ct => Task.Run(() =>
                {
                    var found = LauncherSaves.ScanSaveFolders(path, ct);
                    if (found.Count == 0 && LauncherSaves.IsValidSaveTarget(path, _access.Current))
                        found.Add(new SaveFolderScan(path, []));
                    return found;
                }, ct));
                if (!StillCurrent()) return;
                if (roots.Count == 0)
                {
                    ShowSavesNotice("savesFolderNoRoot");
                    return;
                }
                string? chosen = await ChooseSaveRootAsync(path, roots);
                if (chosen is null)
                    return;
                if (!await Task.Run(() => LauncherSaves.IsValidSaveTarget(chosen, _access.Current)) || !StillCurrent())
                {
                    if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderChanged");
                    return;
                }
                using var operation = _deployment.TryEnter();
                if (operation is null || Busy())
                {
                    ShowSavesNotice("shaderCleanupBusy");
                    return;
                }
                settings.Saves.Dir = chosen;
                if (!_access.PersistSaveSelection(settings, true))
                {
                    settings.Saves.Dir = previous;
                    ShowSavesNotice("savesFolderSaveFailed");
                    return;
                }
                RefreshSaves();
                ShowSavesNotice("savesBrowseDone");
                return;
            }

            string? archive = fromArchive ? path : null;
            work = Directory.CreateTempSubdirectory("vi-saves-").FullName;
            string? extraction = fromArchive ? Path.Combine(work, "unpacked") : null;
            string loose = Path.Combine(work, "loose");
            var scan = await WithFolderProgressAsync("savesFolderScanning", ct => Task.Run(async () =>
            {
                if (extraction is not null)
                    await LauncherSaves.ExtractSaveArchiveAsync(path, extraction, ct).ConfigureAwait(false);
                return PrepareFolderImport(extraction ?? path, target, loose, ct);
            }, ct));
            if (!StillCurrent()) return;
            if (scan.Rows.Count == 0)
            {
                if (scan.Invalid.Count > 0)
                    ShowSavesNoticeText(string.Format(Get("savesInvalidSourceVersion"), scan.Invalid[0]));
                else
                    ShowSavesNotice(scan.Overlaps.Count > 0 ? "savesFolderOverlap" : "savesFolderNoSlots");
                return;
            }
            var selected = await PreviewFolderImportAsync(target, scan, path, extraction, preferredSlot);
            if (selected.Count == 0 || !StillCurrent())
                return;
            // Recheck after the progress dialog acquires the UI gate. The engine
            // owns the port operation lock and revalidates both fingerprints.
            var result = await WithFolderProgressAsync("savesImportWorking", ct =>
            {
                if (!StillCurrent())
                    return Task.FromResult(SaveOperationResult.Fail("", "SaveChanged"));
                if (Busy())
                    return Task.FromResult(SaveOperationResult.Fail("", "SaveBusy"));
                return TrackSaveAsync(fromArchive ? "savesImportAction" : "savesFolderAction",
                    () => LauncherSaves.ImportSaveFoldersAsync(_saveAccess, settings, target, selected, ct, preserveArchive: archive));
            });
            if (!IsCurrentSaveView(generation)) return;
            RefreshSaves();
            ShowImportResult(result);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSaveView(generation)) ShowSavesNotice("savesFolderCanceled");
        }
        catch (InvalidDataException)
        {
            if (IsCurrentSaveView(generation)) ShowSavesNotice(fromArchive ? "savesArchiveInvalid" : "savesFolderInvalid");
        }
        catch (Exception error) when (IsFolderError(error))
        {
            if (IsCurrentSaveView(generation)) ShowSavesNoticeText(string.Format(Get("savesFolderFailed"), error.Message));
        }
        finally
        {
            EndSaveWork();
            if (work is not null)
                await Task.Run(() => LauncherPaths.DeleteTree(work));
        }
    }

    private void ShowImportResult(SaveOperationResult result) => ShowSavesNoticeText(result.Ok
        ? string.Format(Get("savesFolderDone"), result.Imported, result.Replaced)
        : result.FailureOperation switch
        {
            "SaveBusy" => Get("shaderCleanupBusy"),
            "SaveConflict" or "SaveChanged" => Get("savesFolderChanged"),
            "SaveInvalid" => Get("savesFolderInvalid"),
            "SaveArchiveOverlap" => Get("savesFolderOverlap"),
            "SaveBackup" => Get("savesFolderBackupFailed"),
            "SaveRecovery" => string.Format(Get("savesPendingImport"), result.Error),
            "SaveCopy" => Get("savesFolderCopyFailed"),
            _ => string.Format(Get("savesFolderFailed"), result.Error),
        });

    private async Task<T> WithFolderProgressAsync<T>(string titleKey, Func<CancellationToken, Task<T>> start,
        CancellationToken lifetime = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get(titleKey),
            new ProgressBar { IsIndeterminate = true, Foreground = _accentBrush, Margin = new Thickness(0, 10, 0, 8) },
            closeButtonText: Get("cancel"), defaultButton: ContentDialogButton.Close);
        ApplySaveDialogPalette(dialog);
        AutomationProperties.SetAutomationId(dialog, "SavesFolderProgress");
        bool running = false;
        async Task<T> RunAsync()
        {
            running = true;
            await Task.Yield();
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                return await start(cancellation.Token);
            }
            finally
            {
                running = false;
                dialog.Hide();
            }
        }
        Task<T>? work = null;
        dialog.Opened += (_, _) => work = RunAsync();
        dialog.Closing += (_, args) =>
        {
            if (!running)
                return;
            args.Cancel = true;
            cancellation.Cancel();
            dialog.CloseButtonText = Get("savesFolderCanceling");
        };
        await LauncherDialog.TryShowSerializedAsync(dialog, "saves", () => !lifetime.IsCancellationRequested);
        return work is null ? throw new OperationCanceledException() : await work;
    }

    private async Task<string?> ChooseSaveRootAsync(string picked, List<SaveFolderScan> roots)
    {
        var theme = DialogTheme();
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(LauncherDialog.Text(string.Format(Get("savesFolderPicked"), picked), theme));
        body.Children.Add(LauncherDialog.Text(Get("savesFolderUseHint"), theme));
        var dialog = LauncherDialog.Create(XamlRoot, theme, Get("savesBrowsePreviewAction"),
            LauncherDialog.Scroll(body), primaryButtonText: Get("savesFolderUse"), closeButtonText: Get("cancel"),
            defaultButton: ContentDialogButton.Close);
        ApplySaveDialogPalette(dialog);
        AutomationProperties.SetAutomationId(dialog, "SavesFolderRoots");
        string? choice = roots.Count == 1 ? roots[0].Root : null;
        dialog.IsPrimaryButtonEnabled = choice is not null;
        for (int index = 0; index < roots.Count; index++)
        {
            var root = roots[index];
            var radio = new RadioButton
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = FolderLabel(root.Root, 13), IsChecked = choice == root.Root,
            };
            SetFocusBrushes(radio, _accentBrush, _cardBrush);
            AutomationProperties.SetName(radio, root.Root);
            AutomationProperties.SetAutomationId(radio, $"SavesFolderRoot_{index}");
            radio.Checked += (_, _) => { choice = root.Root; dialog.IsPrimaryButtonEnabled = true; };
            body.Children.Add(radio);
        }
        return await LauncherDialog.ShowSerializedAsync(dialog, "saves") == ContentDialogResult.Primary ? choice : null;
    }

    private sealed record FolderPreview(List<SaveFolderSelection> Rows, List<string> Overlaps, List<string> Invalid, string LooseRoot);
    private static string RelativeSlot(SaveSlot slot) => Path.Combine(slot.Provider, slot.User, slot.Id);

    private static FolderPreview PrepareFolderImport(string path, string target, string loose, CancellationToken ct)
    {
        string destination = LauncherSaves.CanonicalPath(target);
        var rows = new List<SaveFolderSelection>();
        var overlaps = new List<string>();
        var invalid = new List<string>();
        var roots = LauncherSaves.ScanSaveFolders(path, ct);
        if (roots.Count == 0)
        {
            Directory.CreateDirectory(loose);
            if (LauncherSaves.StageLooseSaveFolder(path, target, loose, ct) is { } single)
                roots.Add(single);
        }
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            string source = LauncherSaves.CanonicalPath(root.Root);
            if (LauncherPaths.IsInside(source, destination) || LauncherPaths.IsInside(destination, source))
            {
                overlaps.Add(root.Root);
                continue;
            }
            foreach (var slot in root.Slots)
            {
                if (LauncherSaves.InvalidImportSource(slot, ct) is { } problem)
                {
                    invalid.Add(Path.Combine(slot.Provider, slot.User, problem));
                    continue;
                }
                rows.Add(new SaveFolderSelection(root.Root, slot, false)
                {
                    ConfirmedSourceHash = LauncherSaves.SaveFolderSlotFingerprint(slot, ct),
                });
            }
        }
        return new FolderPreview(rows, overlaps, invalid, loose);
    }

    private TextBlock FolderLabel(string text, double size = 12, bool muted = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, Foreground = muted ? _mutedBrush : _textBrush,
    };

    private (string Title, string? Badge) SaveSlotLabels(SaveSlot slot)
    {
        string? badge = slot.IsAutosave ? Get("savesSlotAutosaveBadge")
            : slot.SlotNumber is { } num ? string.Format(Get("savesSlotManualBadgeFormat"), LauncherSaves.ManualSlotLabel(num)) : null;
        string title = slot.CleanTitle;
        return title.Length > 0 ? (title, badge) : (badge ?? slot.Id.Split('~')[0], null);
    }

    private string SlotDescription(SaveSlot slot)
    {
        var (title, badge) = SaveSlotLabels(slot);
        return string.Join(" · ", new[] { title, badge, slot.Version, slot.ModifiedLabel, slot.SizeLabel }
            .Where(value => !string.IsNullOrEmpty(value)));
    }

    private sealed record SlotChoices(SaveFolderSelection Source, List<SaveFolderMapping> Options,
        int? Recommended, IReadOnlyDictionary<string, string> Hashes);

    // Bind the approval to exactly the source and destination bytes visible in this review.
    // Fingerprints for occupied slots are shared across the batch and computed off the UI thread.
    private static List<SlotChoices> PrepareSlotChoices(string target, List<SaveFolderSelection> sources, CancellationToken ct,
        int? preferredSlot, int reservedMask)
    {
        var existing = LauncherSaves.ListSlotsReadOnly(target);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reserved = new HashSet<int>();
        var rows = new List<SlotChoices>();
        foreach (var source in sources)
        {
            var options = LauncherSaves.MapSaveFolderSlots(target, source.Slot, existing, ct);
            foreach (var option in options)
                if (!option.Blocked && option.Existing is not null && !hashes.ContainsKey(option.RelativePath))
                    hashes[option.RelativePath] = option.DestinationHash;
            int? free = options.Where(m => !m.Blocked && m.Existing is null &&
                    m.SlotNumber is int n && !reserved.Contains(n))
                .OrderByDescending(m => m.SlotNumber == preferredSlot)
                .ThenByDescending(m => (reservedMask & (1 << m.SlotNumber!.Value)) != 0)
                .FirstOrDefault()?.SlotNumber;
            if (free is int number) reserved.Add(number);
            rows.Add(new SlotChoices(source, options, free, hashes));
        }
        return rows;
    }

    // LauncherDialog.Create owns the common button, text and checkbox keys. Keep
    // popup-only resources local to this dictionary, never reparent pane resources.
    private void ApplySaveDialogPalette(ContentDialog dialog)
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        try
        {
            var r = dialog.Resources;
            var theme = DialogTheme();
            var accent = new SolidColorBrush(theme.ControlAccent);
            var muted = new SolidColorBrush(theme.Muted);
            var ink = new SolidColorBrush(theme.OnAccent);
            var surface = new SolidColorBrush(theme.Surface);
            r["FocusStrokeColorOuterBrush"] = accent;
            r["FocusStrokeColorInnerBrush"] = surface;
            r["CheckBoxCheckBackgroundStrokeUnchecked"] = muted;
            foreach (string state in new[] { "", "PointerOver", "Pressed" })
            {
                r["RadioButtonOuterEllipseCheckedFill" + state] = accent;
                r["RadioButtonOuterEllipseCheckedStroke" + state] = accent;
                r["RadioButtonOuterEllipseStroke" + state] = state == "" ? muted : accent;
                r["RadioButtonCheckGlyphFill" + state] = ink;
            }
            SetFocusBrushes(dialog, accent, surface);
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            LauncherLog.Write("saves", $"Dialog accent unavailable (0x{error.HResult:X8}).");
        }
    }

    private void ApplySlotPickerPalette(ComboBox picker)
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        var r = picker.Resources;
        SetFocusBrushes(picker, _accentBrush, _cardBrush);
        r["ComboBoxItemPillFillBrush"] = _accentBrush;
        r["ComboBoxBackgroundBorderBrushFocused"] = _accentBrush;
        r["ComboBoxBackgroundFocused"] = _accentSoftBrush;
        r["ComboBoxForegroundFocused"] = _onAccentSoftBrush;
        r["ComboBoxDropDownGlyphForegroundFocused"] = _accentBrush;
        r["ComboBoxDropDownGlyphForeground"] = _accentBrush;
        r["ComboBoxDropDownBackground"] = new SolidColorBrush(DialogTheme().Surface);
        r["ComboBoxDropDownBorderBrush"] = _lineBrush;
        r["ComboBoxDropDownForeground"] = _textBrush;
        // WinUI paints HighlightBackground behind the normal combo surface on focus.
        // Let that plate own the outline and distinguish the idle field with a fill.
        picker.BorderThickness = new Thickness(0);
        picker.Background = (Brush)Resources["RepositoryControlBrush"];
        r["ComboBoxForeground"] = _textBrush;
        r["ComboBoxItemForeground"] = _textBrush;
        foreach (string state in new[] { "PointerOver", "Pressed" })
        {
            var fill = Resources[state == "PointerOver" ? "RepositoryControlHoverBrush" : "RepositoryControlPressedBrush"];
            r["ComboBoxBackground" + state] = fill;
            r["ComboBoxForeground" + state] = _textBrush;
            r["ComboBoxItemBackground" + state] = fill;
            r["ComboBoxItemForeground" + state] = _textBrush;
        }
        foreach (string state in new[] { "", "Unfocused", "PointerOver", "Pressed" })
        {
            r["ComboBoxItemBackgroundSelected" + state] = _accentSoftBrush;
            r["ComboBoxItemForegroundSelected" + state] = _onAccentSoftBrush;
        }
    }

    private Border SlotCard(FrameworkElement child)
    {
        var card = new Border
        {
            BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            Background = _cardBrush, CornerRadius = new CornerRadius(DialogTheme().Rounded ? 6 : 0), Child = child,
        };
        if (child is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton choice) return card;

        // Selection and keyboard focus share one outline. Keep the content stationary
        // as it thickens, and retain the system focus indicator in high contrast.
        bool systemFocus = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        choice.UseSystemFocusVisuals = systemFocus;
        void Paint()
        {
            bool selected = choice.IsChecked == true;
            bool keyboard = !systemFocus && choice.FocusState == FocusState.Keyboard;
            card.Background = selected ? _accentSoftBrush : _cardBrush;
            card.BorderBrush = keyboard || (selected && !systemFocus) ? _accentBrush : _lineBrush;
            card.BorderThickness = new Thickness(keyboard ? 2 : 1);
            choice.Margin = keyboard ? new Thickness(9, 0, 5, 0) : new Thickness(10, 1, 6, 1);
        }
        choice.Checked += (_, _) => Paint();
        choice.Unchecked += (_, _) => Paint();
        choice.GotFocus += (_, _) => Paint();
        choice.LostFocus += (_, _) => Paint();
        Paint();
        return card;
    }

    private void AnimateSlotCard(FrameworkElement card)
    {
        if (_reduceMotion) return;
        var offset = new TranslateTransform();
        card.RenderTransform = offset;
        AnimatePair(card, offset, 0, 1, 6, 0, 0, 165);
    }

    private StackPanel SlotList() => new() { Spacing = 7, Padding = new Thickness(0, 0, 10, 0) };

    private ScrollViewer ScrollSlots(StackPanel list) =>
        LauncherDialog.Scroll(list, Math.Clamp(XamlRoot.Size.Height - 252, 128, 430));

    private TextBlock SlotPath(string text)
    {
        string display = Path.GetFullPath(text);
        if (display.Length > 52 && Path.GetDirectoryName(display) is { } parent)
            display = Path.Combine(Path.GetPathRoot(display) ?? "", "…", Path.GetFileName(parent), Path.GetFileName(display));
        var label = FolderLabel(display, muted: true);
        AutomationProperties.SetName(label, text);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.IsTextSelectionEnabled = true;
        ToolTipService.SetToolTip(label, text);
        return label;
    }

    private async Task<List<SaveFolderSelection>> PreviewFolderImportAsync(string target, FolderPreview scan,
        string picked, string? extraction, int? preferredSlot)
    {
        var chosen = new HashSet<SaveFolderSelection> { scan.Rows[0] };
        int reservedMask = ReservedSlotMask();
        // A clean, single-slot ZIP needs only a destination. Back still opens source review.
        bool singleZip = extraction is not null && Path.GetExtension(picked).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            && scan.Rows.Count == 1 && scan.Invalid.Count == 0 && scan.Overlaps.Count == 0;
        while (singleZip || await PickImportSourcesAsync(scan, chosen, picked, extraction))
        {
            singleZip = false;
            var sources = scan.Rows.Where(chosen.Contains).ToList();
            if (sources.Count is < 1 or > LauncherSaves.ManualSlotCount) return [];
            var rows = await WithFolderProgressAsync("savesFolderScanning", ct =>
                Task.Run(() => PrepareSlotChoices(target, sources, ct, preferredSlot, reservedMask), ct));
            var result = await PickImportTargetsAsync(target, rows);
            if (result is not null) return result;
        }
        return [];
    }

    private async Task<bool> PickImportSourcesAsync(FolderPreview scan, HashSet<SaveFolderSelection> chosen,
        string picked, string? extraction)
    {
        var list = SlotList();
        foreach (string problem in scan.Invalid)
            list.Children.Add(FolderLabel(string.Format(Get("savesInvalidSourceVersion"), problem)));
        if (scan.Overlaps.Count > 0)
            list.Children.Add(FolderLabel(Get("savesFolderOverlap") + "\n" + string.Join("\n", scan.Overlaps)));
        var summary = FolderLabel(string.Empty, 13);
        var selectAll = new Button
        {
            Content = Loc("savesImportSelectAll", "全选"),
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            Style = (Style)Resources["SavesSecondaryButtonStyle"],
        };
        var clearAll = new Button
        {
            Content = Loc("savesImportClearAll", "取消全选"),
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            Style = (Style)Resources["SavesSecondaryButtonStyle"],
        };
        AutomationProperties.SetAutomationId(selectAll, "SavesFolderSelectAll");
        AutomationProperties.SetAutomationId(clearAll, "SavesFolderClearAll");
        var batchActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Visibility = scan.Rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed,
            Children = { selectAll, clearAll },
        };
        var body = new StackPanel { Spacing = 10, Children = { batchActions, ScrollSlots(list), summary } };
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get("savesFolderPreview"), body,
            primaryButtonText: Get("savesSlotChoose"), closeButtonText: Get("cancel"),
            defaultButton: ContentDialogButton.Primary);
        ApplySaveDialogPalette(dialog);
        AutomationProperties.SetAutomationId(dialog, "SavesFolderPreview");
        var checkBoxes = new List<(SaveFolderSelection Row, CheckBox Box)>();
        bool bulkUpdating = false;
        void UpdateSummary()
        {
            dialog.IsPrimaryButtonEnabled = chosen.Count is > 0 and <= LauncherSaves.ManualSlotCount;
            summary.Text = string.Format(Get(chosen.Count > LauncherSaves.ManualSlotCount ?
                "savesFolderLimit" : "savesSlotCount"), chosen.Count, LauncherSaves.ManualSlotCount);
            int maxSelectable = Math.Min(scan.Rows.Count, LauncherSaves.ManualSlotCount);
            selectAll.IsEnabled = chosen.Count < maxSelectable;
            clearAll.IsEnabled = chosen.Count > 0;
        }
        selectAll.Click += (_, _) =>
        {
            bulkUpdating = true;
            try
            {
                chosen.Clear();
                foreach (var (row, box) in checkBoxes)
                {
                    bool pick = chosen.Count < LauncherSaves.ManualSlotCount;
                    if (pick) chosen.Add(row);
                    box.IsChecked = pick;
                }
            }
            finally { bulkUpdating = false; }
            UpdateSummary();
        };
        clearAll.Click += (_, _) =>
        {
            bulkUpdating = true;
            try
            {
                chosen.Clear();
                foreach (var (_, box) in checkBoxes)
                    box.IsChecked = false;
            }
            finally { bulkUpdating = false; }
            UpdateSummary();
        };

        int index = 0;
        foreach (var group in scan.Rows.GroupBy(row => row.Root, StringComparer.OrdinalIgnoreCase))
        {
            string origin = group.Key;
            if (string.Equals(group.Key, scan.LooseRoot, StringComparison.OrdinalIgnoreCase))
                origin = picked;
            else if (extraction is not null)
            {
                string relative = Path.GetRelativePath(extraction, group.Key);
                origin = relative == "." ? picked : Path.Combine(picked, relative);
            }
            list.Children.Add(SlotPath(origin));
            var repeated = group.GroupBy(row => row.Slot.SlotNumber).Where(g => g.Count() > 1)
                .Select(g => g.Key).ToHashSet();
            foreach (var row in group)
            {
                var slot = row.Slot;
                var (title, badge) = SaveSlotLabels(slot);
                var heading = FolderLabel(title, 14);
                heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                var labels = new StackPanel { Spacing = 3, Children = { heading,
                    FolderLabel(string.Join(" · ", new[] { badge, slot.ModifiedLabel, slot.SizeLabel }
                        .Where(s => !string.IsNullOrEmpty(s))), muted: true) } };
                if (repeated.Contains(slot.SlotNumber))
                    labels.Children.Add(FolderLabel(RelativeSlot(slot), muted: true));
                var box = new CheckBox
                {
                    Content = labels, IsChecked = chosen.Contains(row),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(12, 9, 8, 9),
                };
                ToolTipService.SetToolTip(box, RelativeSlot(slot));
                AutomationProperties.SetAutomationId(box, $"SavesFolderSlot_{index++}");
                AutomationProperties.SetName(box, $"{SlotDescription(slot)} · {origin} · {RelativeSlot(slot)}");
                SetFocusBrushes(box, _accentBrush, _accentSoftBrush);
                var card = SlotCard(box);
                checkBoxes.Add((row, box));
                void Refresh()
                {
                    if (bulkUpdating) return;
                    bool selected = box.IsChecked == true;
                    if (selected) chosen.Add(row); else chosen.Remove(row);
                    UpdateSummary();
                }
                box.Checked += (_, _) => Refresh();
                box.Unchecked += (_, _) => Refresh();
                Refresh();
                list.Children.Add(card);
            }
        }
        dialog.Opened += (_, _) => AnimateSlotCard(body);
        return await LauncherDialog.ShowSerializedAsync(dialog, "saves") == ContentDialogResult.Primary;
    }

    // A null result navigates back; an empty selection cancels the whole import.
    private async Task<List<SaveFolderSelection>?> PickImportTargetsAsync(string target, List<SlotChoices> rows,
        CancellationToken lifetime = default)
    {
        var list = SlotList();
        var summary = FolderLabel(string.Empty, 13);
        AutomationProperties.SetAutomationId(summary, "SavesFolderSummary");
        var location = SlotPath(target);
        AutomationProperties.SetAutomationId(location, "SavesFolderTarget");
        var autoAssignButton = new Button
        {
            Content = Loc("savesImportAutoAssignFree", "自动分配空槽"),
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Resources["SavesSecondaryButtonStyle"],
            Visibility = rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(autoAssignButton, "SavesAutoAssignFreeButton");
        var body = new StackPanel { Spacing = 9, Children = { location, autoAssignButton, ScrollSlots(list), summary } };
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme(), Get("savesSlotChoose"), body,
            primaryButtonText: Get("savesFolderConfirm"), secondaryButtonText: Get("back"),
            closeButtonText: Get("cancel"), defaultButton: ContentDialogButton.Close);
        ApplySaveDialogPalette(dialog);
        if (!new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            dialog.PrimaryButtonStyle = (Style)Resources["SavesAccentButtonStyle"];
        AutomationProperties.SetAutomationId(dialog, "SavesSlotTargets");
        var selected = new Dictionary<SlotChoices, SaveFolderMapping>();
        var rowPickers = new List<(SlotChoices Row, LauncherComboBox Picker)>();
        void Review()
        {
            int replacements = selected.Values.Count(m => m.Existing is not null);
            bool conflict = selected.Values.Select(m => m.SlotNumber).Distinct().Count() != selected.Count;
            bool unavailable = rows.Any(row => row.Options.All(m => m.Blocked)) ||
                selected.Values.Select(m => (m.Provider, m.User)).Distinct().Skip(1).Any();
            bool complete = selected.Count == rows.Count && !conflict && !unavailable;
            dialog.IsPrimaryButtonEnabled = complete;
            dialog.DefaultButton = complete && replacements == 0 ? ContentDialogButton.Primary : ContentDialogButton.None;
            dialog.PrimaryButtonText = Get(replacements > 0 ? "savesSlotBackupReplace" : "savesFolderConfirm");
            summary.Text = conflict ? Get("savesFolderDuplicate")
                : unavailable ? Get("savesFolderBlocked")
                : !complete ? Get("savesSlotSelectHint")
                : replacements > 0 ? string.Format(Get("savesSlotWarning"), replacements)
                : Get("savesFolderPolicy");
            summary.Foreground = !complete || replacements > 0 ? _dangerBrush : _mutedBrush;
        }

        foreach (var row in rows)
        {
            var source = row.Source.Slot;
            var (name, badge) = SaveSlotLabels(source);
            var heading = FolderLabel(badge is null ? name : $"{name} · {badge}", 14);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ToolTipService.SetToolTip(heading, RelativeSlot(source));
            var options = row.Options.Where(m => !m.Blocked).OrderByDescending(m => m.SlotNumber == row.Recommended)
                .ThenByDescending(m => m.Existing is not null).ThenBy(m => m.SlotNumber).ToList();
            var suggested = options.FirstOrDefault(m => m.SlotNumber == row.Recommended);
            if (suggested is not null) selected[row] = suggested;
            string Label(SaveFolderMapping m) => string.Format(Get("savesSlotManualBadgeFormat"), LauncherSaves.ManualSlotLabel(m.SlotNumber!.Value));
            string Detail(SaveFolderMapping m) => m.Existing is { } old
                ? $"{Loc("savesSlotOccupiedPrefix", "[已有进度] ")}{(old.CleanTitle.Length > 0 ? old.CleanTitle : Get("savesSlotUnnamed"))} · {old.ModifiedLabel}"
                : $"{Loc("savesSlotFreePrefix", "[空槽] ")}{Get(m.SlotNumber == row.Recommended ? "savesSlotRecommended" : "savesSlotFree")}";

            if (rows.Count == 1)
            {
                body.Children.Insert(2, heading);
                foreach (var option in options)
                {
                    var title = FolderLabel(Label(option), 14);
                    title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    var detail = FolderLabel(Detail(option), muted: true);
                    if (option == suggested) detail.Foreground = _accentBrush;
                    var radio = new RadioButton
                    {
                        GroupName = "SaveImportDestination", IsChecked = option == suggested,
                        Padding = new Thickness(12, 8, 8, 8),
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new StackPanel { Spacing = 2, Children = { title, detail } },
                    };
                    SetFocusBrushes(radio, _accentBrush, _accentSoftBrush);
                    AutomationProperties.SetAutomationId(radio, $"SavesTarget_{option.SlotNumber}");
                    AutomationProperties.SetName(radio, $"{title.Text} · {detail.Text}");
                    ToolTipService.SetToolTip(radio, option.RelativePath);
                    radio.VerticalContentAlignment = VerticalAlignment.Center;
                    var card = SlotCard(radio);
                    radio.Checked += (_, _) => { selected[row] = option; Review(); };
                    list.Children.Add(card);
                }
            }
            else
            {
                var picker = new LauncherComboBox
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    PlaceholderText = Get("savesSlotChoose"), IsEnabled = options.Count > 0,
                };
                AutomationProperties.SetAutomationId(picker, $"SavesTargetPicker_{list.Children.Count}");
                AutomationProperties.SetName(picker, heading.Text);
                ApplySlotPickerPalette(picker);
                foreach (var option in options)
                {
                    var item = new ComboBoxItem { Content = $"{Label(option)} · {Detail(option)}", Tag = option };
                    SetFocusBrushes(item, _accentBrush, _cardBrush);
                    ToolTipService.SetToolTip(item, option.RelativePath);
                    picker.Items.Add(item);
                    if (option == suggested) picker.SelectedItem = item;
                }
                var warning = FolderLabel(string.Empty, muted: true);
                warning.Foreground = _dangerBrush;
                warning.Visibility = Visibility.Collapsed;
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedItem is not ComboBoxItem { Tag: SaveFolderMapping option }) return;
                    selected[row] = option;
                    warning.Visibility = option.Existing is null ? Visibility.Collapsed : Visibility.Visible;
                    if (option.Existing is { } previous)
                    {
                        warning.Text = string.Format(Get("savesFolderExisting"), SlotDescription(previous));
                        AnimateSlotCard(warning);
                    }
                    Review();
                };
                list.Children.Add(SlotCard(new StackPanel
                {
                    Spacing = 6, Padding = new Thickness(12, 10, 12, 10), Children = { heading, picker, warning },
                }));
                rowPickers.Add((row, picker));
            }
        }
        autoAssignButton.Click += (_, _) =>
        {
            var reserved = new HashSet<int>();
            foreach (var (row, picker) in rowPickers)
            {
                ComboBoxItem? match = null;
                foreach (var obj in picker.Items)
                {
                    if (obj is ComboBoxItem { Tag: SaveFolderMapping m } item && m.Existing is null &&
                        m.SlotNumber is int num && !reserved.Contains(num))
                    {
                        reserved.Add(num);
                        match = item;
                        break;
                    }
                }
                if (match is not null)
                    picker.SelectedItem = match;
            }
            Review();
        };
        Review();
        dialog.Opened += (_, _) => AnimateSlotCard(body);
        var answer = await ShowSlotDialogAsync(dialog, lifetime);
        if (answer == ContentDialogResult.Secondary) return null;
        if (answer != ContentDialogResult.Primary || !dialog.IsPrimaryButtonEnabled) return [];
        return rows.Select(row =>
        {
            var mapping = selected[row];
            return row.Source with
            {
                TargetSlot = mapping.SlotNumber, Replace = mapping.Existing is not null,
                ConfirmedRelativePath = mapping.RelativePath,
                ConfirmedDestinationHash = mapping.Existing is null ? string.Empty : row.Hashes[mapping.RelativePath],
            };
        }).ToList();
    }
}
