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
    private Storyboard? _themePackStatusStoryboard;
    private MenuFlyout? _themeRemovalMenu;
    private bool _themeControlsReady;

    internal event EventHandler? ThemePackInstallRequested;
    internal event Action<LauncherThemePreviewKind>? ThemePreviewRequested;
    internal event Action<string>? ThemePackUninstallRequested;

    /// <summary>在线主题包安装完成，主窗口据此重新读取已安装目录。</summary>
    internal event EventHandler? ThemePackStoreInstalled;

    internal LauncherThemePack? SelectedThemePack =>
        LauncherThemeSupport.IsSupported
            ? _themePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId)
            : null;

    /// <summary>把主题 store 交给创意工坊控件（在线主题包统一由创意工坊管理）。</summary>
    internal void InitializeThemeStore(LauncherThemePackStore? store, CancellationToken lifetime)
    {
        WorkshopControl.InitializeThemeStore(store, lifetime);
    }

    private void ThemePackOpenWorkshopButton_Click(object sender, RoutedEventArgs args)
    {
        if (LauncherThemeSupport.IsSupported)
            OpenWorkshopCategoryFiltered("theme");
    }

    internal void ThemeStoreSetActiveRequested(string id)
    {
        if (!_themeControlsReady || !LauncherThemeSupport.IsSupported || string.IsNullOrEmpty(id))
            return;
        if (!_themePacks.Any(theme => theme.Id == id))
            return;
        // 与下拉框走同一条路径：SelectionChanged 会把 ActiveThemePackId 提交出去。
        ActiveThemePackComboBox.SelectedValue = id;
    }

    internal void SetThemePacks(IReadOnlyList<LauncherThemePack> themePacks)
    {
        _themePacks = themePacks ?? Array.Empty<LauncherThemePack>();
        UpdateThemePackControls();
    }

    internal void SetThemePackStatus(string message, bool error = false)
    {
        _themePackStatusStoryboard?.Stop();
        _themePackStatusStoryboard = null;
        ThemePackStatus.Tag = null;
        ThemePackStatus.Text = message;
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
        ThemePacksHeading.Text = _text("themePacksHeading");
        ThemePackLabel.Text = _text("themePackLabel");
        ThemeGroupsLabel.Text = _text("themeGroupsLabel");
        ThemeIntroLabel.Text = _text("themeIntroGroup");
        ThemeColorOverrideLabel.Text = _text("themeColorOverrideGroup");
        ThemeLoadingLabel.Text = _text("themeLoadingGroup");
        AutomationProperties.SetLabeledBy(ThemeIntroToggle, ThemeIntroLabel);
        AutomationProperties.SetLabeledBy(ThemeColorOverrideToggle, ThemeColorOverrideLabel);
        AutomationProperties.SetLabeledBy(ThemeLoadingToggle, ThemeLoadingLabel);
        ThemePackInstallButton.Content = _text("themePackInstall");
        ThemePackPreviewIntroButton.Content = _text("themePackPreviewLauncher");
        ThemePackPreviewLoadingButton.Content = _text("themePackPreviewGame");
        ThemeKeySoundLabel.Text = _text("themeKeySound");
        ThemeSoundDescription.Text = _text("themeSoundDescription");
        ThemeStatusBarScaleLabel.Text = _text("themeStatusBarScale");
        AutomationProperties.SetLabeledBy(ActiveThemePackComboBox, ThemePackLabel);
        AutomationProperties.SetLabeledBy(ThemeKeySoundComboBox, ThemeKeySoundLabel);
        AutomationProperties.SetLabeledBy(ThemeStatusBarScaleSlider, ThemeStatusBarScaleLabel);
        AutomationProperties.SetName(ThemePackColorSwatch, _text("themePackLabel"));
        UpdateThemePackControls();
    }

    private void UpdateThemePackControls()
    {
        if (ActiveThemePackComboBox is null)
            return;

        _themeControlsReady = false;
        try
        {
            bool supported = LauncherThemeSupport.IsSupported;
            var selectedTheme = SelectedThemePack;
            ThemePacksDescription.Text = _text(supported ? "themePacksDescription" : "themeWebViewUnavailable");
            AutomationProperties.SetHelpText(ActiveThemePackComboBox, ThemePacksDescription.Text);
            ActiveThemePackComboBox.IsEnabled = supported;
            ThemePackInstallButton.IsEnabled = supported;
            ThemePackOpenWorkshopButton.IsEnabled = supported;
            var options = new List<ThemePackOption> { new(string.Empty, _text("themePackNone")) };
            options.AddRange(_themePacks.Select(theme => new ThemePackOption(theme.Id, theme.DisplayName)));
            SyncComboBoxOptions(ActiveThemePackComboBox, options, selectedTheme?.Id ?? string.Empty);

            ThemeIntroToggle.IsEnabled = selectedTheme is not null && (selectedTheme.LauncherIntroFrames.Count > 0 || selectedTheme.LauncherIntroVideo is not null || selectedTheme.SupportsLayeredScenePlayback);
            ThemeIntroToggle.IsOn = selectedTheme is not null && _appearance.UseLauncherIntro;
            ThemeColorOverrideToggle.IsEnabled = selectedTheme?.DanmakuAccent is not null;
            ThemeColorOverrideToggle.IsOn = selectedTheme?.DanmakuAccent is not null && _appearance.UseThemeColorOverride;
            ThemeLoadingToggle.IsEnabled = supported && selectedTheme is not null;
            ThemeLoadingToggle.IsOn = selectedTheme is not null && _appearance.UseGameLoadingScreen;
            if (selectedTheme is not null && selectedTheme.DanmakuAccent is { } accent && LauncherPalette.TryParseColor(accent, out var color))
            {
                ThemePackColorSwatch.Fill = Brush(color);
                ThemePackColorSwatch.Visibility = Visibility.Visible;
                ThemePackColorValue.Text = string.Format(_launcherText?.Language == "en" ? System.Globalization.CultureInfo.GetCultureInfo("en-US") :
                    _launcherText?.Language == "ja" ? System.Globalization.CultureInfo.GetCultureInfo("ja-JP") : System.Globalization.CultureInfo.CurrentCulture,
                    _text("themePackColorFormat"), ThemePackColorLabel(selectedTheme.DanmakuColorId, selectedTheme.GameVariant), accent.ToUpperInvariant());
                ThemePackColorValue.Visibility = Visibility.Visible;
            }
            else
            {
                ThemePackColorSwatch.Visibility = Visibility.Collapsed;
                ThemePackColorValue.Text = _text("themePackColorNone");
                ThemePackColorValue.Visibility = selectedTheme is null ? Visibility.Collapsed : Visibility.Visible;
            }

            var sounds = new List<ThemeSoundOption> { new(default, _text("themeKeySoundOff")) };
            var selectedSound = _appearance.KeySound.Pin(_themePacks, selectedTheme);
            var profiles = LauncherThemeDefaults.SoundOptions(_themePacks, selectedSound);
            foreach (var group in profiles.GroupBy(item => item.Sound.ProfileId))
            {
                bool showSource = group.Count() > 1;
                foreach (var (pack, sound) in group)
                {
                    var selection = ThemeSoundSelection.From(pack, sound.ProfileId);
                    string label = SoundProfileLabel(sound.ProfileLabel, sound.ProfileId);
                    if (showSource)
                        label += " · " + (selection.PackId == ThemeSoundSelection.BuiltInPackId
                            ? _text("pluginsBuiltInBadge") : pack.DisplayName);
                    sounds.Add(new ThemeSoundOption(selection, label));
                }
            }
            if (sounds.All(option => option.Id != selectedSound.Key))
                sounds.Add(new ThemeSoundOption(selectedSound,
                    string.Format(_text("themeKeySoundUnavailableFormat"), selectedSound.ProfileId)));
            SyncComboBoxOptions(ThemeKeySoundComboBox, sounds, selectedSound.Key);
            ThemeKeySoundComboBox.IsEnabled = true;
            ThemePackPreviewIntroButton.IsEnabled = selectedTheme is not null && (selectedTheme.LauncherIntroFrames.Count > 0 || selectedTheme.LauncherIntroVideo is not null || selectedTheme.SupportsLayeredScenePlayback);
            ThemePackPreviewLoadingButton.IsEnabled = selectedTheme is not null;
            ThemePackRemoveButton.Content = _text(supported ? "themePackRemove" : "workshopUninstall");
            ThemePackRemoveButton.IsEnabled = supported ? selectedTheme is not null : _themePacks.Count > 0;
            ThemeStatusBarScaleSlider.Value = Math.Clamp(_appearance.LoadingStatusBarScalePercent, 75, 140);
            ThemeStatusBarScaleValue.Text = string.Format(_text("themeStatusBarScaleFormat"), (int)ThemeStatusBarScaleSlider.Value);
            UpdateLoadingScaleSection();
            UpdateThemeColorSourceHint(selectedTheme);
            if (_themePacks.Count > 0 && ThemePackStatus.Tag is "themePackEmpty")
            {
                ThemePackStatus.Tag = null;
                ThemePackStatus.Text = string.Empty;
            }
            if (_themePacks.Count == 0 && string.IsNullOrEmpty(ThemePackStatus.Text))
            {
                // 首帧可能在本地化之前就跑过一次，记下占位 key，等拿到真 localizer 再翻一遍。
                ThemePackStatus.Tag = "themePackEmpty";
                ThemePackStatus.Text = _text("themePackEmpty");
                ThemePackStatus.Opacity = 1;
            }
            ThemePackStatus.Visibility = string.IsNullOrWhiteSpace(ThemePackStatus.Text)
                ? Visibility.Collapsed : Visibility.Visible;
            WorkshopControl.SetActiveThemeId(selectedTheme?.Id);
        }
        finally
        {
            _themeControlsReady = true;
        }
    }

    private void UpdateThemeColorSourceHint(LauncherThemePack? selectedTheme)
    {
        if (ThemeColorSourceHint is null)
            return;
        string lang = _launcherText?.Language ?? "zh-CN";
        bool hasManual = !string.IsNullOrWhiteSpace(_appearance.LauncherAccentId);
        bool themeOverrideOn = selectedTheme?.DanmakuAccent is not null && _appearance.UseThemeColorOverride;
        string hint;
        if (hasManual && themeOverrideOn)
        {
            hint = lang switch
            {
                "zh-Hant" => $"目前使用手動配色；切回「{_text("launcherAccentFollowCurrent")}」後將套用主題包配色（{selectedTheme!.DisplayName}）。",
                "en" => $"Manual accent active; switch to \"{_text("launcherAccentFollowCurrent")}\" to apply theme pack accent ({selectedTheme!.DisplayName}).",
                "ja" => $"手動アクセントを使用中。「{_text("launcherAccentFollowCurrent")}」に戻すとテーマパック色（{selectedTheme!.DisplayName}）が適用されます。",
                _ => $"当前使用手动配色；切回「{_text("launcherAccentFollowCurrent")}」后将应用主题包配色（{selectedTheme!.DisplayName}）。",
            };
        }
        else if (!hasManual && themeOverrideOn)
        {
            hint = lang switch
            {
                "zh-Hant" => $"目前由主題包「{selectedTheme!.DisplayName}」覆蓋配色。",
                "en" => $"Accent currently overridden by theme pack \"{selectedTheme!.DisplayName}\".",
                "ja" => $"テーマパック「{selectedTheme!.DisplayName}」の配色を適用中です。",
                _ => $"当前由主题包「{selectedTheme!.DisplayName}」覆盖配色。",
            };
        }
        else
        {
            hint = string.Empty;
        }
        ThemeColorSourceHint.Text = hint;
        ThemeColorSourceHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ActiveThemePackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || !LauncherThemeSupport.IsSupported || ActiveThemePackComboBox.SelectedValue is not string id)
            return;
        string? selectedId = string.IsNullOrEmpty(id) ? null : id;
        var theme = _themePacks.FirstOrDefault(item => item.Id == selectedId);
        ApplySelectedTheme(theme, useSounds: false);
    }

    internal void ApplyWelcomeTheme(string id, bool useSounds)
    {
        if (_themePacks.FirstOrDefault(pack => pack.Id == id) is { } theme)
            ApplySelectedTheme(theme, useSounds);
    }

    private void ApplySelectedTheme(LauncherThemePack? theme, bool useSounds)
    {
        if (!LauncherThemeSupport.IsSupported)
            return;
        bool hasIntro = theme is not null && (theme.LauncherIntroFrames.Count > 0 || theme.LauncherIntroVideo is not null || theme.SupportsLayeredScenePlayback);
        bool hasColor = theme?.DanmakuAccent is not null;
        bool hasLoading = theme is not null && (theme.GameLaunchLoopVideo is not null || theme.GameLaunchIntroFrames.Count > 0 || theme.GameLaunchLoopFrames.Count > 0 || theme.SupportsLayeredScenePlayback);
        var sound = _appearance.KeySound.Pin(_themePacks, SelectedThemePack).Apply(theme, useSounds);
        ThemePackStatus.Text = string.Empty;
        Commit(_appearance.WithKeySound(sound) with
        {
            ActiveThemePackId = theme?.Id,
            UseLauncherIntro = hasIntro,
            UseThemeColorOverride = hasColor,
            UseGameLoadingScreen = hasLoading
        });
    }

    private void ThemeIntroToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_themeControlsReady && ThemeIntroToggle.IsEnabled) Commit(_appearance with { UseLauncherIntro = ThemeIntroToggle.IsOn });
    }

    private void ThemeColorOverrideToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_themeControlsReady || !ThemeColorOverrideToggle.IsEnabled) return;
        Commit(_appearance with { UseThemeColorOverride = ThemeColorOverrideToggle.IsOn });
        UpdateThemeColorSourceHint(SelectedThemePack);
    }

    private void UpdateLoadingScaleSection()
    {
        bool show = ThemeLoadingToggle.IsEnabled && ThemeLoadingToggle.IsOn;
        ThemeStatusBarScaleSlider.IsEnabled = show;
        ThemeStatusBarScaleSection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ThemeLoadingToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_themeControlsReady || !ThemeLoadingToggle.IsEnabled) return;
        UpdateLoadingScaleSection();
        Commit(_appearance with { UseGameLoadingScreen = ThemeLoadingToggle.IsOn });
    }

    private void ThemeKeySoundComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || ThemeKeySoundComboBox.SelectedItem is not ThemeSoundOption option)
            return;
        Commit(_appearance.WithKeySound(option.Selection));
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
        if (LauncherThemeSupport.IsSupported) ThemePackInstallRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ThemePackPreviewIntroButton_Click(object sender, RoutedEventArgs args)
    {
        if (ThemePackPreviewIntroButton.IsEnabled) ThemePreviewRequested?.Invoke(LauncherThemePreviewKind.LauncherIntro);
    }

    private void ThemePackPreviewLoadingButton_Click(object sender, RoutedEventArgs args)
    {
        if (ThemePackPreviewLoadingButton.IsEnabled) ThemePreviewRequested?.Invoke(LauncherThemePreviewKind.GameLoading);
    }

    private void ThemePackRemoveButton_Click(object sender, RoutedEventArgs args)
    {
        if (!LauncherThemeSupport.IsSupported)
        {
            // 选择要卸载的包时不激活主题，也不改动独立的音效选择。
            if (_themePacks.Count == 0 || _themeRemovalMenu is not null)
                return;
            var menu = new MenuFlyout { AreOpenCloseAnimationsEnabled = !_reduceMotion };
            foreach (var pack in _themePacks)
            {
                var item = new MenuFlyoutItem { Text = pack.DisplayName, RequestedTheme = ActualTheme };
                AutomationProperties.SetAutomationId(item, "ThemePackRemove_" + pack.Id);
                item.Click += (_, _) => ThemePackUninstallRequested?.Invoke(pack.Id);
                menu.Items.Add(item);
            }
            menu.Opened += (_, _) =>
            {
                if (XamlRoot is { } root)
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                        LauncherCornerStyle.Sweep(popup.Child);
            };
            menu.Closed += (_, _) => _themeRemovalMenu = null;
            menu.ShowAt(ThemePackRemoveButton);
            _themeRemovalMenu = menu;
            return;
        }
        if (SelectedThemePack is { } theme)
            ThemePackUninstallRequested?.Invoke(theme.Id);
    }

    private string ThemePackColorLabel(string? colorId, string variant) => colorId switch
    {
        "liberty-city-yellow" => _text("styleLibertyCityYellow"),
        "los-santos-green" => _text("styleLosSantosGreen"),
        "vice-city-pink" => _text("styleViceCityPink"),
        _ => colorId ?? variant
    };

    private string SoundProfileLabel(string label, string id) => id switch
    {
        "gta-iv" => _text("soundProfileGtaIv"),
        "gta-v" => _text("soundProfileGtaV"),
        "gta-vi" => _text("soundProfileGtaVi"),
        "vi-extracted" => _text("soundProfileViExtracted"),
        _ => label
    };

    private sealed record ThemePackOption(string Id, string Label);
    private sealed record ThemeSoundOption(ThemeSoundSelection Selection, string Label)
    {
        public string Id => Selection.Key;
    }
}
