using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private List<SettingSearchResult>? _settingIndex;
    private SettingSearchResult[] _settingHits = [];

    // One snapshot per search session. Reuse it between keystrokes and release the
    // row references on clear. Never refresh hidden pages just to build the index.
    private void InvalidateSettingIndex()
    {
        _settingIndex = null;
        if (!string.IsNullOrWhiteSpace(NavSearchBox?.Text)) ApplyNavSearchFilter();
    }

    private List<SettingSearchResult> BuildSettingIndex()
    {
        var index = new List<SettingSearchResult>();
        foreach (var entry in _overviewEntries)
        {
            var button = entry.Button;
            int category = Array.IndexOf(_categories, button);
            string page = NavigationLabel(category);
            string tag = (string)button.Tag;
            index.Add(new(category, page, page, entry.Description.Text, null,
                tag + " " + CategorySearchKeywords.GetValueOrDefault(tag)));

            void Add(string title, string description, Func<FrameworkElement?> locate, string keywords = "")
            {
                if (string.IsNullOrWhiteSpace(title)) return;
                index.Add(new(category, page, title.Trim(), description, () => RevealSetting(locate()), keywords));
            }

            if (button == NotificationsButton)
                IndexNotificationSettings((title, help, key) => Add(title, help, () => FindNotificationSetting(key)));
            else if (button == LaunchParamsButton)
                LaunchParamsControl.IndexLaunchSettings((title, help, key) =>
                    Add(title, help, () => LaunchParamsControl.FindLaunchSetting(key)));
            else
            {
                FrameworkElement? root = tag switch
                {
                    "general" => GeneralSettingsContent,
                    "account" => AccountContent,
                    "personalization" => PersonalizationContent,
                    "widgets" => WidgetsSettingsContent,
                    "gameDirectory" => GameDirectoryControl,
                    "connection" => ConnectionSettingsControl,
                    "precompile" => PrecompileControl,
                    "updates" => UpdatesPageContent,
                    "aiIntegration" => AiIntegrationControl,
                    "about" => AboutContent,
                    _ => null
                };
                if (root is not null) IndexSettingLabels(root, Add);
                if (button == PersonalizationButton)
                {
                    Add(_text("wallpaperSearchPlaceholder"), BackgroundSummaryLabel.Text, () => WallpaperSearchBox);
                    Add(_text("skinSourceLauncher"), BackgroundSummaryLabel.Text, () => LauncherSource);
                    Add(_text("skinSourceEngine"), BackgroundSummaryLabel.Text, () => EngineSource);
                    Add(_text("themePackInstall"), BackgroundSummaryLabel.Text, () => ThemePackInstallButton);
                    Add(_text("themePackRemove"), BackgroundSummaryLabel.Text, () => ThemePackRemoveButton);
                    if (ThemeLayoutButton.Visibility == Visibility.Visible)
                        Add(ThemeLayoutAction.Text, BackgroundSummaryLabel.Text, () => ThemeLayoutButton);
                    Add(_text("skinBrowseWorkshop"), BackgroundSummaryLabel.Text, () => ThemePackOpenWorkshopButton);
                    Add(_text("backgroundSourceCustom"), BackgroundSummaryLabel.Text, () => CustomSource);
                    foreach (var material in LauncherMaterials)
                    {
                        string key = material?.ToString() ?? "City";
                        index.Add(new SettingSearchResult(category, page, LauncherMaterialName(material),
                            _text("skinSourceLauncher"), () => _ = ShowAppearanceDialogAsync(
                                BackgroundSummaryButton, WallpaperContent, BackgroundSummaryLabel.Text,
                                BackgroundSource.Launcher, tileKey: key), _text("appearanceMaterial")));
                    }
                }
                if (button == GeneralButton)
                {
                    index.Add(new SettingSearchResult(category, page, _text("settingsTransferTitle"),
                        _text("settingsTransferDescription"), OpenConfigurationTransfer));
                    index.Add(new SettingSearchResult(category, page, _text("settingsChangesTitle"),
                        _text("settingsChangesScope"), () => _ = ReviewSettingsAsync(null)));
                    foreach (var box in _railPageCheckBoxes)
                        if (box.Content is string name)
                            Add(SettingsRailLabel.Text + " " + name, _text("settingsRailPages"),
                                () => SettingsRailToggle.IsOn ? box : SettingsRailToggle);
                    Add(AutomationProperties.GetName(UiScaleNumberBox), ScaleLabel.Text,
                        () => UiScaleNumberBox.IsEnabled ? UiScaleNumberBox : UiScaleModeComboBox);
                }
                if (button == WidgetsButton)
                    foreach (var toggle in _pluginWidgetToggles)
                    {
                        string name = AutomationProperties.GetName(toggle);
                        Add(name, PluginWidgetsHeading.Text, () => _pluginWidgetToggles.FirstOrDefault(
                            t => AutomationProperties.GetName(t) == name));
                    }
            }
        }
        return index;
    }

    // Logical children are available before a page is opened. Do not walk templates,
    // editable values, account lists, workshop items or dynamically loaded data.
    private static IEnumerable<FrameworkElement> SettingElements(FrameworkElement root)
    {
        yield return root;
        // The library contains local titles and thumbnails, not setting labels.
        if (root.Name is nameof(WallpaperGalleryScroller) or nameof(LauncherWallpaperTiles)) yield break;
        IEnumerable<FrameworkElement> children = root switch
        {
            Panel panel => panel.Children.OfType<FrameworkElement>(),
            UserControl { Content: FrameworkElement content } => [content],
            ScrollViewer { Content: FrameworkElement content } => [content],
            Border { Child: FrameworkElement child } => [child],
            Expander group => new[] { group.Header, group.Content }.OfType<FrameworkElement>(),
            Button { Content: FrameworkElement content } => [content],
            _ => []
        };
        foreach (var child in children)
            foreach (var item in SettingElements(child)) yield return item;
    }

    private void IndexSettingLabels(FrameworkElement root,
        Action<string, string, Func<FrameworkElement?>, string> add)
    {
        var named = SettingElements(root).Where(item => !string.IsNullOrEmpty(item.Name))
            .DistinctBy(item => item.Name).ToDictionary(item => item.Name);
        var controls = named.Values.OfType<Control>().Where(c => c is not UserControl and not ScrollViewer).ToArray();
        var labels = new Dictionary<TextBlock, Control>();
        var captions = new Dictionary<string, Control>(StringComparer.Ordinal);
        foreach (var control in controls)
        {
            if (AutomationProperties.GetLabeledBy(control) is TextBlock label) labels.TryAdd(label, control);
            if (AutomationProperties.GetName(control) is { Length: > 0 } title) captions.TryAdd(title, control);
        }
        string Help(string name) => (named.GetValueOrDefault(name) as TextBlock)?.Text ?? "";
        foreach (var (name, item) in named)
        {
            // Match the localized, declarative label to its field via the accessibility
            // relationship or the existing FooLabel / FooToggle naming convention.
            if (item is TextBlock label && name != "IgnoredTitle" &&
                (name.EndsWith("Label") || name.EndsWith("Title") || name.EndsWith("Heading")))
            {
                string stem = name[..^(name.EndsWith("Heading") ? 7 : 5)];
                var field = labels.GetValueOrDefault(label)
                    ?? controls.FirstOrDefault(c => c.Name.StartsWith(stem, StringComparison.Ordinal) &&
                        c.Name[stem.Length..] is "Toggle" or "ComboBox" or "Box" or "Selector" or "Slider" or "Button")
                    ?? captions.GetValueOrDefault(label.Text);
                string description = string.Join(" ", new[] { Help(stem + "Description"), Help(stem + "Hint"),
                    Help(stem + "Subtitle") }.Where(s => s.Length > 0));
                if (field == WallpaperAccentButton)
                {
                    if (_appearance.CanCustomizeBackgroundAccent)
                        add(label.Text, _text("backgroundSourceCustom"), () => WallpaperAccentButton,
                            string.Join(" ", _text("accentPickerPalette"), _text("accentPickerSample"), _text("accentPickerAutomatic")));
                    continue;
                }
                add(label.Text, description, () => (FrameworkElement?)field ?? label, OptionNames(field));
                continue;
            }
            // Header-only switches, radio choices and named command captions are
            // settings too. Exclude the transient expand/collapse captions.
            string? caption = item switch
            {
                ToggleSwitch toggle => toggle.Header as string,
                Expander group when group.Header is TextBlock header => header.Text,
                ComboBox combo => combo.Header as string,
                CheckBox check => check.Content as string,
                RadioButton radio => radio.Content as string,
                Button button when !name.EndsWith("Manage") && name != "NotesToggleButton" => button.Content as string,
                TextBlock text when name is "AccountActionText" or "StarScoutAdviceText" or "CheckButtonText"
                    or "PortCheckNowText" or "AboutLinkWebsiteText" or "AboutLinkChangelogText" => text.Text,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(caption)) add(caption, "", () => item, OptionNames(item));
        }
    }

    // Only fixed choice captions, never ComboBox.Text, SelectedValue or a custom model list.
    private static string OptionNames(FrameworkElement? field) =>
        field is ComboBox { IsEditable: false, ItemsSource: null } combo
            ? string.Join(" ", combo.Items.OfType<ComboBoxItem>().Select(option => option.Content).OfType<string>())
            : "";

    private void ShowSettingResults(string query)
    {
        if (SettingResults is null || CategoryScroll is null || ResultsHeading is null) return;
        if (query.Length > 0) _showRecentSettings = false;
        bool recent = IsSettingsOverview && _showRecentSettings && _recentSettings.Count > 0;
        bool searching = query.Length > 0 || recent;
        if (recent)
        {
            // Resolve against the current locale and plug-in registrations. No old handlers survive a rebuild.
            var index = _settingIndex ??= BuildSettingIndex();
            _settingHits = _recentSettings.Select(item => index.FirstOrDefault(hit =>
                    hit.Category == item.Category && hit.Title == item.Title && hit.Reveal is not null)
                ?? index.FirstOrDefault(hit => hit.Category == item.Category && hit.Reveal is null))
                .OfType<SettingSearchResult>().Distinct().ToArray();
            if (_settingHits.Length == 0) recent = searching = _showRecentSettings = false;
        }
        else
        {
            if (!searching) _settingIndex = null;
            _settingHits = searching ? SettingSearchResult.Find(_settingIndex ??= BuildSettingIndex(), query) : [];
        }
        CategoryScroll.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        ResultsHeading.Visibility = recent ? Visibility.Visible : Visibility.Collapsed;
        SetOverviewOptionsLabel(searching);
        SettingResults.ItemsSource = searching ? _settingHits : null;
        SettingResults.Visibility = _settingHits.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        NavSearchEmptyText.Visibility = searching && _settingHits.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_settingHits.Length != 0) SettingResults.ScrollIntoView(_settingHits[0]);
    }

    private void HandleSettingSearchKey(object? focused, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Tab)
        {
            args.Handled = true;
            bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveTab(focused, null, shift);
            return;
        }
        if (!ReferenceEquals(focused, NavSearchBox))
        {
            if (args.Key == VirtualKey.Up && focused is ListViewItem row && SettingResults.IndexFromContainer(row) == 0)
            {
                args.Handled = true;
                FocusControl(NavSearchBox);
            }
            return; // ListView owns arrows and activation.
        }
        if (args.Key is not (VirtualKey.Down or VirtualKey.Enter)) return;
        args.Handled = true;
        if (_settingHits.Length != 0)
        {
            if (args.Key == VirtualKey.Enter) OpenSettingResult(_settingHits[0]);
            else
            {
                SettingResults.ScrollIntoView(_settingHits[0]);
                SettingResults.UpdateLayout();
                FocusControl(SettingResults.ContainerFromIndex(0) as Control ?? SettingResults);
            }
        }
        else if (string.IsNullOrWhiteSpace(NavSearchBox.Text) && NavigationButtons().FirstOrDefault() is { } first)
        {
            if (args.Key == VirtualKey.Enter) OpenCategoryPage(Array.IndexOf(_categories, first), focusDetail: true);
            else FocusControl(first);
        }
    }

    private void SettingResults_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is SettingSearchResult result) OpenSettingResult(result);
    }

    private void OpenSettingResult(SettingSearchResult result)
    {
        OpenCategoryPage(result.Category, focusDetail: result.Reveal is null, search: result);
    }

    private void QueueSettingReveal(SettingSearchResult result)
    {
        if (result.Reveal is null) return;
        int generation = _pageTransitionGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isOpen || _isClosing || generation != _pageTransitionGeneration || result.Category != _selectedIndex) return;
            result.Reveal();
        });
    }

    private void RevealSetting(FrameworkElement? target)
    {
        if (target is null) return;
        if (_categories[_selectedIndex] == GameDirectoryButton) GameDirectoryControl.RevealSetting(target);
        if (_categories[_selectedIndex] == AiIntegrationButton)
            target = AiIntegrationControl.SearchTarget(target);
        if (_categories[_selectedIndex] == ConnectionButton)
            target = ConnectionSettingsControl.SearchTarget(target);
        if (_categories[_selectedIndex] == PersonalizationButton)
        {
            if (target == BackgroundSummaryLabel || target == BackgroundSummaryButton ||
                target == EngineSource || target == CustomSource || target == LauncherSource ||
                SettingElements(WallpaperContent).Contains(target))
            {
                var source = target == EngineSource || SettingElements(WallpaperSearchRow).Contains(target) ||
                    SettingElements(WallpaperWeToolbar).Contains(target) ? BackgroundSource.Engine :
                    target == CustomSource || target == WallpaperImportButton || target == WallpaperAccentButton ||
                    target == WallpaperAccentSampleButton || target == WallpaperAccentResetButton ? BackgroundSource.Custom :
                    target == LauncherSource || SettingElements(LauncherThemeOptions).Contains(target)
                        ? BackgroundSource.Launcher : ActiveBackgroundSource;
                _ = ShowAppearanceDialogAsync(BackgroundSummaryButton, WallpaperContent, BackgroundSummaryLabel.Text, source, target);
                return;
            }
            if (target == AnimationSummaryButton || target == AnimationSummaryLabel ||
                SettingElements(AnimationContent).Contains(target))
            {
                _ = ShowAppearanceDialogAsync(AnimationSummaryButton, AnimationContent, AnimationSummaryLabel.Text, target: target);
                return;
            }
        }
        // A closed expander can have detached content. Walk the same logical
        // children used by the index before asking the visual tree for focus.
        foreach (var group in SettingElements(DetailPane).OfType<Expander>())
            if (!group.IsExpanded && group.Content is FrameworkElement body && SettingElements(body).Contains(target))
            {
                group.IsExpanded = true;
                _ = RevealExpandedSettingAsync(group, target, _pageTransitionGeneration);
                return;
            }
        if (_categories[_selectedIndex] == AccountButton && _nickname is null && !IsWithin(target, StarScoutTelemetryCard))
            target = AccountActionButton;
        if (target == SettingsRailEditButton && !SettingsRailToggle.IsOn)
            target = SettingsRailToggle;
        if (IsWithin(target, SettingsRailPagesGrid) && !_settingsRailPagesExpanded)
        {
            _settingsRailPagesExpanded = true;
            UpdateSettingsRailEditUi();
        }
        if (IsWithin(target, PortUpdateOptionsCard) && PortUpdateOptionsCard.Visibility == Visibility.Collapsed)
        {
            PortUpdateOptionsCard.Visibility = Visibility.Visible;
            UpdatePortOptionsLabel();
        }
        DetailPane.UpdateLayout();
        // A login, custom API mode or enabled parent switch can be required. Reveal
        // the nearest visible group without ever changing the user's settings.
        for (var node = target; node is not null; node = node.Parent as FrameworkElement)
            if (node.Visibility == Visibility.Collapsed) target = node.Parent as FrameworkElement;
        while (target is not null && (target.Visibility != Visibility.Visible || target.ActualHeight <= 0))
            target = target.Parent as FrameworkElement;
        if (target is null) return;
        var control = target as Control ?? SettingElements(target).OfType<Control>()
            .Where(c => c.IsEnabled && c.IsTabStop && c.ActualHeight > 0)
            .OrderBy(c => c is Button).FirstOrDefault();
        if (control is { IsEnabled: true, IsTabStop: true }) control.Focus(FocusState.Keyboard);
        target.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .4, AnimationDesired = !_reduceMotion });
    }

    private async Task RevealExpandedSettingAsync(Expander group, FrameworkElement target, int generation)
    {
        // Expander clips its content until its opening transition completes.
        await Task.Delay(_reduceMotion ? 16 : 360);
        if (!_isOpen || _isClosing || !group.IsExpanded || generation != _pageTransitionGeneration ||
            !string.IsNullOrWhiteSpace(NavSearchBox.Text)) return;
        RevealSetting(target);
    }
}
