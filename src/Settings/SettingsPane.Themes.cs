using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

internal enum LauncherThemePreviewKind { LauncherIntro, GameLoading }

public sealed partial class SettingsPane
{
    private IReadOnlyList<LauncherThemePack> _themePacks = Array.Empty<LauncherThemePack>();
    private IReadOnlyList<LauncherThemePackIncompatibility> _incompatibleThemes = [];
    private Storyboard? _themePackStatusStoryboard;
    private MenuFlyout? _themeRemovalMenu;
    private bool _themeControlsReady;
    private (string? Id, bool External)? _lastThemeSelection;
    private string? _activeSkinId;
    private bool _skinMotionAllowed;

    // The host includes recovery, contrast, power and system animation settings.
    // Receive its decision before ApplyAppearance, without persisting those temporary limits.
    internal void SetSkinAvailability(string? activeId, bool motionAllowed)
    {
        if (_activeSkinId == activeId && _skinMotionAllowed == motionAllowed) return;
        _activeSkinId = activeId;
        _skinMotionAllowed = motionAllowed;
        _lastThemeSelection = null;
    }

    internal event EventHandler? ThemePackInstallRequested;
    internal event Action<LauncherThemePreviewKind>? ThemePreviewRequested;
    internal event Action? LayoutEditRequested;
    internal event Action<string>? ThemePackUninstallRequested;
    internal Func<string[], Task>? RemoveThemesAsync { set => WorkshopControl.RemoveThemesAsync = value; }

    /// <summary>在线主题包安装完成，主窗口据此重新读取已安装目录。</summary>
    internal IModuleNotifications<EventArgs> ThemePackStoreInstalled => WorkshopControl.ThemePackInstalled;

    private static bool CanApplyTheme(LauncherThemePack pack) =>
        pack.Skin is not null || LauncherThemeSupport.IsSupported;

