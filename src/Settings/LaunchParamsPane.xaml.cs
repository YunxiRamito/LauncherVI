using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Launch parameters: renders either a JSON-driven dedicated port profile UI (with dynamic sub-pages,
/// searchable advanced engine parameters, and interactive controls.ini keybind editor) for matched ports,
/// or the untouched classic UI for repositories without a dedicated profile.
/// </summary>
public sealed partial class LaunchParamsPane : UserControl
{
    internal LauncherDialogTheme DialogTheme { get; set; }
    private Storyboard? _entranceStoryboard;

    // 选项集统一来自 LauncherOptionSets：与 Normalize 白名单、adapters.json 契约同源，
    // 不再由各 Pane 各写一份。
    private static readonly (string Key, string Value)[] Resolutions = LauncherOptionSets.Resolutions;
    private static readonly (string Key, string Value)[] DlssModes = LauncherOptionSets.DlssModes;
    private static readonly (string Key, string Value)[] RayTracingModes = LauncherOptionSets.RayTracingModes;
    private static readonly (string Key, string Value)[] TextureQualityModes = LauncherOptionSets.TextureQualityModes;
    private static readonly (string Key, string Value)[] VSyncModes = LauncherOptionSets.VSyncModes;
    private static readonly (string Key, string Value)[] FramegenModes = LauncherOptionSets.FgTypes;
    private static readonly (string Key, int Value)[] FramegenMultipliers = LauncherOptionSets.FramegenMultipliers;

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    internal Func<bool>? IsPageActive { get; set; }
    private bool _rounded = true;
    private LauncherText? _text;
    private RepositoryCatalog? _optionCatalog;

    /// <summary>界面音效请求，由设置面板统一转交主窗口播放。</summary>
    internal event EventHandler<string>? SoundRequested;

    private static LaunchParamsSettings CurrentParams =>
        LauncherRuntime.Settings.EffectiveParamsFor(LauncherRuntime.Settings.Ui.SelectedRepo);

    private string CurrentLocale => _text?.Language ?? "zh-CN";

    private string TextOr(string key, string fallback)
    {
        string value = _loc(key);
        return string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _textSaveTimer;
    private LaunchParamsSettings? _dirtyParamsTarget;
    private bool _extraArgsDirty;
    private readonly List<(LaunchSetEntry Entry, string Value)> _pendingSetEdits = [];

    public LaunchParamsPane()
    {
        InitializeComponent();
        _textSaveTimer = DispatcherQueue.CreateTimer();
        _textSaveTimer.Interval = TimeSpan.FromMilliseconds(450);
        _textSaveTimer.IsRepeating = false;
        _textSaveTimer.Tick += (_, _) => FlushPendingTextEdits();
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            LauncherButtonMotion.AttachFade(ProfilePinNote);
            LauncherButtonMotion.AttachFade(ProfilePins);
            LauncherButtonMotion.AttachFade(ProfileReloadText);
            LauncherButtonMotion.AttachFade(ProfileOpenDirText);
            LauncherButtonMotion.AttachFade(ProfileShareButton);
            LauncherButtonMotion.AttachFade(ProfileShareText);
            LauncherButtonMotion.AttachFade(ProfileQuickText);
        }
        Loaded += (_, _) => GameSettingsSession.Changed += SessionChanged;
        Unloaded += (_, _) =>
        {
            FlushPendingTextEdits();
            GameSettingsSession.Changed -= SessionChanged;
            CancelPendingProfileRows();
            CancelKeybindCapture(playSound: false);
        };
        SizeChanged += (_, _) => UpdatePortProfileResponsiveLayout();
        PreviewKeyDown += LaunchParamsPane_PreviewKeyDown;
    }

    private void LaunchParamsPane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsCapturingKeybind)
            TryHandleCaptureKeyDown(args);
    }

    internal ComboBox? OpenComboBox
    {
        get
        {
            if (_activeProfile is not null)
                return _profileComboBoxes.FirstOrDefault(combo => combo.IsDropDownOpen);

            ComboBox[] classic =
            [
                ResSelector, DlssSelector, RayTracingSelector, TextureQualitySelector,
                VSyncSelector, FramegenSelector, FramegenMultiplierSelector,
            ];
            return classic.FirstOrDefault(combo => combo.IsDropDownOpen);
        }
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _loc = text.Get;
        RepositoryOptionsTitle.Text = _loc("repositoryOptionsTitle");
        RepositoryOptionsHint.Text = _loc("repositoryOptionsHint");
        RepositoryOptionsButton.Content = _loc("repositoryOptionsEdit");
        UpdateRepositoryOptionsState();
        PictureTitle.Text = _loc("launchParamsPictureTitle");
        PictureHint.Text = _loc("launchParamsPictureHint");
        OverrideGameSettingsTitle.Text = _loc("launchParamsOverrideTitle");
        OverrideGameSettingsHint.Text = _loc("launchParamsOverrideHint");
        PerRepoTitle.Text = _loc("launchParamsPerRepoTitle");
        PerRepoHint.Text = _loc("launchParamsPerRepoHint");
        ResLabel.Text = _loc("launchParamsResolution");
        DlssLabel.Text = _loc("launchParamsDlss");
        RayTracingLabel.Text = _loc("launchParamsRayTracing");
        TextureQualityLabel.Text = _loc("launchParamsTextureQuality");
        VSyncLabel.Text = _loc("launchParamsVSync");
        FramegenLabel.Text = _loc("launchParamsFramegen");
        FramegenMultiplierLabel.Text = _loc("launchParamsFramegenMultiplier");
        FpsLabel.Text = _loc("launchParamsFpsLimit");
        SeriesSTitle.Text = _loc("launchParamsSeriesSTitle");
        SeriesSHint.Text = _loc("launchParamsSeriesSHint");
        ExtraSetsTitle.Text = _loc("launchParamsSetsTitle");
        ExtraSetsHint.Text = _loc("launchParamsSetsHint");
        ExtraArgsTitle.Text = _loc("launchParamsArgsTitle");
        ExtraArgsHint.Text = _loc("launchParamsArgsHint");
        PreviewTitle.Text = _loc("launchParamsPreviewTitle");
        AddSetButton.Content = _loc("launchParamsAddSet");
        AutomationProperties.SetName(OverrideGameSettingsToggle, _loc("launchParamsOverrideTitle"));
        AutomationProperties.SetName(PerRepoToggle, _loc("launchParamsPerRepoTitle"));
        AutomationProperties.SetName(RayTracingSelector, _loc("launchParamsRayTracing"));
        AutomationProperties.SetName(TextureQualitySelector, _loc("launchParamsTextureQuality"));
        AutomationProperties.SetName(VSyncSelector, _loc("launchParamsVSync"));
        AutomationProperties.SetName(FramegenMultiplierSelector, _loc("launchParamsFramegenMultiplier"));
        ApplySeriesSRetryLocalization();
        ApplyPortProfileLocalization();
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ResSelector.Items.Clear();
        foreach (var (key, value) in Resolutions)
            ResSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        DlssSelector.Items.Clear();
        foreach (var (key, value) in DlssModes)
            DlssSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        RayTracingSelector.Items.Clear();
        foreach (var (key, value) in RayTracingModes)
            RayTracingSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        TextureQualitySelector.Items.Clear();
        foreach (var (key, value) in TextureQualityModes)
            TextureQualitySelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        VSyncSelector.Items.Clear();
        foreach (var (key, value) in VSyncModes)
            VSyncSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        FramegenSelector.Items.Clear();
        foreach (var (key, value) in FramegenModes)
            FramegenSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        FramegenMultiplierSelector.Items.Clear();
        foreach (var (key, value) in FramegenMultipliers)
            FramegenMultiplierSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        Color cardColor = ((SolidColorBrush)surface).Color;
        Color lineColor = ((SolidColorBrush)line).Color;
        Color textColor = ((SolidColorBrush)text).Color;
        Color mutedColor = ((SolidColorBrush)muted).Color;
        Color accentColor = ((SolidColorBrush)accent).Color;
        Color accentSoftColor = ((SolidColorBrush)accentSoft).Color;
        bool isDark = RelativeLuminance(cardColor) < 0.35;

        SetPaneBrush("PaneCardBrush", cardColor);
        SetPaneBrush("PaneSurfaceBrush", LauncherPalette.Mix(cardColor, isDark ? Colors.Black : Colors.White, isDark ? 0.22 : 0.45));
        SetPaneBrush("PaneLineBrush", lineColor);
        SetPaneBrush("PaneTextBrush", textColor);
        SetPaneBrush("PaneMutedBrush", mutedColor);
        SetPaneBrush("PaneAccentBrush", accentColor);
        SetPaneBrush("PaneAccentSoftBrush", accentSoftColor);
        SetPaneBrush("PaneAccentFillBrush", accentColor);
        SetPaneBrush("PaneAccentHoverBrush", LauncherPalette.Mix(accentColor, isDark ? Colors.White : Colors.Black, 0.10));
        SetPaneBrush("PaneAccentPressedBrush", LauncherPalette.Mix(accentColor, isDark ? Colors.Black : Colors.White, 0.16));
        SetPaneBrush("PaneOnAccentBrush", BestOnColor(accentColor));
        SetPaneBrush("PaneOnAccentSoftBrush", accentColor);
        ApplyCommandPalette(isDark, cardColor, lineColor, accentSoftColor);
        RefreshPortProfileThemeVisuals();
    }

    /// <summary>补充设置外壳按 WCAG >=4.5:1 算好的表层 / 实心强调 / 淡强调前景色。</summary>
    internal void ApplyExtendedPalette(Brush surface, Brush accentFill, Brush onAccent, Brush onAccentSoft)
    {
        Color surfaceColor = ((SolidColorBrush)surface).Color;
        Color fillColor = ((SolidColorBrush)accentFill).Color;
        Color onAccentColor = ((SolidColorBrush)onAccent).Color;
        Color onSoftColor = ((SolidColorBrush)onAccentSoft).Color;
        Color softColor = ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color;
        bool isDark = RelativeLuminance(surfaceColor) < 0.35;

        SetPaneBrush("PaneSurfaceBrush", surfaceColor);
        SetPaneBrush("PaneAccentFillBrush", fillColor);
        SetPaneBrush("PaneAccentHoverBrush", LauncherPalette.Mix(fillColor, surfaceColor, 0.12));
        SetPaneBrush("PaneAccentPressedBrush", LauncherPalette.Mix(fillColor, surfaceColor, 0.22));
        SetPaneBrush("PaneOnAccentBrush", onAccentColor);
        SetPaneBrush("PaneOnAccentSoftBrush", onSoftColor);
        ApplyCommandPalette(isDark, surfaceColor, ((SolidColorBrush)Resources["PaneLineBrush"]).Color, softColor);
        RefreshPortProfileThemeVisuals();
    }

    private void ApplyCommandPalette(bool isDark, Color surface, Color line, Color selected)
    {
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        SetPaneBrush("PaneCommandBrush", highContrast ? surface : LauncherControlFill.Rest(isDark));
        SetPaneBrush("PaneCommandStrokeBrush", highContrast ? line : LauncherControlFill.Stroke(isDark));
        SetPaneBrush("PaneSoftHoverBrush", highContrast ? selected : LauncherControlFill.Hover(isDark));
        SetPaneBrush("PaneSoftPressedBrush", highContrast ? selected : LauncherControlFill.Pressed(isDark));
    }

    private void SetPaneBrush(string key, Color color)
    {
        if (Resources[key] is SolidColorBrush brush)
            brush.Color = color;
    }

    internal void ApplyCornerRadius(CornerRadius radius)
    {
        _rounded = radius.TopLeft > 0;
        var card = new CornerRadius(_rounded ? 8 : 0);
        var pill = new CornerRadius(_rounded ? 5 : 0);
        var navPill = new CornerRadius(_rounded ? 7 : 0);

        ProfileHeaderCard.CornerRadius = card;
        ProfilePins.CornerRadius = ProfileRecommendButton.CornerRadius = ProfileShareButton.CornerRadius = radius;
        ProfileQuickButton.CornerRadius = radius;
        ProfileReloadButton.CornerRadius = radius;
        ProfileOpenDirButton.CornerRadius = radius;
        ProfileExtrasToggleButton.CornerRadius = navPill;
        ProfileExtrasCountBadge.CornerRadius = pill;

        RepositoryOptionsCard.CornerRadius = new CornerRadius(0);
        PictureCard.CornerRadius = new CornerRadius(0);
        ExtraSetsCard.CornerRadius = new CornerRadius(0);
        ExtraArgsCard.CornerRadius = new CornerRadius(0);
        PreviewCard.CornerRadius = new CornerRadius(0);

        ApplyPortProfileCornerRadius();
        LauncherCornerStyle.Sweep(PaneBody, _rounded);
    }

    internal Control[] FocusStops()
    {
        if (_activeProfile is not null)
            return PortProfileFocusStops();

        Control[] stops = [RepositoryOptionsButton, OverrideGameSettingsToggle, PerRepoToggle, ResSelector, DlssSelector,
            RayTracingSelector, TextureQualitySelector, VSyncSelector,
            FramegenSelector, FramegenMultiplierSelector, FpsBox,
            SeriesSToggle, SeriesSRetryToggle,
            NewSetName, NewSetValue, AddSetButton, ExtraArgsBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal Control? FindHorizontalStop(Control focused, int direction)
    {
        if (_activeProfile is not null)
            return FindPortProfileHorizontalStop(focused, direction);
        return null;
    }

    internal void Refresh()
    {
        // A collapsed parent can leave the last selected tab Visible. SettingsPane
        // explicitly refreshes after activation, including when re-opening that tab.
        if (Visibility != Visibility.Visible || IsPageActive?.Invoke() == false) return;
        FlushPendingTextEdits();
        UpdateRepositoryOptionsState();
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var parameters = CurrentParams;

        PortLaunchProfile? matchedProfile = ResolveCurrentProfile();
        RefreshPortProfileMode(matchedProfile, repo);

        _loading = true;
        OverrideGameSettingsToggle.IsOn = parameters.OverrideGameSettings;
        PerRepoToggle.IsEnabled = LauncherSettings.SupportsRepoParamsOverride(repo);
        PerRepoToggle.IsOn = settings.HasRepoParamsOverride(repo);
        ApplyPresetControlsEnabled(parameters.OverrideGameSettings);
        SelectByValue(ResSelector, parameters.Res);
        SelectByValue(DlssSelector, parameters.Dlss);
        SelectByValue(RayTracingSelector, parameters.RayTracing);
        SelectByValue(TextureQualitySelector, parameters.TextureQuality);
        SelectByValue(VSyncSelector, parameters.VSync);
        SelectByValue(FramegenSelector, parameters.FgType);
        FramegenMultiplierSelector.SelectedIndex = Math.Max(0, Array.FindIndex(FramegenMultipliers, m => m.Value == parameters.Framegen));
        FpsBox.Value = parameters.Fps;
        SeriesSToggle.IsOn = parameters.SeriesS;
        ExtraArgsBox.Text = string.Join(Environment.NewLine, parameters.ExtraArgs);
        _loading = false;
        RebuildSets();
        UpdateProfileExtrasBadge();
        SyncSeriesSRetry();
        UpdateAdvisoryHints();
        UpdatePreview();
    }

    private void ApplyPresetControlsEnabled(bool enabled)
    {
        ResSelector.IsEnabled = enabled;
        DlssSelector.IsEnabled = enabled;
        RayTracingSelector.IsEnabled = enabled;
        TextureQualitySelector.IsEnabled = enabled;
        VSyncSelector.IsEnabled = enabled;
        FramegenSelector.IsEnabled = enabled;
        FramegenMultiplierSelector.IsEnabled = enabled;
        FpsBox.IsEnabled = enabled;
        SeriesSToggle.IsEnabled = enabled;
    }

    private void OverrideGameSettings_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        CurrentParams.OverrideGameSettings = OverrideGameSettingsToggle.IsOn;
        ApplyPresetControlsEnabled(OverrideGameSettingsToggle.IsOn);
        SaveParams();
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private void RebuildSets()
    {
        SetsList.Children.Clear();
        var sets = CurrentParams.ExtraSets;
        if (sets.Count == 0)
        {
            SetsList.Children.Add(new TextBlock
            {
                Text = _loc("launchParamsSetsEmpty"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
            });
            return;
        }

        foreach (var entry in sets.ToList())
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var toggle = new CheckBox { IsChecked = entry.Enabled, MinWidth = 0 };
            var name = new TextBox { Text = entry.Name, IsReadOnly = true };
            var value = new TextBox { Text = entry.Value };
            var remove = new Button
            {
                Content = new FontIcon
                {
                    Glyph = "\uE711",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 12,
                },
                MinHeight = 30,
                Padding = new Thickness(8, 2, 8, 2),
            };
            toggle.Click += (_, _) =>
            {
                entry.Enabled = toggle.IsChecked == true;
                SaveParams();
            };
            value.TextChanged += (_, _) =>
            {
                if (_loading)
                    return;
                QueueSetValueEdit(entry, value.Text);
            };
            value.LostFocus += (_, _) =>
            {
                if (_loading)
                    return;
                QueueSetValueEdit(entry, value.Text);
                FlushPendingTextEdits();
            };
            remove.Click += (_, _) =>
            {
                FlushPendingTextEdits();
                CurrentParams.ExtraSets.Remove(entry);
                SaveParams();
                RebuildSets();
                UpdateProfileExtrasBadge();
            };
            string deleteLabel = TextOr("delete", CurrentLocale switch
            {
                "zh-Hant" => "刪除",
                "en" => "Delete",
                "ja" => "削除",
                _ => "删除",
            });
            AutomationProperties.SetName(toggle, entry.Name);
            AutomationProperties.SetName(remove, $"{entry.Name} · {deleteLabel}");
            ToolTipService.SetToolTip(remove, deleteLabel);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(value, 2);
            Grid.SetColumn(remove, 3);
            row.Children.Add(toggle);
            row.Children.Add(name);
            row.Children.Add(value);
            row.Children.Add(remove);
            LauncherCornerStyle.Sweep(row, _rounded);
            SetsList.Children.Add(row);
        }
    }

    private void PerRepo_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        var settings = LauncherRuntime.Settings;
        settings.SetRepoParamsOverride(settings.Ui.SelectedRepo, PerRepoToggle.IsOn);
        LauncherRuntime.Save();
        Refresh();
    }

    private void UpdateAdvisoryHints()
    {
        string? dlss = (DlssSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? dlssKey = LauncherGpuInventory.DlssAdvisoryKey(dlss);
        bool dlssEnabled = !string.IsNullOrEmpty(dlss) && !string.Equals(dlss, "off", StringComparison.OrdinalIgnoreCase);
        string dlssText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(dlssKey, "dlss", dlssEnabled, _loc);
        DlssHint.Text = dlssText;
        DlssHint.Visibility = dlssText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        string? fgType = (FramegenSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? fgKey = LauncherGpuInventory.FgTypeAdvisoryKey(fgType);
        string? fgExtraId = LauncherLaunch.ExtraIdForFramegenType(fgType);
        string fgText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(fgKey, fgExtraId ?? string.Empty, fgExtraId is not null, _loc);
        FgTypeHint.Text = fgText;
        FgTypeHint.Visibility = fgText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        int multiplier = GetFramegenMultiplier();
        if (multiplier <= 0)
        {
            bool explicitBackend = !string.IsNullOrEmpty(fgType)
                && !string.Equals(fgType, "auto", StringComparison.OrdinalIgnoreCase);
            FramegenMultiplierHint.Text = _loc(explicitBackend
                ? "launchParamsFgMultiplierNeededHint"
                : "launchParamsFgMultiplierOffHint");
            return;
        }
        bool supportsMulti = LauncherGpuVendors.HasBlackwell;
        FramegenMultiplierHint.Text = supportsMulti
            ? string.Format(CultureInfo.CurrentCulture, _loc("launchParamsFgMultiplierOkFormat"), multiplier)
            : string.Format(CultureInfo.CurrentCulture, _loc("launchParamsFgMultiplierLimitedFormat"), multiplier);
    }

    private int GetFramegenMultiplier() =>
        FramegenMultiplierSelector.SelectedItem is ComboBoxItem item && item.Tag is int value ? value : 0;

    private void Res_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        // 每个选项的 Tag 都是契约内的合法值，空值不再出现在列表里，所以无条件写入。
        if (ResSelector.SelectedItem is ComboBoxItem { Tag: string tag } && tag.Length > 0)
            CurrentParams.Res = tag;
        SaveParams();
    }

    private void Dlss_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (DlssSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            CurrentParams.Dlss = tag;
        UpdateAdvisoryHints();
        SaveParams();
    }

    private void RayTracing_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (RayTracingSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            CurrentParams.RayTracing = tag;
        SaveParams();
    }

    private void TextureQuality_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (TextureQualitySelector.SelectedItem is ComboBoxItem { Tag: string tag })
            CurrentParams.TextureQuality = tag;
        SaveParams();
    }

    private void VSync_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (VSyncSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            CurrentParams.VSync = tag;
        SaveParams();
    }

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (FramegenSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            CurrentParams.FgType = tag;
        UpdateAdvisoryHints();
        SaveParams();
    }

    private void FramegenMultiplier_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        int multiplier = GetFramegenMultiplier();
        var p = CurrentParams;
        p.Framegen = multiplier;
        p.FramegenReady = multiplier > 0;
        UpdateAdvisoryHints();
        SaveParams();
    }

    private void Fps_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        CurrentParams.Fps = (int)Math.Clamp(args.NewValue, 0, 100000);
        SaveParams();
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        CurrentParams.SeriesS = SeriesSToggle.IsOn;
        SaveParams();
    }

    private void QueueSetValueEdit(LaunchSetEntry entry, string newValue)
    {
        _dirtyParamsTarget ??= CurrentParams;
        entry.Value = newValue;
        int idx = _pendingSetEdits.FindIndex(item => ReferenceEquals(item.Entry, entry));
        if (idx >= 0) _pendingSetEdits[idx] = (entry, newValue);
        else _pendingSetEdits.Add((entry, newValue));
        RestartTextSaveTimer();
    }

    private void RestartTextSaveTimer()
    {
        _textSaveTimer.Stop();
        _textSaveTimer.Start();
    }

    private void ExtraArgs_Changed(object sender, TextChangedEventArgs args)
    {
        if (_loading)
            return;
        _dirtyParamsTarget ??= CurrentParams;
        _extraArgsDirty = true;
        RestartTextSaveTimer();
    }

    private void ExtraArgs_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading || !_extraArgsDirty)
            return;
        FlushPendingTextEdits();
    }

    private void FlushPendingTextEdits()
    {
        _textSaveTimer.Stop();
        bool hasSetEdits = _pendingSetEdits.Count > 0;
        bool hasArgsEdit = _extraArgsDirty;
        if (!hasSetEdits && !hasArgsEdit)
            return;

        var target = _dirtyParamsTarget ?? CurrentParams;
        _dirtyParamsTarget = null;
        _extraArgsDirty = false;
        foreach (var (entry, val) in _pendingSetEdits)
            entry.Value = val;
        _pendingSetEdits.Clear();

        if (hasArgsEdit)
        {
            var lines = (ExtraArgsBox.Text ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            target.ExtraArgs = lines;
            UpdateProfileExtrasBadge();
        }

        SaveParams();
    }

    private void SaveParams()
    {
        LauncherRuntime.Settings.SyncParamsToLaunchProfile();
        LauncherRuntime.Save();
        UpdateProfileSummary();
        UpdatePreview();
    }

    private void AddSet_Click(object sender, RoutedEventArgs args)
    {
        FlushPendingTextEdits();
        string name = (NewSetName.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            PreviewStatus.Text = _loc("launchParamsSetNameRequired");
            return;
        }
        if (CurrentParams.ExtraSets.Any(entry => string.Equals(entry.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            string duplicateFormat = TextOr("launchParamsSetDuplicateFormat", CurrentLocale switch
            {
                "zh-Hant" => "開關「{0}」已存在，請在上方清單中直接修改。",
                "en" => "Switch \"{0}\" already exists. Edit it in the list above.",
                "ja" => "スイッチ「{0}」はすでに存在します。上の一覧で直接編集してください。",
                _ => "开关「{0}」已存在，请在上方列表中直接修改。",
            });
            PreviewStatus.Text = string.Format(CultureInfo.CurrentCulture, duplicateFormat, name);
            return;
        }
        string value = (NewSetValue.Text ?? string.Empty).Trim();
        CurrentParams.ExtraSets.Add(new LaunchSetEntry
        {
            Name = name,
            Value = value.Length > 0 ? value : "1",
            Enabled = true,
        });
        NewSetName.Text = string.Empty;
        NewSetValue.Text = string.Empty;
        PreviewStatus.Text = string.Empty;
        RebuildSets();
        UpdateProfileExtrasBadge();
        SaveParams();
    }

    private bool _fetchingPreviewCatalog;

    private async Task EnsurePreviewCatalogAsync()
    {
        _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
        if (_fetchingPreviewCatalog || _optionCatalog is not null)
            return;
        _fetchingPreviewCatalog = true;
        try
        {
            _optionCatalog ??= await new RepositoryDownloader(LauncherHttpAccess.Client)
                .FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _optionCatalog;
            Refresh();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            // Offline preview stays quiet; fallback adapter preview still works if available.
        }
        finally
        {
            _fetchingPreviewCatalog = false;
        }
    }

    internal void UpdatePreview()
    {
        if (IsPageActive?.Invoke() == false) return;
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo == LauncherLocalRepository.Id)
        {
            string path = settings.Ui.CustomRepositoryExecutable;
            string gameDir = LauncherRuntime.Settings.GameDir;
            string gameExe = LauncherRuntime.GameExePath();
            string gamePath = gameDir.Length > 0 ? gameDir : _loc("customRepositoryGamePathUnset");
            var passThrough = settings.Ui.CustomRepositoryPassLaunchParams
                ? LauncherLaunch.BuildLocalPassThrough(settings.Params)
                : null;
            var (launchArguments, launchEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
                path, settings.Ui.CustomRepositoryArguments, gameDir, gameExe,
                settings.Ui.CustomRepositoryEnvironment, passThrough);
            PreviewValue.Text = LauncherLocalRepository.IsExecutable(path)
                ? string.Join(Environment.NewLine,
                    new[] { $"{_loc("customRepositoryGamePath")}: {gamePath}", $"\"{path}\" {string.Join(' ', launchArguments.Select(Quote))}" }
                        .Concat(launchEnv.Select(pair => $"{pair.Key}={pair.Value}")))
                : _loc("customRepositoryMissing");
            PreviewStatus.Text = string.Empty;
            return;
        }

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = LauncherRuntime.InstalledFor(repo);
        _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
        var record = _optionCatalog?.Find(repo);
        var contractVersion = installed is null ? null : record?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, installed.Version, StringComparison.OrdinalIgnoreCase));
        if (repo.Length > 0 && _optionCatalog is null)
            _ = EnsurePreviewCatalogAsync();

        if (repo.Length == 0 || (adapter is null && record is null))
        {
            PreviewValue.Text = _loc("launchParamsPreviewNoRepo");
            PreviewStatus.Text = string.Empty;
            return;
        }
        if (installed is null)
        {
            PreviewValue.Text = _loc("launchParamsPreviewNotInstalled");
            PreviewStatus.Text = string.Empty;
            return;
        }

        try
        {
            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
            LaunchPlan? plan = null;
            if (contractVersion is not null)
                plan = LauncherLaunch.BuildContractLaunchPlan(contractVersion, settings, installed, adapter, out _, applySidecars: false);
            plan ??= adapter is not null && contractVersion?.Requirement.AllowsLegacyFallback != false &&
                !LauncherPortRegistry.IsNerrNative(repo, installed.Version)
                ? LauncherLaunch.BuildLaunch(adapter, settings, installed, LauncherRuntime.GameExePath(), cacheDir, applySidecars: false)
                : null;
            if (plan is null)
            {
                PreviewValue.Text = _loc("launchParamsPreviewNoRepo");
                PreviewStatus.Text = string.Empty;
                return;
            }
            PreviewValue.Text = string.Join(Environment.NewLine,
                new[] { $"\"{plan.Exe}\" {string.Join(' ', plan.Args.Select(Quote))}" }
                    .Concat(plan.Env.Select(pair => $"{pair.Key}={pair.Value}")));
            PreviewStatus.Text = plan.Notes.Count > 0 ? string.Join(" · ", plan.Notes) : string.Empty;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            PreviewValue.Text = error.Message;
            PreviewStatus.Text = string.Empty;
        }
    }

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace) ? value : $"\"{value}\"";

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double s = value / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static Color BestOnColor(Color background)
    {
        double bgLum = RelativeLuminance(background);
        double whiteContrast = 1.05 / (bgLum + 0.05);
        Color ink = Color.FromArgb(255, 0x21, 0x0F, 0x1B);
        double inkContrast = (bgLum + 0.05) / (RelativeLuminance(ink) + 0.05);
        return whiteContrast >= inkContrast ? Colors.White : ink;
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _profileMotion = !reduceMotion && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        SubPageContentHost.ChildrenTransitions = _profileMotion
            ? new TransitionCollection { new AddDeleteThemeTransition(), new RepositionThemeTransition() }
            : null;
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }

    // ---------------------------------------------------------------- 本仓库配置

    /// <summary>没选仓库时整块禁用；选了就显示仓库与版本，编辑入口打开同一个配置弹窗。</summary>
    internal void UpdateRepositoryOptionsState()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        bool hasRepo = repo.Length > 0;
        bool local = repo == LauncherLocalRepository.Id;
        bool hasLocalExecutable = local && LauncherLocalRepository.IsExecutable(settings.Ui.CustomRepositoryExecutable);
        RepositoryOptionsButton.IsEnabled = local ? hasLocalExecutable : hasRepo;
        string version = settings.Ui.SelectedVersion;
        RepositoryOptionsStatus.Text = local
            ? (hasLocalExecutable ? _loc("customRepositoryLocalMode") : _loc("customRepositoryMissing"))
            : hasRepo ? (version.Length > 0 ? $"{repo} · {version}" : repo) : _loc("repositoryOptionsNoRepo");
    }

    private async void RepositoryOptions_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length == 0 || _text is null || XamlRoot is not { } root)
            return;

        var optionsTheme = LauncherDialogTheme.FromBrushes(
            (Brush)Resources["PaneCardBrush"],
            (Brush)Resources["PaneLineBrush"],
            (Brush)Resources["PaneTextBrush"],
            (Brush)Resources["PaneTextBrush"],
            (Brush)Resources["PaneMutedBrush"],
            (Brush)Resources["PaneAccentBrush"],
            LauncherDialogTheme.RoundedFromResources());
        if (repo == LauncherLocalRepository.Id)
        {
            var editor = RepositoryOptionDialog.CreateLocalArgumentsEditor(_text, optionsTheme,
                settings.Ui.CustomRepositoryArguments, out var arguments,
                settings.Ui.CustomRepositoryPassLaunchParams, out var passLaunchParams);
            var dialog = LauncherDialog.Create(root, optionsTheme, _loc("customRepositoryLocalMode"), editor,
                primaryButtonText: _loc("customRepositoryUse"), closeButtonText: _loc("cancel"));
            if (await LauncherDialog.ShowSerializedAsync(dialog, "launch") == ContentDialogResult.Primary)
            {
                settings.Ui.CustomRepositoryArguments = LauncherLocalRepository.ParseArguments(arguments.Text);
                settings.Ui.CustomRepositoryPassLaunchParams = passLaunchParams.IsChecked == true;
                LauncherRuntime.Save();
                Refresh();
            }
            return;
        }

        try
        {
            _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
            _optionCatalog ??= await new RepositoryDownloader(LauncherHttpAccess.Client)
                .FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _optionCatalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            RepositoryOptionsStatus.Text = _loc("repositoryOptionsUnavailable");
            return;
        }

        var record = _optionCatalog.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.LatestCompatible;
        if (version is null)
        {
            RepositoryOptionsStatus.Text = _loc("repositoryOptionsUnavailable");
            return;
        }

        if (await RepositoryOptionDialog.ShowAsync(root, repo, version, _text, optionsTheme).ConfigureAwait(true))
            Refresh();
    }
}
