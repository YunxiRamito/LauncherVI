using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class RepositoryManagePane
{
    internal bool TryReturnToRepositoryList()
    {
        if (!WantsKey(Windows.System.VirtualKey.Escape)) return false;
        FocusListOrDetail();
        BackRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }
}

public sealed partial class SettingsPane
{
    // Local to this window. Do not persist queries, paths, values or references to controls.
    private readonly List<(int Category, string? Title)> _recentSettings = [];
    private string _returnSettingQuery = "";
    private bool _returnToRecent, _showRecentSettings;
    private MenuFlyout? _preferenceMenu;
    internal event Action? PortPreferencesReset;

    private void RecordPreferenceVisit(int category, SettingSearchResult? result)
    {
        _returnSettingQuery = result is null ? "" : NavSearchBox.Text;
        _returnToRecent = _showRecentSettings && result is not null;
        _showRecentSettings = false;
        NavSearchBox.Text = "";
        RememberPreference(category, result?.Reveal is null ? null : result.Title);
    }

    // Record a directly visited field as well as search hits. Only accept static
    // labels associated with preference controls, never edit-box or selected values.
    private void PreferenceField_GotFocus(object sender, RoutedEventArgs args)
    {
        if (!IsOpenAndActive || !IsSettingsDetail || args.OriginalSource is not DependencyObject source) return;
        for (DependencyObject? node = source; node is not null && node != DetailPane; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not Control field || field is not (ToggleSwitch or ComboBox or NumberBox or Slider) ||
                field.FocusState is not (FocusState.Keyboard or FocusState.Pointer)) continue;
            string title = (AutomationProperties.GetLabeledBy(field) as TextBlock)?.Text ?? AutomationProperties.GetName(field);
            if (!string.IsNullOrWhiteSpace(title) && title.Length <= 128)
                RememberPreference(_selectedIndex, title);
            return;
        }
    }

    private void RememberPreference(int category, string? title)
    {
        var visit = (category, title);
        if (title is not null) _recentSettings.Remove((category, null));
        _recentSettings.Remove(visit);
        _recentSettings.Insert(0, visit);
        if (_recentSettings.Count > 6) _recentSettings.RemoveAt(6);
    }

    private void RestorePreferenceResults()
    {
        if (_returnSettingQuery.Length > 0)
        {
            NavSearchBox.Text = _returnSettingQuery;
            NavSearchBox.SelectAll();
        }
        else if (_returnToRecent)
            ShowRecentSettings();
        _returnSettingQuery = "";
        _returnToRecent = false;
    }

    private void ClearPreferenceNavigation()
    {
        _returnSettingQuery = "";
        _returnToRecent = _showRecentSettings = false;
        _preferenceMenu?.Hide();
    }

    private void NavSearchBox_GotFocus(object sender, RoutedEventArgs args)
    {
        if (NavSearchBox.FocusState is FocusState.Pointer or FocusState.Keyboard)
            ShowRecentSettings();
    }

    private void ShowRecentSettings()
    {
        if (!IsOpenAndActive || !IsSettingsOverview || _showRecentSettings ||
            _recentSettings.Count == 0 || NavSearchBox.Text.Length > 0) return;
        _showRecentSettings = true;
        ShowSettingResults("");
    }

    private void ClearSettingResults()
    {
        CancelPageTransition();
        ClearPreferenceNavigation();
        // Focus the persistent menu button before retiring the results. Focusing
        // the search field again would reopen recent visits on the next GotFocus.
        OverviewOptions.Focus(FocusState.Programmatic);
        NavSearchBox.Text = "";
        ShowSettingResults("");
    }

    private void LocalizePreferenceMenu()
    {
        ResultsHeading.Text = _text("settingsRecentVisits");
        AutomationProperties.SetName(DetailOptions, _text("more"));
        ToolTipService.SetToolTip(DetailOptions, _text("more"));
        SetOverviewOptionsLabel(_showRecentSettings || !string.IsNullOrWhiteSpace(NavSearchBox.Text));
    }

    private void SetOverviewOptionsLabel(bool recent)
    {
        string caption = _text(recent ? "close" : "more");
        if (AutomationProperties.GetName(OverviewOptions) == caption) return;
        OverviewOptionsIcon.Glyph = recent ? "\uE711" : "\uE712";
        AutomationProperties.SetName(OverviewOptions, caption);
        ToolTipService.SetToolTip(OverviewOptions, caption);
    }

    internal event Action? CommandPaletteRequested;

    private void PreferenceMenu_Click(object sender, RoutedEventArgs args)
    {
        if (!IsOpenAndActive || sender is not Button anchor || _preferenceMenu is not null) return;
        if (anchor == OverviewOptions && IsSettingsOverview && (_showRecentSettings || !string.IsNullOrWhiteSpace(NavSearchBox.Text)))
        {
            ClearSettingResults();
            return;
        }

        var menu = new MenuFlyout { AreOpenCloseAnimationsEnabled = !_reduceMotion };
        int page = _selectedIndex;
        Action? afterClose = null;
        void Add(string key, Action action, string? accelerator = null)
        {
            var item = new MenuFlyoutItem { Text = _text(key), RequestedTheme = ActualTheme };
            if (accelerator is not null) item.KeyboardAcceleratorTextOverride = accelerator;
            AutomationProperties.SetAutomationId(item, "SettingsMenu." + key);
            item.Click += (_, _) =>
            {
                if (IsOpenAndActive && _selectedIndex == page) afterClose = action;
            };
            menu.Items.Add(item);
        }
        if (IsSettingsOverview && CommandPaletteRequested is { } search)
            Add("commandPaletteTitle", search, "Ctrl+K");
        if (IsSettingsOverview && _recentSettings.Count > 0 && NavSearchBox.Text.Length == 0)
            Add("settingsRecentVisits", ShowRecentSettings);
        Add("settingsChangesTitle", () => _ = ReviewSettingsAsync(null));
        if (page >= 0 && ReviewablePages().Contains(_categories[page]))
            Add("settingsResetCategory", () => _ = ReviewSettingsAsync(_categories[page]));
        if (page < 0 || _categories[page] == GeneralButton)
            Add("settingsTransferTitle", OpenConfigurationTransfer);
        menu.Closed += (_, _) =>
        {
            if (_preferenceMenu != menu) return;
            _preferenceMenu = null;
            if (IsOpenAndActive && _selectedIndex == page) afterClose?.Invoke();
        };
        _preferenceMenu = menu;
        menu.ShowAt(anchor);
    }

    private Button[] ReviewablePages() =>
        [GeneralButton, PersonalizationButton, WidgetsButton, PrecompileButton, NotificationsButton, UpdatesButton];

    // General spans three files. Never imply an all-or-nothing operation across stores:
    // each preview and confirmation targets a single underlying write.
    private enum PreferenceArea { Main, Window, Tray }
    private sealed record PreferenceChange(string Title, string Current, string Default);
    private sealed record PreferenceReview(List<PreferenceChange> Changes, Func<bool> Reset);

    // A closed allowlist. Review uses the same descriptors as reset, with no reflection
    // over account, consent, game files, plugin permissions, paths or extension-specific data.
    private PreferenceReview ReviewPage(Button page, PreferenceArea area = PreferenceArea.Main)
    {
        List<PreferenceChange> changes = [];
        List<Action<LauncherSettings>> engineWrites = [];
        Func<bool>? afterSave = null;
        LauncherAppearanceSettings? nextAppearance = null;
        var settings = _access.Current;
        var appearance = _appearance;
        var defaults = LauncherAppearanceSettings.Defaults;
        string Toggle(bool value) => _text(value ? "preferenceOn" : "preferenceOff");

        void Add<T>(string title, T value, T original, Func<T, string> format, Action<LauncherSettings, T> write)
        {
            if (EqualityComparer<T>.Default.Equals(value, original)) return;
            changes.Add(new(title, format(value), format(original)));
            engineWrites.Add(target => write(target, original));
        }

        if (page == GeneralButton && area == PreferenceArea.Main)
        {
            var initial = new LaunchSettings();
            var launch = settings.Launch;
            Add(_text("settingsGameExitLabel"), launch.ExitAfterGame, initial.ExitAfterGame,
                exit => _text(exit ? "settingsGameExitQuit" : "settingsGameExitShow"),
                (target, value) => target.Launch.ExitAfterGame = value);
            Add(_text("memoryCleanupLabel"), launch.MemoryCleanup, initial.MemoryCleanup,
                mode => _text(MemoryCleanupKey(mode)), (target, mode) => target.Launch.MemoryCleanup = mode);
            Add(_text("consoleLogMode"), settings.Ui.LogMode, new UiSettings().LogMode, Toggle, (target, v) => target.Ui.LogMode = v);
            Add(_text("oneClickLaunchLabel"), launch.OneClickLaunch, initial.OneClickLaunch, Toggle, (target, v) => target.Launch.OneClickLaunch = v);
        }
        else if (page == GeneralButton && area == PreferenceArea.Window)
        {
            string Scale(LauncherAppearanceSettings a) => a.ScaleMode switch
            {
                AppearanceScaleMode.Custom => (a.UiScale ?? 100) + "%",
                AppearanceScaleMode.Adaptive => _text("appearanceAdaptive"),
                _ => _text("appearanceSystem")
            };
            string Ratio(AppearanceAspectRatio ratio) => ratio switch
            {
                AppearanceAspectRatio.Free => _text("appearanceWindowRatioFree"),
                AppearanceAspectRatio.Ratio16x10 => "16:10",
                _ => "16:9"
            };
            if (appearance.RememberWindowBounds != defaults.RememberWindowBounds)
                changes.Add(new(_text("settingsRememberWindowBounds"), Toggle(appearance.RememberWindowBounds), Toggle(defaults.RememberWindowBounds)));
            if (appearance.WindowRatio != defaults.WindowRatio)
                changes.Add(new(_text("appearanceWindowRatio"), Ratio(appearance.WindowRatio), Ratio(defaults.WindowRatio)));
            if (appearance.ScaleMode != defaults.ScaleMode)
                changes.Add(new(_text("appearanceScale"), Scale(appearance), Scale(defaults)));
            nextAppearance = appearance with
            {
                RememberWindowBounds = defaults.RememberWindowBounds,
                WindowRatio = defaults.WindowRatio,
                ScaleMode = defaults.ScaleMode,
                UiScale = appearance.ScaleMode == defaults.ScaleMode ? appearance.UiScale : defaults.UiScale
            };
        }
        else if (page == GeneralButton && area == PreferenceArea.Tray)
        {
            var close = LauncherTrayPreferences.CloseAction();
            if (close != LauncherCloseAction.Ask)
            {
                changes.Add(new(_text("settingsTrayCloseLabel"),
                    _text(close == LauncherCloseAction.Exit ? "settingsTrayCloseExit" : "settingsTrayCloseTray"),
                    _text("settingsTrayCloseAsk")));
                afterSave = () => LauncherTrayPreferences.SaveCloseAction(LauncherCloseAction.Ask);
            }
        }
        else if (page == PersonalizationButton)
        {
            string Theme(AppearanceTheme theme) => _text("appearance" + theme);
            static string Style(AppearanceWindowStyle style) => style == AppearanceWindowStyle.Windows11 ? "Windows 11" : "Windows 10";
            string Motion(AppearanceMotionEffects motion) => _text("appearanceMotion" + motion);
            if (appearance.Theme != defaults.Theme)
                changes.Add(new(_text("appearanceTheme"), Theme(appearance.Theme), Theme(defaults.Theme)));
            if (appearance.WindowStyle != defaults.WindowStyle)
                changes.Add(new(_text("appearanceWindowStyle"), Style(appearance.WindowStyle), Style(defaults.WindowStyle)));
            if (appearance.MotionEffects != defaults.MotionEffects)
                changes.Add(new(_text("appearanceMotionEffects"), Motion(appearance.MotionEffects), Motion(defaults.MotionEffects)));
            void AddPreset(string label, string current, string original)
            {
                if (current != original)
                    changes.Add(new(_text(label), MotionPresetLabel(current), MotionPresetLabel(original)));
            }
            AddPreset("themeIntroGroup", appearance.IntroMotion, defaults.IntroMotion);
            AddPreset("themeLoadingGroup", appearance.LoadingMotion, defaults.LoadingMotion);
            AddPreset("skinMotionPage", appearance.PageMotion, defaults.PageMotion);
            AddPreset("skinMotionDialog", appearance.DialogMotion, defaults.DialogMotion);
            AddPreset("skinMotionControl", appearance.ControlMotion, defaults.ControlMotion);
            if (appearance.SoundMode != defaults.SoundMode)
            {
                var soundName = (ThemeKeySoundComboBox.SelectedItem as ThemeSoundOption)?.Label
                    ?? _text(appearance.SoundMode == "off" ? "themeKeySoundOff" : "appearanceCustom");
                changes.Add(new(_text("skinSounds"), soundName, _text("skinFollowTheme")));
            }
            if (appearance.LoadingStatusBarScalePercent != defaults.LoadingStatusBarScalePercent)
                changes.Add(new(_text("themeStatusBarScale"), appearance.LoadingStatusBarScalePercent + "%",
                    defaults.LoadingStatusBarScalePercent + "%"));
            nextAppearance = appearance with
            {
                Theme = defaults.Theme, WindowStyle = defaults.WindowStyle, MotionEffects = defaults.MotionEffects,
                IntroMotion = defaults.IntroMotion, LoadingMotion = defaults.LoadingMotion,
                PageMotion = defaults.PageMotion, DialogMotion = defaults.DialogMotion, ControlMotion = defaults.ControlMotion,
                SoundMode = defaults.SoundMode, ResumeManualSound = false,
                LoadingStatusBarScalePercent = defaults.LoadingStatusBarScalePercent,
                UseLauncherIntro = defaults.UseLauncherIntro, UseGameLoadingScreen = defaults.UseGameLoadingScreen
            };
        }
        else if (page == WidgetsButton)
        {
            var widgets = LauncherWidgetSettingsStore.Load();
            var initial = new LauncherWidgetSettings();
            if (widgets.LockLayout != initial.LockLayout)
                changes.Add(new(_text("widgetsLockLayout"), Toggle(widgets.LockLayout), Toggle(initial.LockLayout)));
            if (widgets.EnablePlayability != initial.EnablePlayability)
                changes.Add(new(_text("widgetPlayabilityLabel"), Toggle(widgets.EnablePlayability), Toggle(initial.EnablePlayability)));
            if (widgets.EnableFps != initial.EnableFps)
                changes.Add(new(_text("widgetFpsLabel"), Toggle(widgets.EnableFps), Toggle(initial.EnableFps)));
            afterSave = () =>
            {
                if (!LauncherWidgetSettingsStore.Update(current =>
                {
                    current.LockLayout = initial.LockLayout;
                    current.EnablePlayability = initial.EnablePlayability;
                    current.EnableFps = initial.EnableFps;
                }, out _)) return false;
                _widgetsSettingsChanged.Publish(EventArgs.Empty);
                return true;
            };
        }
        else if (page == PrecompileButton)
        {
            var initial = new PrecompileSettings();
            var p = settings.Precompile;
            string Strategy(string id) => _text(id switch
            {
                "used" => "precompileModeUsed", "all" => "precompileModeAll", _ => "precompileModeAuto"
            });
            Add(_text("precompileOnLaunchLabel"), p.OnLaunch, initial.OnLaunch, Toggle, (target, v) => target.Precompile.OnLaunch = v);
            foreach (string repo in p.SkipOnLaunchRepos.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
                Add($"{_text("precompileSkipRepoLabel")} · {repo}", true, false, Toggle,
                    (target, v) => target.Precompile.SetSkipOnLaunch(repo, v));
            Add(_text("precompileJobsLabel"), p.Jobs, initial.Jobs, v => v.ToString(), (target, v) => target.Precompile.Jobs = v);
            Add(_text("precompileModeLabel"), p.Mode, initial.Mode, Strategy, (target, v) => target.Precompile.Mode = v);
        }
        else if (page == NotificationsButton)
        {
            var initial = new NotificationSettings();
            var p = settings.Notifications;
            foreach (var option in QuietOptions.Concat(SoundOptions).Prepend(MasterOption))
                Add(_text(option.Key), option.Read(p), option.Read(initial), Toggle, (target, v) => option.Write(target.Notifications, v));
            Add(_text(VolumeKey), p.Volume, initial.Volume, v => v + "%", (target, v) => target.Notifications.Volume = v);
            void Channel(string key, string title, bool fallback)
            {
                if (!p.Switches.TryGetValue(key, out bool value) || value == fallback) return;
                changes.Add(new(title, Toggle(value), Toggle(fallback)));
                engineWrites.Add(target => target.Notifications.Switches.TryRemove(key, out _));
            }
            var ai = AiReplyChannel;
            Channel(ai.Key, ai.Title, ai.DefaultOn);
            foreach (var (key, title, children) in NotificationGroups())
            {
                Channel(key, title, true);
                foreach (var entry in children) Channel(entry.Key, title + " / " + entry.Title, entry.DefaultOn);
            }
        }
        else if (page == UpdatesButton)
        {
            var initial = new UpdateSettings();
            var u = settings.Updates;
            Add(_text("portAutoApply"), u.AutoApply, initial.AutoApply, Toggle, (target, v) => target.Updates.AutoApply = v);
            Add(_text("portCheckInterval"), u.IntervalMinutes, initial.IntervalMinutes, n => n.ToString(), (target, v) => target.Updates.IntervalMinutes = v);
            Add(_text("portUpdateConcurrency"), u.MaxConcurrency, initial.MaxConcurrency, n => n.ToString(), (target, v) => target.Updates.MaxConcurrency = v);
            Add(_text("portAutoCheck"), u.AutoCheck, initial.AutoCheck, Toggle, (target, v) => target.Updates.AutoCheck = v);
            afterSave = () =>
            {
                _transfers.NotifyConcurrencyChanged();
                PortPreferencesReset?.Invoke();
                return true;
            };
        }

        return new(changes, () =>
        {
            if (page == UpdatesButton && _portUpdatesWorking) return false;
            if (changes.Count == 0) return false;
            if (nextAppearance is not null)
                return Commit(nextAppearance, reset: true);
            void Apply(LauncherSettings target)
            {
                foreach (var write in engineWrites) write(target);
            }
            if (engineWrites.Count > 0 && !_access.TryCommit(
                    draft => { Apply(draft); return true; }, (live, _) => Apply(live))) return false;
            return afterSave?.Invoke() ?? true;
        });
    }

    private async Task ReviewSettingsAsync(Button? page, PreferenceArea? selectedArea = null)
    {
        if (!IsOpenAndActive || XamlRoot is not { } root) return;
        int generation = _pageTransitionGeneration;
        bool Current() => IsOpenAndActive && XamlRoot == root && _pageTransitionGeneration == generation;
        var theme = _personalizationTheme;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(LauncherDialog.Text(_text("settingsChangesScope"), theme));
        Button[] pages = page is null ? ReviewablePages() : [page];
        PreferenceArea[] Areas(Button button) => selectedArea is { } selected ? [selected] : button == GeneralButton
            ? [PreferenceArea.Main, PreferenceArea.Window, PreferenceArea.Tray] : [PreferenceArea.Main];
        var groups = pages.SelectMany(button => Areas(button).Select(area =>
                (Page: button, Area: area, Changes: ReviewPage(button, area).Changes)))
            .Where(group => group.Changes.Count > 0).ToList();
        if (groups.Count == 0) panel.Children.Add(LauncherDialog.Text(_text("settingsChangesNone"), theme));

        bool canReset = page is not null && groups.Count == 1;
        Button? selectedPage = null;
        PreferenceArea? nextArea = null;
        ContentDialog? dialog = null;
        foreach (var group in groups)
        {
            var label = NavigationLabel(Array.IndexOf(_categories, group.Page));
            var heading = LauncherDialog.Text(label, theme, fontSize: 15);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            panel.Children.Add(heading);
            foreach (var change in group.Changes)
                panel.Children.Add(LauncherDialog.Text($"{change.Title}\n{change.Current}  →  {change.Default}", theme));
            if (canReset) continue;
            var button = new Button { Content = _text("settingsReviewReset"), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(button, label + ", " + group.Changes[0].Title + ", " + _text("settingsReviewReset"));
            AutomationProperties.SetAutomationId(button, "SettingsReview." + group.Page.Tag + (group.Area == PreferenceArea.Main ? "" : "." + group.Area));
            button.Click += (_, _) => { selectedPage = group.Page; nextArea = group.Area; dialog?.Hide(); };
            panel.Children.Add(button);
        }

        dialog = LauncherDialog.Create(root, theme, _text(page is null ? "settingsChangesTitle" : "settingsResetCategory"),
            panel, primaryButtonText: canReset ? _text("settingsResetConfirm") : null,
            closeButtonText: _text(canReset ? "cancel" : "close"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, "SettingsReviewDialog");
        var choice = await LauncherDialog.ShowSerializedAsync(dialog, "settings");
        if (!Current()) return;
        if (selectedPage is not null)
        {
            await ReviewSettingsAsync(selectedPage, nextArea);
            return;
        }
        if (!canReset || page is null || choice != ContentDialogResult.Primary) return;

        // Do not reset a field which appeared or changed while the preview was open.
        var fresh = ReviewPage(page, groups[0].Area);
        bool stale = !fresh.Changes.SequenceEqual(groups[0].Changes);
        bool applied = !stale && fresh.Reset();
        if (page == NotificationsButton)
        {
            RefreshNotifications();
            if (applied) NotificationClient?.Pump();
        }
        if (page == PrecompileButton && PrecompileControl.Visibility == Visibility.Visible) PrecompileControl.Refresh();
        if (page == WidgetsButton && WidgetsSettingsContent.Visibility == Visibility.Visible) RefreshWidgetsPage();
        if (page == GeneralButton || page == PersonalizationButton) UpdateAppearanceControls();
        InvalidateSettingIndex();
        if (!applied && Current())
            await LauncherDialog.ShowSerializedAsync(LauncherDialog.Create(root, theme, _text("settingsResetCategory"),
                LauncherDialog.Text(_text(stale ? "settingsReviewStale" : "settingsReviewFailed"), theme),
                closeButtonText: _text("close"), defaultButton: ContentDialogButton.Close), "settings");
    }
}