    // Selecting a wallpaper suspends the skin, without forgetting the selected pack.
    private LauncherThemePack? RememberedTheme =>
        _themePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId && CanApplyTheme(theme));

    internal LauncherThemePack? SelectedThemePack =>
        ActiveBackgroundSource == BackgroundSource.Launcher && _activeSkinId == _appearance.ActiveThemePackId
            ? RememberedTheme : null;

    /// <summary>把主题 store 交给创意工坊控件（在线主题包统一由创意工坊管理）。</summary>
    internal void InitializeThemeStore(LauncherThemePackStore? store, CancellationToken lifetime)
    {
        ThemePackInstallButton.IsEnabled = false;
        WorkshopControl.InitializeThemeStore(store, lifetime);
    }

    internal bool IsThemeBusy(string id) => WorkshopControl.ThemeBusy(id);
    internal void ForgetThemeInstall(string id) => WorkshopControl.ForgetThemeInstall(id);

    private void ThemePackOpenWorkshopButton_Click(object sender, RoutedEventArgs args)
    {
        AfterPersonalizationDialog(() => OpenWorkshopCategoryFiltered("theme"));
    }

    internal void ThemeStoreSetActiveRequested(string id)
    {
        if (_themePacks.FirstOrDefault(theme => theme.Id == id && CanApplyTheme(theme)) is { } pack)
            ApplySelectedTheme(pack);
    }

    internal void SetThemePacks(IReadOnlyList<LauncherThemePack> themePacks,
        IReadOnlyList<LauncherThemePackIncompatibility> incompatible, bool storeUnavailable)
    {
        _themePacks = themePacks;
        _incompatibleThemes = incompatible;
        ThemePackInstallButton.IsEnabled = !storeUnavailable;
        WorkshopControl.SetInstalledThemePacks(_themePacks, incompatible, storeUnavailable);
        UpdateThemePackControls();
    }

    internal void SetThemePackStatus(string message, bool error = false)
    {
        _themePackStatusStoryboard?.Stop();
        _themePackStatusStoryboard = null;
        ThemePackStatus.Text = message;
        WorkshopControl.SetThemeManagementStatus(message, error);
        // Removal and installation can finish after the popup has closed.
        // Keep the active pack visible and report the result on the same row.
        if (_isOpen && _personalizationDialog is null && PersonalizationScrollViewer.Visibility == Visibility.Visible)
        {
            UpdateBackgroundSection();
            if (!string.IsNullOrWhiteSpace(message))
            {
                BackgroundSummaryText.Text += "\n" + message;
                AutomationProperties.SetItemStatus(BackgroundSummaryButton, message);
            }
        }
        if (error && !_highContrast)
        {
            var criticalColor = ActualTheme == ElementTheme.Dark
                ? Color.FromArgb(255, 0xFF, 0x99, 0xA4)
                : Color.FromArgb(255, 0xC4, 0x2B, 0x1C);
            ThemePackStatus.Foreground = Brush(criticalColor);
        }
        else
            ThemePackStatus.Foreground = (Brush)Resources["AccentStrongBrush"];
        ThemePackStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        if (_reduceMotion || !_isOpen)
        {
            ThemePackStatus.Opacity = 1;
            return;
        }

        ThemePackStatus.Opacity = 0;
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, ThemePackStatus);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        _themePackStatusStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_themePackStatusStoryboard, storyboard))
                return;
            ThemePackStatus.Opacity = 1;
            _themePackStatusStoryboard = null;
            storyboard.Stop();
        };
        storyboard.Begin();
    }

    private void ApplyThemePackLabels()
    {
        static void LabelAction(Button button, string title)
        {
            AutomationProperties.SetName(button, title);
            ToolTipService.SetToolTip(button, title);
        }

        LabelAction(ThemePackInstallButton, _text("themePackInstall"));
        LabelAction(ThemePackRemoveButton, _text("themePackRemove"));
        ThemeWorkshopAction.Text = _text("skinBrowseWorkshop");
        AutomationProperties.SetName(ThemePackOpenWorkshopButton, ThemeWorkshopAction.Text);
        AutomationProperties.SetName(ActiveThemePackComboBox, _text("skinSourceLauncher"));
        ThemeKeySoundLabel.Text = _text("skinSounds");
        AutomationProperties.SetLabeledBy(ThemeKeySoundComboBox, ThemeKeySoundLabel);
        ApplyMotionLabels();
        UpdateThemePackControls();
    }

    private void UpdateSkinLocks(LauncherThemePack? theme)
    {
        // Only the displayed value follows a skin lock. Never commit a synthetic selection.
        bool ready = _appearanceReady;
        _appearanceReady = false;
        try
        {
            var appearance = theme?.Skin?.Appearance;
            bool fixedMode = appearance?.Mode is "light" or "dark";
            bool fixedStyle = appearance?.WindowStyle is "windows10" or "windows11" or "custom";
            string reason = fixedMode || fixedStyle
                ? string.Format(_text("skinLockedByTheme"), theme?.DisplayName) : string.Empty;
            ThemeComboBox.IsEnabled = !fixedMode;
            ThemeComboBox.SelectedIndex = appearance?.Mode switch
            {
                "light" => 0, "dark" => 1,
                _ => _appearance.Theme switch { AppearanceTheme.Light => 0, AppearanceTheme.Dark => 1, _ => 2 }
            };
            ThemeLockHint.Text = fixedMode ? reason : string.Empty;
            ThemeLockHint.Visibility = fixedMode ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(ThemeComboBox, ThemeLockHint.Text);

            WindowStyleComboBox.IsEnabled = !fixedStyle;
            WindowStyleComboBox.PlaceholderText = appearance?.WindowStyle == "custom"
                ? string.Format(_text("skinRadius"), appearance.CornerRadius ?? 0) : string.Empty;
            WindowStyleComboBox.SelectedIndex = appearance?.WindowStyle switch
            {
                "windows10" => 0, "windows11" => 1, "custom" => -1,
                _ => _appearance.WindowStyle == AppearanceWindowStyle.Windows10 ? 0 : 1
            };
            WindowStyleLockHint.Text = fixedStyle ? reason : string.Empty;
            WindowStyleLockHint.Visibility = fixedStyle ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(WindowStyleComboBox, WindowStyleLockHint.Text);
        }
        finally { _appearanceReady = ready; }
    }

    private void UpdateSoundOptions(LauncherThemePack? theme)
    {
        var sounds = new List<ThemeSoundOption>
        {
            new(default, _text("skinFollowTheme"), "theme"),
            new(default, _text("themeKeySoundOff"), "off")
        };
        var pinned = _appearance.KeySound.Pin(_themePacks, theme);
        foreach (var group in LauncherThemeDefaults.SoundOptions(_themePacks, pinned).GroupBy(item => item.Sound.ProfileId))
        {
            bool showSource = group.Count() > 1;
            foreach (var (pack, sound) in group)
            {
                string label = sound.ProfileId == "skin" ? pack.DisplayName : SoundProfileLabel(sound.ProfileLabel, sound.ProfileId);
                if (showSource && sound.ProfileId != "skin")
                    label = string.Format(_text("skinNamedOption"), label, pack.DisplayName);
                sounds.Add(new ThemeSoundOption(ThemeSoundSelection.From(pack, sound.ProfileId), label));
            }
        }

        string selected = _appearance.SoundMode == "manual"
            ? string.IsNullOrEmpty(pinned.ProfileId) ? "off" : pinned.Key
            : _appearance.SoundMode;
        if (sounds.All(option => option.Id != selected))
            sounds.Add(new ThemeSoundOption(pinned, string.Format(_text("themeKeySoundUnavailableFormat"),
                pinned.ProfileId == "skin" ? pinned.PackId : pinned.ProfileId)));
        SyncComboBoxOptions(ThemeKeySoundComboBox, sounds, selected);
        ThemeSoundDescription.Text = _appearance.SoundMode == "theme" && !(theme?.ButtonSounds.Count > 0)
            ? _text(LauncherThemeDefaults.HasBuiltInSounds() ? "soundProfileGtaVi" : "skinNoSounds")
            : _text("skinSoundsHint");
        AutomationProperties.SetHelpText(ThemeKeySoundComboBox, ThemeSoundDescription.Text);
    }

    private void UpdateThemePackControls()
    {
        if (ActiveThemePackComboBox is null)
            return;

        _themeControlsReady = false;
        try
        {
            var selectedTheme = SelectedThemePack;
            UpdateSkinLocks(selectedTheme);
            var options = new List<ThemePackOption> { new(string.Empty, _text("styleDefault")) };
            options.AddRange(_themePacks.Where(CanApplyTheme).Select(theme => new ThemePackOption(theme.Id, theme.DisplayName)));
            var remembered = selectedTheme ?? RememberedTheme;
            SyncComboBoxOptions(ActiveThemePackComboBox, options, remembered?.Id ?? string.Empty);
            ThemePackRemoveButton.IsEnabled = remembered is not null || _incompatibleThemes.Count > 0 ||
                _themePacks.Any(pack => !CanApplyTheme(pack));
            bool offerLayout = _appearance.HasWallpaper || selectedTheme is not null;
            ThemeLayoutButton.Visibility = offerLayout ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(ThemePackOpenWorkshopButton, offerLayout ? 1 : 2);
            ThemeLayoutAction.Text = _text(_appearance.HasWallpaper ? "skinRestoreTheme" : "skinEditLayout");
            AutomationProperties.SetName(ThemeLayoutButton, ThemeLayoutAction.Text);
            UpdateBackgroundSection();
            UpdateSoundOptions(selectedTheme);
            UpdateMotionOptions(selectedTheme);
            WorkshopControl.SetActiveThemeId(selectedTheme?.Id);
            _lastThemeSelection = (_appearance.ActiveThemePackId, _appearance.HasWallpaper);
        }
        finally
        {
            _themeControlsReady = true;
        }
    }

    private void ActiveThemePackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || ActiveThemePackComboBox.SelectedValue is not string id)
            return;
        if (id.Length == 0) ApplySelectedTheme(null);
        else ThemeStoreSetActiveRequested(id);
    }

    internal void ApplyWelcomeTheme(string id, bool useSounds)
    {
        if (_themePacks.FirstOrDefault(pack => pack.Id == id && CanApplyTheme(pack)) is { } theme)
            ApplySelectedTheme(theme, useSounds);
    }

    private void ApplySelectedTheme(LauncherThemePack? theme, bool? welcomeSounds = null)
    {
        // Pin legacy profile-only selections before switching their provider. Only the
        // first-run prompt offers to turn sound off. Normal theme switches keep all overrides.
        var settings = _appearance.WithKeySound(_appearance.KeySound.Pin(_themePacks, SelectedThemePack));
        ThemePackStatus.Text = string.Empty;
        ThemePackStatus.Visibility = Visibility.Collapsed;
        WallpaperImportGeneration++;
        Commit(settings with
        {
            ActiveThemePackId = theme?.Id,
            WallpaperMode = settings.HasWallpaper ? "none" : settings.WallpaperMode,
            WallpaperSource = null, WallpaperKind = null, WallpaperTitle = null,
            UseThemeColorOverride = false,
            SoundMode = welcomeSounds == false && settings.SoundMode == "theme" ? "off" : settings.SoundMode
        });
        UpdateThemePackControls();
    }

    private void ThemeLayoutButton_Click(object sender, RoutedEventArgs args)
    {
        if (_appearance.HasWallpaper)
            ApplySelectedTheme(RememberedTheme);
        else if (SelectedThemePack is { } selected)
            AfterPersonalizationDialog(() =>
            {
                if (SelectedThemePack?.Id == selected.Id) LayoutEditRequested?.Invoke();
            });
    }

    private void ThemeKeySoundComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || ThemeKeySoundComboBox.SelectedItem is not ThemeSoundOption option)
            return;
        var settings = option.Mode == "manual" ? _appearance.WithKeySound(option.Selection) : _appearance;
        Commit(option.Mode == "off" ? settings.WithSoundEnabled(false)
            : settings with { SoundMode = option.Mode, ResumeManualSound = false });
    }

    private void ThemeStatusBarScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        int scale = Math.Clamp((int)Math.Round(args.NewValue / 5d, MidpointRounding.AwayFromZero) * 5, 75, 140);
        ThemeStatusBarScaleValue.Text = string.Format(_text("themeStatusBarScaleFormat"), scale);
        if (!_themeControlsReady || !ThemeStatusBarScaleSlider.IsEnabled || _appearance.LoadingStatusBarScalePercent == scale)
            return;
        Commit(_appearance with { LoadingStatusBarScalePercent = scale });
    }

    private void ThemePackInstallButton_Click(object sender, RoutedEventArgs args)
    {
        if (ThemePackInstallButton.IsEnabled) ThemePackInstallRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ThemePackPreviewIntroButton_Click(object sender, RoutedEventArgs args)
    {
        if (ThemePackPreviewIntroButton.IsEnabled)
            RequestThemePreview(LauncherThemePreviewKind.LauncherIntro);
    }

    private void ThemePackPreviewLoadingButton_Click(object sender, RoutedEventArgs args)
    {
        if (ThemePackPreviewLoadingButton.IsEnabled)
            RequestThemePreview(LauncherThemePreviewKind.GameLoading);
    }

    private void RequestThemePreview(LauncherThemePreviewKind kind)
    {
        if (SelectedThemePack is not { } selected) return;
        if (_highContrast)
        {
            SetThemePackStatus(_text("themePlaybackContrast"));
            return;
        }
        AfterPersonalizationDialog(() =>
        {
            if (SelectedThemePack?.Id == selected.Id)
                ThemePreviewRequested?.Invoke(kind);
        });
    }

    private void RequestThemeRemoval(string id)
    {
        if (_themePacks.Any(pack => pack.Id == id) || _incompatibleThemes.Any(pack => pack.Id == id))
            ThemePackUninstallRequested?.Invoke(id);
    }

    private void ThemePackRemoveButton_Click(object sender, RoutedEventArgs args)
    {
        if (_themeRemovalMenu is not null) return;
        // Keep deletion deliberate, without opening another modal over the theme picker.
        // A legacy media pack can be removed even if it cannot run on this machine.
        var menu = new MenuFlyout { AreOpenCloseAnimationsEnabled = !_reduceMotion };
        var selected = RememberedTheme;
        void AddRemoval(string id, string displayName)
        {
            var installed = _themePacks.FirstOrDefault(pack => pack.Id == id);
            var blocked = _incompatibleThemes.FirstOrDefault(pack => pack.Id == id);
            var item = new MenuFlyoutItem
            {
                Text = string.Format(_text("skinNamedOption"), _text("workshopUninstall"), displayName),
                RequestedTheme = ActualTheme
            };
            AutomationProperties.SetAutomationId(item, "ThemePackRemove_" + id);
            item.Click += (_, _) =>
            {
                menu.Hide();
                if (IsLoaded && BackgroundDialogOpen && _backgroundSource == BackgroundSource.Launcher &&
                    ReferenceEquals(installed, _themePacks.FirstOrDefault(pack => pack.Id == id)) &&
                    ReferenceEquals(blocked, _incompatibleThemes.FirstOrDefault(pack => pack.Id == id)))
                    RequestThemeRemoval(id);
            };
            menu.Items.Add(item);
        }
        foreach (var pack in _themePacks)
            if (pack == selected || !CanApplyTheme(pack)) AddRemoval(pack.Id, pack.DisplayName);
        foreach (var blocked in _incompatibleThemes)
            AddRemoval(blocked.Id, blocked.UnsupportedFormat ? blocked.DisplayName + " · " + _text("themePackInstallUnsupported")
                : string.Format(_text("skinIncompatibleInstalled"), blocked.DisplayName, blocked.MinLauncherVersion));
        if (menu.Items.Count == 0) return;
        menu.Opened += (_, _) =>
        {
            if (XamlRoot is { } root)
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                    LauncherCornerStyle.Sweep(popup.Child);
        };
        menu.Closed += (_, _) => _themeRemovalMenu = null;
        menu.ShowAt(ThemePackRemoveButton);
        _themeRemovalMenu = menu;
    }

    private string SoundProfileLabel(string label, string id) => id switch
    {
        "gta-iv" => _text("soundProfileGtaIv"),
        "gta-v" => _text("soundProfileGtaV"),
        "gta-vi" => _text("soundProfileGtaVi"),
        "vi-extracted" => _text("soundProfileViExtracted"),
        _ => label
    };

    private sealed record ThemePackOption(string Id, string Label);
    private sealed record ThemeSoundOption(ThemeSoundSelection Selection, string Label, string Mode = "manual")
    {
        public string Id => Mode == "manual" ? Selection.Key : Mode;
    }
}
