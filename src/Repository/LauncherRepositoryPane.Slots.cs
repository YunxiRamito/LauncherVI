using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane
{
    private enum SaveTab { Game, History, Settings }
    private SaveTab _saveTab;
    private bool[] _occupiedManualSlots = Enumerable.Repeat(true, LauncherSaves.ManualSlotCount).ToArray();
    private bool _allSlots;
    private int _minimumSlots;
    private Storyboard? _detailsAnimation;
    private Storyboard? _slotReveal;
    private Storyboard? _saveTabMotion;
    private readonly PageFrameCapture _saveTabCapture = new();
    private int _saveTabGeneration;

    private void InitSlotPage()
    {
        EnableSaveDrop(SavesGamePage);
        SaveNoteButton.Click += async (_, _) =>
        {
            if (CanUseSelectedSlot && SaveRowsCurrent) await EditSlotNoteAsync();
        };
        NewSaveButton.Click += async (_, _) => await OpenEmptySlotAsync();
        SaveCopyButton.Click += async (_, _) =>
        {
            if (CanUseSelectedSlot && SaveRowsCurrent) await CopySelectedToEmptyAsync();
        };
        SaveExportAllButton.Click += async (_, _) => await WriteSaveArchiveAsync(backup: false, all: true);
        SavesImportToggle.Click += (_, _) =>
        {
            SavesImportPanel.Visibility = SavesImportPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;
            if (SavesImportPanel.Visibility == Visibility.Visible)
                RevealSlotElement(SavesImportPanel);
        };
        SaveDetailsClose.Click += (_, _) => CloseDetails();
        SavesExpandButton.Click += (_, _) =>
        {
            _allSlots = !_allSlots;
            LayoutSlotGrid();
            RevealSlotElement(SavesSlotsPanel);
        };
    }

    private void LocalizeSlotPage()
    {
        SavesGameLabel.Text = Loc("savesGameTab", "游戏存档");
        SavesHistoryLabel.Text = Loc("savesHistoryTab", "历史备份");
        SavesSettingsLabel.Text = Loc("savesSettingsTab", "存档设置");
        SavesHeading.Text = Loc("savesManualHeading", "手动存档");
        SavesOtherHeading.Text = Loc("savesOtherLocations", "其他位置的存档");
        SavesDescription.Text = Loc("savesOtherHint", "这些存档仅供查看和导出。导入当前目录后即可使用。");
        SavesImportLabel.Text = Loc("savesBrowseImport", "导入存档");
        NewSaveText.Text = Loc("savesNewEmpty", "新建存档");
        SaveProfilesHeading.Text = Loc("savesProfilesHeading", "独立存档组");
        NewSaveProfileText.Text = Loc("savesProfileCreate", "新建存档组");
        SaveNoteButton.Content = Loc("savesEditNote", "编辑备注");
        SaveCopyLabel.Text = Loc("savesCopySlot", "复制到空闲槽位");
        SaveExportAllButton.Content = Loc("savesAllExport", "导出全部存档");
        SavesBlockedLabel.Text = SaveSlotWarning;
        string close = Loc("savesCloseDetails", "关闭存档详情");
        AutomationProperties.SetName(SaveDetailsClose, close);
        ToolTipService.SetToolTip(SaveDetailsClose, close);
        AutomationProperties.SetName(NewSaveButton, NewSaveText.Text);
        AutomationProperties.SetName(NewSaveProfileButton, NewSaveProfileText.Text);
        AutomationProperties.SetName(SavesImportToggle, SavesImportLabel.Text);
        AutomationProperties.SetName(SaveCopyButton, SaveCopyLabel.Text);
        AutomationProperties.SetName(SavesGameTab, SavesGameLabel.Text);
        AutomationProperties.SetName(SavesHistoryTab, SavesHistoryLabel.Text);
        AutomationProperties.SetName(SavesSettingsTab, SavesSettingsLabel.Text);
    }

    private string SaveSlotWarning => !CnfSaveView
        ? Loc("savesManualWarning", "部分槽位不可写，请检查存档位置和文件完整性。")
        : _language switch
        {
            "en" => "CNF keeps its own saves. You can view, back up and export them here. Load a slot in the game.",
            "ja" => "CNF 専用のセーブデータをここで確認、バックアップ、エクスポートできます。ロードはゲーム内で行ってください。",
            "zh-Hant" or "zh-TW" => "CNF 使用獨立存檔。可在這裡查看、備份和匯出，請在遊戲內讀取存檔。",
            _ => "CNF 使用独立存档。可在这里查看、备份和导出，请在游戏内读档。",
        };

    private static bool VisibleSaveStop(Control control)
    {
        if (!control.IsEnabled || !control.IsTabStop || !control.IsLoaded) return false;
        for (DependencyObject? element = control; element is UIElement current;
             element = VisualTreeHelper.GetParent(element))
        {
            if (current.Visibility != Visibility.Visible) return false;
            if (current is LauncherRepositoryPane) break;
        }
        return true;
    }

    internal bool TryCloseSlotDetails()
    {
        if (!SavePageVisible || _saveTab != SaveTab.Game) return false;
        if (_selectedSaveView != null)
        {
            if (SaveDetailsClose.IsEnabled) CloseDetails();
            return true;
        }
        if (SavesImportPanel.Visibility != Visibility.Visible) return false;
        SavesImportPanel.Visibility = Visibility.Collapsed;
        SavesImportToggle.Focus(FocusState.Programmatic);
        return true;
    }

    // Use arranged rectangles so one, two and three columns, wrapped toolbars and
    // disabled slots share the same keyboard and controller navigation.
    internal Control? FindSlotNeighbor(Control focused, IReadOnlyList<Control> stops, bool vertical, int direction)
    {
        if (!SavePageVisible || !VisibleSaveStop(focused)) return null;
        Windows.Foundation.Rect Bounds(Control item) => item.TransformToVisual(SavesSection)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, item.ActualWidth, item.ActualHeight));
        var from = Bounds(focused);
        Control? nearest = null;
        double score = double.MaxValue;
        foreach (var item in stops)
        {
            if (item == focused || !VisibleSaveStop(item)) continue;
            var to = Bounds(item);
            double distance = vertical
                ? direction > 0 ? to.Top - from.Bottom : from.Top - to.Bottom
                : direction > 0 ? to.Left - from.Right : from.Left - to.Right;
            if (distance < -1) continue;
            if (!vertical && (to.Bottom <= from.Top || to.Top >= from.Bottom)) continue;
            double offset = vertical ? Math.Abs(from.X + from.Width / 2 - to.X - to.Width / 2)
                : Math.Abs(from.Y + from.Height / 2 - to.Y - to.Height / 2);
            double next = Math.Max(0, distance) * 4 + offset;
            if (next >= score) continue;
            nearest = item;
            score = next;
        }
        return nearest;
    }

    private (FrameworkElement Page, Border Marker) SaveTabParts(SaveTab tab) => tab switch
    {
        SaveTab.Game => (SavesGamePage, SavesGameUnderline),
        SaveTab.History => (SavesHistoryPage, SavesHistoryUnderline),
        _ => (SavesSettingsPage, SavesSettingsUnderline)
    };

    private void FinishSaveTabMotion()
    {
        ++_saveTabGeneration;
        var story = _saveTabMotion;
        if (story is null) return;
        _saveTabMotion = null;
        PreviousSaveTab.Source = null;
        MovingSaveMarker.Visibility = Visibility.Collapsed;
        SaveTabParts(_saveTab).Marker.Opacity = 1;
        story.Stop();
    }

    private async void SavesTabClicked(object sender, RoutedEventArgs args)
    {
        var tab = ReferenceEquals(sender, SavesGameTab) ? SaveTab.Game
            : ReferenceEquals(sender, SavesHistoryTab) ? SaveTab.History : SaveTab.Settings;
        FinishSaveTabMotion();
        if (_saveTab == tab || _savesBusy) return;
        int generation = _saveTabGeneration;
        var previous = _saveTab;
        var (oldPage, source) = SaveTabParts(previous);
        bool animate = !_reduceMotion && !IsHighContrastPalette() && SavePageVisible;
        // Capture before clearing history or hiding details. The previous page
        // can then leave without keeping its buttons focusable under the new page.
        var frame = animate ? await _saveTabCapture.CaptureAsync(oldPage) : null;
        if (generation != _saveTabGeneration || _savesBusy || !SavePageVisible) return;
        var origin = oldPage.TransformToVisual(SaveTabOverlay).TransformPoint(default);
        double width = oldPage.ActualWidth, height = oldPage.ActualHeight;
        _saveTab = tab;
        SavesImportPanel.Visibility = Visibility.Collapsed;
        _detailsAnimation?.Stop();
        ClearSaveSelection();
        ApplySlotTabs();
        PaneScroller.ChangeView(null, 0, null, true);
        RefreshSaveHistory(_saveTab == SaveTab.History);
        if (!animate || _reduceMotion || IsHighContrastPalette()) return;
        var (page, target) = SaveTabParts(tab);
        var story = _saveTabMotion = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
        try
        {
            double distance = Math.Sign((int)tab - (int)previous) * 32;
            if (frame is not null)
            {
                PreviousSaveTab.Width = width;
                PreviousSaveTab.Height = height;
                PreviousSaveTab.Source = frame;
                var leave = new TranslateTransform { Y = origin.Y };
                PreviousSaveTab.RenderTransform = leave;
                AddAnimation(story, leave, "X", origin.X, origin.X - distance * .65, 0, 167, 0);
                AddAnimation(story, PreviousSaveTab, "Opacity", 1, 0, 0, 125, 0);
            }
            var enter = new TranslateTransform();
            page.RenderTransform = enter;
            AddAnimation(story, enter, "X", distance, 0, 0, 250, 0);
            AddAnimation(story, page, "Opacity", 0, 1, 0, 167, 0);
            if (source.ActualWidth > 0 && target.ActualWidth > 0)
            {
                var from = source.TransformToVisual(SaveTabOverlay).TransformPoint(default);
                var to = target.TransformToVisual(SaveTabOverlay).TransformPoint(default);
                var move = new CompositeTransform();
                MovingSaveMarker.RenderTransform = move;
                MovingSaveMarker.Width = target.ActualWidth;
                MovingSaveMarker.Visibility = Visibility.Visible;
                target.Opacity = 0;
                AddAnimation(story, move, "TranslateX", from.X, to.X, 0, 250, 0);
                AddAnimation(story, move, "TranslateY", from.Y, to.Y, 0, 250, 0);
                AddAnimation(story, move, "ScaleX", source.ActualWidth / target.ActualWidth, 1, 0, 250, 0);
            }
            story.Completed += (_, _) =>
            {
                if (ReferenceEquals(story, _saveTabMotion)) FinishSaveTabMotion();
            };
            story.Begin();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            FinishSaveTabMotion();
        }
    }

    private void ApplySlotTabs()
    {
        void SetTab(TextBlock label, Border underline, FrameworkElement page, SaveTab tab)
        {
            bool selected = tab == _saveTab;
            label.Foreground = selected ? _accentBrush : _textBrush;
            underline.Opacity = selected ? 1 : 0;
            page.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
        SetTab(SavesGameLabel, SavesGameUnderline, SavesGamePage, SaveTab.Game);
        SetTab(SavesHistoryLabel, SavesHistoryUnderline, SavesHistoryPage, SaveTab.History);
        SetTab(SavesSettingsLabel, SavesSettingsUnderline, SavesSettingsPage, SaveTab.Settings);
        NewSaveButton.Visibility = SavesImportToggle.Visibility =
            _saveTab == SaveTab.Game ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RevealSlotElement(FrameworkElement element)
    {
        _slotReveal?.Stop();
        if (_reduceMotion || IsHighContrastPalette()) return;
        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        _slotReveal = new Storyboard();
        AddAnimation(_slotReveal, element, "Opacity", 0, 1, 0, 167, 0);
        AddAnimation(_slotReveal, offset, "Y", 6, 0, 0, 167, 0);
        _slotReveal.Begin();
    }

    private void CloseDetails()
    {
        var selected = _selectedSaveView;
        if (selected is null) return;
        _detailsAnimation?.Stop();
        selected.Card.Focus(FocusState.Programmatic);
        if (_reduceMotion || IsHighContrastPalette())
        {
            ClearSaveSelection();
            return;
        }
        var hide = new Storyboard();
        AddAnimation(hide, SavesSelectionBar, "Opacity", 1, 0, 0, 83, 0);
        AddAnimation(hide, SaveDetailsMotion, "X", 0, 8, 0, 83, 0);
        hide.Completed += (_, _) =>
        {
            if (!ReferenceEquals(hide, _detailsAnimation)) return;
            hide.Stop();
            if (ReferenceEquals(selected, _selectedSaveView)) ClearSaveSelection();
        };
        _detailsAnimation = hide;
        hide.Begin();
    }

    private void OpenDetails(SaveSlotCardView view)
    {
        _detailsAnimation?.Stop();
        SelectSave(view);
        if (!_reduceMotion && !IsHighContrastPalette())
        {
            _detailsAnimation = new Storyboard();
            AddAnimation(_detailsAnimation, SavesSelectionBar, "Opacity", 0, 1, 0, 167, 0);
            AddAnimation(_detailsAnimation, SaveDetailsMotion, "X", 14, 0, 0, 167, 0);
            _detailsAnimation.Begin();
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SavePageVisible && ReferenceEquals(view, _selectedSaveView) && _saveTab == SaveTab.Game)
            {
                SavesSelectionBar.StartBringIntoView();
                SaveDetailsClose.Focus(FocusState.Programmatic);
            }
        });
    }

    private void ApplySaveRows(LauncherSettings settings, LauncherSaves.SlotList rows, bool[] occupied)
    {
        _detailsAnimation?.Stop();
        string previousDirectory = _selectedSaveDir;
        // Animate a first entry or root switch, but keep repeated reads of the same
        // root stable. Replaying every entrance after every scan is distracting.
        bool entering = !string.Equals(_currentSavesDir, rows.Current, StringComparison.OrdinalIgnoreCase);
        foreach (Panel panel in new Panel[] { SavesSlotsPanel, SavesAutoPanel, SavesOtherRows })
        {
            if (_reduceMotion || IsHighContrastPalette()) panel.ChildrenTransitions = null;
            else
            {
                var transitions = new TransitionCollection { new RepositionThemeTransition() };
                if (entering) transitions.Add(new EntranceThemeTransition { FromVerticalOffset = 6 });
                panel.ChildrenTransitions = transitions;
            }
        }
        _occupiedManualSlots = occupied;
        _currentSavesDir = rows.Current;
        _currentSavesDirExists = rows.Exists;
        _hasSaveRoots = rows.Current.Length > 0;
        _canBackup = rows.CanBackup;
        SavesSlotsPanel.Children.Clear();
        SavesAutoPanel.Children.Clear();
        SavesOtherRows.Children.Clear();
        _saveRowStops.Clear();
        _saveCards.Clear();

        // ReadSlotChoices always emits the resolved active root first. External roots are
        // visible for recovery/export, never targets for a change in this grid.
        bool Local(LauncherSaves.SlotChoice row) => string.Equals(row.RootDir, rows.Current, StringComparison.OrdinalIgnoreCase);
        var local = rows.Slots.Where(Local).ToList();
        var manual = local.Where(c => c.Slot.SlotNumber is >= 0 and < LauncherSaves.ManualSlotCount)
            .ToLookup(c => c.Slot.SlotNumber!.Value);
        var autos = local.Where(c => c.Slot.SlotNumber == LauncherSaves.ManualSlotCount).ToList();
        var other = rows.Slots.Where(c => !Local(c) || c.Slot.SlotNumber is null or < 0 or > LauncherSaves.ManualSlotCount);

        SavesDirInfoGrid.Visibility = _hasSaveRoots ? Visibility.Visible : Visibility.Collapsed;
        SavesStatusCard.Visibility = _hasSaveRoots ? Visibility.Collapsed : Visibility.Visible;
        SaveRevealActionButton.Visibility = _currentSavesDirExists ? Visibility.Visible : Visibility.Collapsed;
        SavesBackupButton.Visibility = SaveExportAllButton.Visibility = _canBackup ? Visibility.Visible : Visibility.Collapsed;
        SavesAutoPanel.Visibility = autos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var choice in autos)
            SavesAutoPanel.Children.Add(CreateProgressCard(choice, true, autos.Count > 1));

        bool blocked = false;
        _minimumSlots = local.Count == 0 ? 0 : 6;
        for (int i = 0; i < LauncherSaves.ManualSlotCount; i++)
        {
            var group = manual[i].ToArray();
            bool reserved = !occupied[i] && IsReservedSlot(i);
            if (group.Length > 0 || reserved) _minimumSlots = Math.Max(_minimumSlots, Math.Max(6, i + 1));
            if (group.Length == 0)
            {
                blocked |= occupied[i] && !CnfSaveView;
                SavesSlotsPanel.Children.Add(CreateEmptyCard(i, CnfSaveView || occupied[i], reserved));
            }
            else if (group.Length == 1)
                SavesSlotsPanel.Children.Add(CreateProgressCard(group[0], true, false));
            else
            {
                var duplicates = new StackPanel { Spacing = 4 };
                foreach (var choice in group)
                    duplicates.Children.Add(CreateProgressCard(choice, true, true));
                SavesSlotsPanel.Children.Add(duplicates);
            }
        }
        if (_minimumSlots >= 13) _minimumSlots = LauncherSaves.ManualSlotCount;
        SavesManualCount.Text = string.Format(CultureInfo.CurrentCulture, Loc("savesManualUsage", "已使用 {0} / {1}"),
            manual.Count, LauncherSaves.ManualSlotCount);
        SavesBlockedLabel.Text = SaveSlotWarning;
        SavesBlockedLabel.Visibility = blocked || CnfSaveView ? Visibility.Visible : Visibility.Collapsed;
        SavesEmptyCard.Visibility = _minimumSlots == 0 && !blocked ? Visibility.Visible : Visibility.Collapsed;
        SavesEmptyTitle.Text = Loc("savesNoProgress", "还没有游戏存档");
        SavesEmptyBody.Text = CnfSaveView ? SaveSlotWarning :
            Loc("savesNoProgressHint", "在游戏中保存进度后，存档会显示在这里。也可以直接导入已有存档。");
        if (CnfSaveView && local.Count == 0) SavesBlockedLabel.Visibility = Visibility.Collapsed;
        _saveFolderHint?.Cancel();
        SavesRepairButton.Visibility = Visibility.Collapsed;
        if (!CnfSaveView && local.Count == 0 && settings.Saves.Profile == 0 && settings.Saves.Dir.Length > 0)
            _ = CheckConfiguredFolderAsync(rows.Current, settings);

        foreach (var choice in other)
            SavesOtherRows.Children.Add(CreateProgressCard(choice, false, true));
        SavesOtherPanel.Visibility = SavesOtherRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var selected = _saveCards.FirstOrDefault(v =>
            string.Equals(previousDirectory, v.SlotDir, StringComparison.OrdinalIgnoreCase));
        if (selected is null) ClearSaveSelection();
        else SelectSave(selected);
        UpdateSavesDirSummary();
        LayoutSlotGrid();
    }

    private Button CreateEmptyCard(int number, bool blocked, bool reserved)
    {
        string badge = string.Format(Get("savesSlotManualBadgeFormat"), LauncherSaves.ManualSlotLabel(number));
        string status = blocked ? Loc("savesBlockedBadge", "暂不可用")
            : reserved ? Loc("savesReservedBadge", "已预留") : Get("savesSlotFree");
        var card = new Button
        {
            Style = (Style)Resources["SaveSlotCardStyle"],
            MinHeight = 116,
            IsEnabled = !blocked,
            BorderBrush = (Brush)Resources[reserved ? "RepositoryAccentBrush" : "RepositoryLineBrush"],
            Background = (Brush)Resources[reserved ? "RepositoryAccentSoftBrush" : "RepositoryCardBrush"],
        };
        var content = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 18, Glyph = blocked ? "\uE7BA" : reserved ? "\uE73E" : "\uE710",
            Foreground = (Brush)Resources[reserved ? "RepositoryOnAccentSoftBrush" : "RepositoryMutedBrush"]
        });
        content.Children.Add(new TextBlock
        {
            Text = $"{badge} · {status}", FontSize = 12, Foreground = (Brush)Resources[reserved ? "RepositoryOnAccentSoftBrush" : "RepositoryMutedBrush"],
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
        });
        card.Content = content;
        AutomationProperties.SetName(card, $"{badge} · {status}");
        AutomationProperties.SetAutomationId(card, $"SaveEmptySlot_{number}");
        LauncherCornerStyle.Sweep(card);
        if (!blocked)
        {
            EnableSaveDrop(card, number);
            card.Click += async (_, _) =>
            {
                if (SaveRowsCurrent && _saveRowStops.Contains(card)) await OpenEmptySlotAsync(number);
            };
            SetFocusBrushes(card, (Brush)Resources["RepositoryAccentBrush"], (Brush)Resources["RepositoryAccentSoftBrush"]);
            _saveRowStops.Add(card);
        }
        return card;
    }

    private Button CreateProgressCard(LauncherSaves.SlotChoice choice, bool local, bool showSource)
    {
        var slot = choice.Slot;
        var (title, badge) = SaveSlotLabels(slot);
        if (slot.IsAutosave) badge = Loc("savesAutoHeading", "自动存档");
        string meta = $"{slot.ModifiedLabel} · {slot.SizeLabel}";
        if (showSource || choice.Ambiguous) meta += $"\n{choice.Label} · {slot.Provider}/{slot.User}";
        if (choice.Ambiguous) meta += $"\n{Get("savesAmbiguousSlot")}";
        var card = new Button { Style = (Style)Resources["SaveSlotCardStyle"], MinHeight = slot.IsAutosave ? 96 : 116 };
        var stack = new StackPanel { Spacing = 6 };
        var heading = new Grid { ColumnSpacing = 8 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.Children.Add(new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15, Glyph = choice.IsActive ? "\uE73E" : slot.IsAutosave ? "\uE81C" : "\uE74E",
            Foreground = (Brush)Resources["RepositoryAccentBrush"]
        });
        var label = new TextBlock
        {
            Text = choice.IsActive ? $"{badge} · {Get("savesActiveAction")}" : badge ?? Get("savesSlotUnnamed"),
            FontSize = 12, Foreground = (Brush)Resources["RepositoryAccentBrush"], TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(label, 1);
        heading.Children.Add(label);
        stack.Children.Add(heading);
        var titleBlock = new TextBlock
        {
            Text = local ? SlotTitleWithNote(choice, title) : title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
        };
        var metaBlock = new TextBlock { Text = meta, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(titleBlock);
        stack.Children.Add(metaBlock);
        card.Content = stack;
        var view = new SaveSlotCardView
        {
            Choice = choice, RootDir = choice.RootDir, SlotId = slot.Id, SlotDir = slot.Dir, DisplayTitle = title,
            SlotBadgeText = badge, IsAutosave = slot.IsAutosave, IsActive = choice.IsActive, IsLocal = local,
            Card = card, TitleText = titleBlock, MetaText = metaBlock
        };
        ApplyCardVisualState(view, false);
        card.Click += (_, _) =>
        {
            if (SavePageVisible && !_savesBusy && !_readingSlots && SaveRowsCurrent && _saveCards.Contains(view))
                OpenDetails(view);
        };
        AutomationProperties.SetName(card, $"{label.Text} · {titleBlock.Text} · {meta}");
        AutomationProperties.SetAutomationId(card, $"SaveSlot_{slot.Id}" + (showSource ? $"_{_saveCards.Count}" : ""));
        LauncherCornerStyle.Sweep(card);
        _saveCards.Add(view);
        _saveRowStops.Add(card);
        return card;
    }

    private void SavesSection_SizeChanged(object sender, SizeChangedEventArgs args) =>
        ConfigureResponsiveSavesLayout(args.NewSize.Width);

    private void ConfigureResponsiveSavesLayout(double width)
    {
        if (width <= 0) return;
        bool compact = width < 840;
        SavesHeader.RowSpacing = compact ? 8 : 0;
        Grid.SetRow(SavesHeaderActions, compact ? 1 : 0);
        Grid.SetColumn(SavesHeaderActions, compact ? 0 : 1);
        Grid.SetColumnSpan(SavesHeaderActions, compact ? 2 : 1);
        Grid.SetColumnSpan(SavesHeaderTextPanel, compact ? 2 : 1);
        SavesHeaderActions.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SavesHeaderTextPanel.Orientation = width < 408 ? Orientation.Vertical : Orientation.Horizontal;
        SavesHeaderActions.Orientation = width < 364 ? Orientation.Vertical : Orientation.Horizontal;
        bool stackedCloud = width < 520;
        SavesCloudGrid.RowSpacing = stackedCloud ? 8 : 0;
        Grid.SetColumnSpan(SavesCloudText, stackedCloud ? 2 : 1);
        Grid.SetColumn(SavesCloudActions, stackedCloud ? 0 : 1);
        Grid.SetRow(SavesCloudActions, stackedCloud ? 1 : 0);
        Grid.SetColumnSpan(SavesCloudActions, stackedCloud ? 2 : 1);
        SavesCloudActions.HorizontalAlignment = stackedCloud ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SavesImportPanel.Orientation = width < 408 ? Orientation.Vertical : Orientation.Horizontal;
        SavesBackupActions.Orientation = width < 640 ? Orientation.Vertical : Orientation.Horizontal;

        bool narrow = width < 680;
        SaveProfileGrid.RowSpacing = narrow ? 8 : 0;
        Grid.SetColumnSpan(SaveProfiles, narrow ? 2 : 1);
        Grid.SetRow(SaveProfileActions, narrow ? 1 : 0);
        Grid.SetColumn(SaveProfileActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(SaveProfileActions, narrow ? 2 : 1);
        SaveProfileActions.Orientation = width < 440 ? Orientation.Vertical : Orientation.Horizontal;
        SavesDirStrip.RowSpacing = narrow ? 8 : 0;
        Grid.SetColumnSpan(SavesStatusCard, narrow ? 2 : 1);
        Grid.SetRow(SavesBrowseButton, narrow ? 1 : 0);
        Grid.SetColumn(SavesBrowseButton, narrow ? 0 : 1);
        Grid.SetColumnSpan(SavesBrowseButton, narrow ? 2 : 1);
        SavesBrowseButton.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumnSpan(SavesDirInfoGrid, narrow ? 2 : 1);

        bool side = width >= 810;
        SavesSelectionBar.Width = side ? 272 : double.NaN;
        SavesSelectionBar.Margin = side ? new Thickness(12, 0, 0, 0) : new Thickness(0, 0, 0, 12);
        Grid.SetColumn(SavesSelectionBar, side ? 1 : 0);
        Grid.SetRow(SavesGameContent, side ? 0 : 1);
        LayoutSlotGrid();
    }

    private void LayoutSlotGrid()
    {
        if (SavesSlotsPanel.Children.Count == 0) return;
        int count = _allSlots ? LauncherSaves.ManualSlotCount : _minimumSlots;
        double width = SavesSection.ActualWidth;
        if (width >= 810 && SavesSelectionBar.Visibility == Visibility.Visible) width -= 284;
        int columns = width >= 756 ? 3 : width >= 492 ? 2 : 1;
        int rows = (count + columns - 1) / columns;
        SavesManualHeader.Visibility = SavesSlotsPanel.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavesExpandButton.Visibility = _minimumSlots < LauncherSaves.ManualSlotCount ? Visibility.Visible : Visibility.Collapsed;
        SavesExpandButton.Content = _allSlots ? Loc("savesLessSlots", "收起空闲槽位") :
            string.Format(CultureInfo.CurrentCulture, Loc("savesMoreSlots", "查看全部 {0} 个槽位"), LauncherSaves.ManualSlotCount);
        if (SavesSlotsPanel.ColumnDefinitions.Count != columns || SavesSlotsPanel.RowDefinitions.Count != rows)
        {
            SavesSlotsPanel.ColumnDefinitions.Clear();
            SavesSlotsPanel.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++)
                SavesSlotsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows; i++)
                SavesSlotsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        for (int i = 0; i < SavesSlotsPanel.Children.Count; i++)
        {
            var card = (FrameworkElement)SavesSlotsPanel.Children[i];
            card.Visibility = i < count ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRow(card, i / columns);
            Grid.SetColumn(card, i % columns);
        }
    }
}
