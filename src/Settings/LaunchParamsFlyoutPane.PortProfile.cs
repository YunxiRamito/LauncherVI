using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>Compact editor for the active profile. The classic flyout remains independent.</summary>
public sealed partial class LaunchParamsFlyoutPane
{
    private sealed record FlyoutOptionEntry(PortProfileOption Option, Control InputControl, ComboBox? Aspect,
        Ellipse ModifiedDot, Button ResetButton, Grid Row, Action<string> SyncControl, string SearchTerms);

    private readonly Dictionary<string, GameSettingControls.PinControl> _flyoutPins = new(StringComparer.OrdinalIgnoreCase);

    private void SessionChanged()
    {
        if (!_isOpen || _isClosing || _activeFlyoutProfile is not { } profile) return;
        if (_access.Game.IsRunning)
        {
            RefreshFlyoutDependsOn(profile);
            RefreshGraphicsTierCard();
        }
        else Refresh();
    }

    private void PinsChanged(bool saved)
    {
        Refresh();
        ApplyHint.Text = saved ? FlyoutHint : Text("gamePinSaveError");
        SoundRequested?.Invoke(this, "selected");
        if (saved) ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void FlyoutPins_Click(object sender, RoutedEventArgs args)
    {
        if (_activeFlyoutProfile is not { } profile || XamlRoot is null) return;
        var theme = LauncherDialogTheme.FromBrushes((Brush)Resources["FpSurfaceBrush"], (Brush)Resources["FpLineBrush"],
            (Brush)Resources["FpTitleBrush"], (Brush)Resources["FpTextBrush"], (Brush)Resources["FpMutedBrush"],
            (Brush)Resources["FpAccentStrongBrush"], LauncherCornerStyle.RoundedFor(this));
        var result = await _gameControls.ManageAsync(XamlRoot, theme, _activeFlyoutRepo, profile,
            FlyoutLocale(), Text, () => IsCurrentFlyoutProfile(profile));
        if (result is bool saved) PinsChanged(saved);
    }

    private PortLaunchProfile? _activeFlyoutProfile;
    private string _activeFlyoutRepo = string.Empty;
    private string _activeFlyoutVersion = string.Empty;
    private string? _activeFlyoutInstallDir;
    private string _activeFlyoutPageId = string.Empty;
    private PortIniDocument? _flyoutSettingsIni;
    private ControlsIniDocument? _flyoutControlsIni;
    private bool _flyoutProfileLoading;
    private int _flyoutCloudRefreshInFlight;
    private readonly List<FlyoutOptionEntry> _flyoutBindings = [];
    private KeybindEditor? _flyoutEditor;
    internal bool CapturingShortcut => _flyoutEditor?.IsCapturing == true;
    private double _categoryWidth;
    private bool FlyoutMotion => !_reduceMotion && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;

    private string FlyoutLocale() => _text?.Language ?? "zh-CN";

    private PortLaunchProfile? ResolveFlyoutProfile(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return null;

        var settings = _access.Current;
        if (settings.Ui.SelectedRepo == LauncherLocalRepository.Id)
            return LauncherPortProfiles.FindById(CustomLaunch.WingVInProfile);
        var installed = _access.Current.FindInstalled(repo);
        var record = _repos.Current?.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = installed?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.LatestCompatible;

        return LauncherPortProfiles.ResolveForRepo(repo, version, record, installed?.PortDir);
    }

    private string? FlyoutInstallDir(string repo) => _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id
        ? System.IO.Path.GetDirectoryName(_access.Current.Ui.CustomRepositoryExecutable)
        : _access.Current.FindInstalled(repo)?.PortDir;

    private bool RefreshPortProfileMode(string repo, string? initialPage)
    {
        ApplyButton.IsEnabled = true;
        ApplyButton.Opacity = 1;
        TriggerFlyoutCloudProfileRefresh();
        bool local = repo == LauncherLocalRepository.Id;
        if (local) repo = CustomLaunch.ProfileRepo(_access.Current.Ui);
        FlyoutWorkshop.Visibility = FlyoutShare.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        var profile = ResolveFlyoutProfile(repo);
        bool compact = profile is not null;
        ParamsFooter.ColumnSpacing = compact ? 12 : 0;
        ParamsFooter.RowSpacing = compact ? 0 : 8;
        ParamsFooter.BorderThickness = new Thickness(0, compact ? 1 : 0, 0, 0);
        ParamsFooter.Padding = new Thickness(0, compact ? 12 : 0, 0, 0);
        ApplyButton.MinWidth = compact ? 86 : 0;
        Grid.SetRow(ApplyButton, compact ? 0 : 1);
        Grid.SetColumn(ApplyButton, compact ? 1 : 0);
        PaneHeading.FontSize = compact ? 20 : 18;
        FlyoutMeta.Visibility = QuickActions.Visibility = FlyoutProfileNav.Visibility =
            PortProfileRoot.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        ClassicMarker.Visibility = ClassicParamsRoot.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        bool changed = !string.Equals(_activeFlyoutProfile?.Id, profile?.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_activeFlyoutRepo, repo, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_activeFlyoutVersion, _access.Current.Ui.SelectedVersion, StringComparison.OrdinalIgnoreCase);
        _flyoutProfileLoading = true;
        try
        {
            _flyoutEditor?.CancelCapture();
            _flyoutEditor = null;
            _activeFlyoutProfile = profile;
            _activeFlyoutRepo = repo;
            _activeFlyoutVersion = _access.Current.Ui.SelectedVersion;
            _activeFlyoutInstallDir = FlyoutInstallDir(repo);
            _flyoutBindings.Clear();
            FlyoutCategory.Items.Clear();
            FlyoutRows.Children.Clear();
            FlyoutKeysHost.Child = null;
            if (profile is null)
            {
                _activeFlyoutPageId = string.Empty;
                _flyoutSettingsIni = null;
                _flyoutControlsIni = null;
                ToolTipService.SetToolTip(PaneHeading, null);
                return false;
            }

            _flyoutSettingsIni = LauncherPortIniStore.LoadSettings(profile, installDir: _activeFlyoutInstallDir);
            _flyoutControlsIni = LauncherControlsIni.Load(profile, installDir: _activeFlyoutInstallDir);
            var locale = FlyoutLocale();
            string name = profile.Title(locale);
            // Keep the full catalogue title available without repeating "launch profile" in the heading.
            foreach (var suffix in new[] { "专属配置", "專屬設定", " Launch Profile", " Profile", " settings", "専用設定", "専用プロファイル" })
            {
                if (name.Length <= suffix.Length || !name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                name = name[..^suffix.Length].TrimEnd();
                break;
            }
            PaneHeading.Text = name;
            AutomationProperties.SetName(PaneHeading, string.Format(CultureInfo.CurrentCulture, Text("paramsFlyoutQuickFormat"), name));
            ToolTipService.SetToolTip(PaneHeading, profile.Title(locale) + "\n" + profile.Description(locale));
            string version = _activeFlyoutVersion.Length > 0 ? _activeFlyoutVersion
                : local ? "" : _access.Current.FindInstalled(repo)?.Version ?? "";
            FlyoutMeta.Text = version.Length > 0 ? $"{repo} · {version}" : repo;

            int selected = 0;
            _categoryWidth = 126;
            for (int i = 0; i < profile.Pages.Count; ++i)
            {
                var page = profile.Pages[i];
                string title = page.Title(locale);
                string suffix = $"({page.Sections.Sum(section => section.Options.Count)})";
                if (page.Searchable && title.EndsWith(suffix, StringComparison.Ordinal))
                    title = title[..^suffix.Length].TrimEnd();
                var measure = new TextBlock { Text = title, FontSize = FlyoutCategory.FontSize };
                measure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                _categoryWidth = Math.Max(_categoryWidth, Math.Ceiling(measure.DesiredSize.Width) + 47);
                var item = new ComboBoxItem { Content = title };
                AutomationProperties.SetAutomationId(item, "ParamsFlyoutTab_" + page.Id);
                ToolTipService.SetToolTip(item, title);
                FlyoutCategory.Items.Add(item);
                if (page.Id == (initialPage ?? (changed ? null : _activeFlyoutPageId))) selected = i;
            }
            ArrangeFlyoutToolbar(FlyoutProfileNav.ActualWidth);
            FlyoutCategory.SelectedIndex = profile.Pages.Count == 0 ? -1 : selected;
            if (profile.Pages.Count > 0)
                RenderFlyoutPage(profile, profile.Pages[selected], initialPage != null || changed || profile.Pages[selected].Id != _activeFlyoutPageId);
            return true;
        }
        finally { _flyoutProfileLoading = false; }
    }

    private void RefreshPortProfilePalette() => _flyoutEditor?.RefreshTheme();

    private void FlyoutToolbar_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ArrangeFlyoutToolbar(e.NewSize.Width);

    private void ArrangeFlyoutToolbar(double width)
    {
        if (width <= 0) return;
        FlyoutFullText.Visibility = width >= 500 ? Visibility.Visible : Visibility.Collapsed;
        bool stack = width < 342 || Math.Max(78, FlyoutModifiedOnly.ActualWidth) + _categoryWidth + 135 > width;
        FlyoutProfileNav.ColumnDefinitions[0].Width = new GridLength(stack ? 0 : _categoryWidth);
        FlyoutProfileNav.RowSpacing = stack ? 6 : 0;
        Grid.SetColumnSpan(FlyoutCategory, stack ? 2 : 1);
        Grid.SetRow(FlyoutSearch, stack ? 1 : 0);
        Grid.SetColumn(FlyoutSearch, stack ? 0 : 1);
        Grid.SetColumnSpan(FlyoutSearch, stack ? 3 : 1);
    }

    private void FlyoutCategory_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_activeFlyoutProfile is not { } profile || !IsCurrentFlyoutProfile(profile)) return;
        int index = FlyoutCategory.SelectedIndex;
        if (index < 0 || index >= profile.Pages.Count || profile.Pages[index].Id == _activeFlyoutPageId) return;
        _flyoutProfileLoading = true;
        try
        {
            SoundRequested?.Invoke(this, "selected");
            RenderFlyoutPage(profile, profile.Pages[index], true);
        }
        finally { _flyoutProfileLoading = false; }
    }

    private void FlyoutSearch_Changed(object sender, TextChangedEventArgs args) => FilterFlyout();

    private void FlyoutModified_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "toggle");
        FilterFlyout();
    }

    private void FilterFlyout()
    {
        if (_activeFlyoutProfile is not { } profile || !IsCurrentFlyoutProfile(profile)) return;
        _flyoutEditor?.CancelCapture();
        UpdateFlyoutResults(profile);
        ParamsScroller.ChangeView(null, 0, null, true);
    }

    private void TriggerFlyoutCloudProfileRefresh()
    {
        if (!LauncherPortProfiles.ShouldAutoRefreshCloud(TimeSpan.FromSeconds(30)))
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _flyoutCloudRefreshInFlight, 1, 0) != 0)
            return;

        _ = RefreshFlyoutCloudProfilesAsync();
    }

    private async Task RefreshFlyoutCloudProfilesAsync()
    {
        try
        {
            PortProfileCatalogRefreshResult result = await LauncherPortProfiles
                .RefreshCloudCatalogIfChangedAsync(
                    LauncherHttpAccess.Client,
                    CancellationToken.None,
                    LauncherPortProfiles.DefaultCloudRefreshTimeout,
                    markAutoRefresh: true)
                .ConfigureAwait(false);

            if (result.Updated)
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_isOpen && !_isClosing && _flyoutEditor?.IsCapturing != true)
                        Refresh();
                });
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("port-profiles", $"浮层后台同步云端配置档异常：{error.Message}");
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _flyoutCloudRefreshInFlight, 0);
        }
    }

    private static bool IsFlyoutOptionModified(PortProfileOption option, string effectiveValue)
    {
        string def = option.Nullable ? string.Empty : option.DefaultValue;
        if (LauncherPortProfiles.IsBooleanKind(option.Kind))
            return IsFlyoutTruthy(effectiveValue) != IsFlyoutTruthy(def);
        if (string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(effectiveValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(def.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
        {
            return Math.Abs(a - b) >= 1e-9;
        }
        return !string.Equals(effectiveValue.Trim(), def.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void RenderFlyoutPage(PortLaunchProfile profile, PortProfilePage page, bool reset)
    {
        _flyoutEditor?.CancelCapture();
        _flyoutEditor = null;
        FlyoutKeysHost.Child = null;
        _activeFlyoutPageId = page.Id;
        _flyoutPins.Clear();
        _flyoutBindings.Clear();
        FlyoutRows.Children.Clear();
        if (reset)
        {
            FlyoutSearch.Text = string.Empty;
            FlyoutModifiedOnly.IsChecked = false;
            ParamsScroller.ChangeView(null, 0, null, true);
        }

        string locale = FlyoutLocale();
        ToolTipService.SetToolTip(FlyoutCategory, page.Title(locale) + "\n" + page.Description(locale));
        var options = page.Sections.SelectMany(s => s.Options);
        var schema = profile.KeybindSchema;
        bool keys = LaunchParamsPane.ShouldRenderAsKeybindsPage(profile, page);
        if (keys)
        {
            options = options.Concat(schema!.Settings);
            if (schema.Groups.Count > 0)
            {
                _flyoutEditor = new KeybindEditor(this, profile, _flyoutControlsIni!, _activeFlyoutInstallDir,
                    locale, Text, id => SoundRequested?.Invoke(this, id), message => ApplyHint.Text = message,
                    () =>
                    {
                        if (_flyoutEditor is null || !IsCurrentFlyoutProfile(profile)) return;
                        _flyoutControlsIni = _flyoutEditor.Document;
                        UpdateFlyoutResults(profile);
                        ParamsChanged?.Invoke(this, EventArgs.Empty);
                    }, () => IsCurrentFlyoutProfile(profile) && _activeFlyoutPageId == page.Id, FlyoutMotion);
                FlyoutKeysHost.Child = _flyoutEditor.Root;
            }
        }
        FlyoutSearch.PlaceholderText = Text(_flyoutEditor is null ? "portProfileFilterPlaceholder" : "paramsFlyoutSearchKeys");
        AutomationProperties.SetName(FlyoutSearch, FlyoutSearch.PlaceholderText);
        if (ApplyButton.IsEnabled) ApplyHint.Text = FlyoutHint;
        FlyoutCurrent.Text = Text("portProfileValueColumn");
        FlyoutEmptyText.Text = Text("portProfileNoMatches");
        FlyoutShowAll.Content = Text("portProfileShowAll");
        AutomationProperties.SetName(FlyoutShowAll, Text("portProfileShowAll"));

        bool animate = FlyoutMotion;
        FlyoutRows.ChildrenTransitions = animate
            ? new TransitionCollection { new RepositionThemeTransition(), new AddDeleteThemeTransition() } : null;
        var stored = _access.Current.PortProfileValuesFor(_activeFlyoutRepo);
        foreach (var option in options.Where(o => o.Kind != "keybinds").DistinctBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
        {
            string value = LauncherPortProfiles.ResolveEffectiveValue(profile, option, stored, _flyoutSettingsIni, _flyoutControlsIni);
            var entry = BuildFlyoutOptionRow(profile, option, value, locale, animate);
            _flyoutBindings.Add(entry);
            FlyoutRows.Children.Add(entry.Row);
        }
        UpdateFlyoutResults(profile);
        RefreshFlyoutDependsOn(profile);
        LauncherCornerStyle.Sweep(PortProfileRoot);
    }

    private string FlyoutHint => Text(_flyoutEditor is null ? "gamePinDone" : "paramsFlyoutKeybindHint");

    private void FlyoutShowAll_Click(object sender, RoutedEventArgs args)
    {
        FlyoutSearch.Text = string.Empty;
        FlyoutModifiedOnly.IsChecked = false;
        SoundRequested?.Invoke(this, "selected");
        FilterFlyout();
        DeferFocus(FlyoutSearch);
    }

    // Keep editors and the search field alive while filtering, including during IME composition.
    private void UpdateFlyoutResults(PortLaunchProfile profile)
    {
        string query = FlyoutSearch.Text.Trim();
        string[] tokens = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        bool only = FlyoutModifiedOnly.IsChecked == true;
        var stored = _access.Current.PortProfileValuesFor(_activeFlyoutRepo);
        int visible = 0, modified = _flyoutEditor?.ModifiedCount ?? 0;
        foreach (var entry in _flyoutBindings)
        {
            var option = entry.Option;
            string value = LauncherPortProfiles.ResolveEffectiveValue(profile, option, stored, _flyoutSettingsIni, _flyoutControlsIni);
            if (VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, option))
                value = VodkaConsolePreset.DisplayValue(value, _flyoutSettingsIni);
            bool changed = IsFlyoutOptionModified(option, value);
            if (changed) modified++;
            entry.ModifiedDot.Visibility = changed && !_flyoutPins.ContainsKey(option.Key) ? Visibility.Visible : Visibility.Collapsed;
            entry.ResetButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            bool show = !only || changed;
            if (show && tokens.Length > 0)
            {
                var displayed = (entry.InputControl as ComboBox)?.SelectedItem as ComboBoxItem;
                string terms = $"{entry.SearchTerms}\n{value}\n{displayed?.Content}\n{entry.Aspect?.SelectedItem}";
                show = tokens.All(token => terms.Contains(token, StringComparison.OrdinalIgnoreCase));
            }
            entry.Row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            entry.Row.BorderThickness = new Thickness(0, visible == 0 ? 0 : 1, 0, 0);
            visible++;
        }
        _flyoutEditor?.Filter(query, only);
        bool hasKeys = _flyoutEditor?.HasResults == true;
        FlyoutKeysHost.Visibility = hasKeys ? Visibility.Visible : Visibility.Collapsed;
        string modText = string.Format(CultureInfo.CurrentCulture, Text("paramsFlyoutModifiedFormat"), modified);
        FlyoutModifiedOnly.Content = modText;
        AutomationProperties.SetName(FlyoutModifiedOnly, modText);
        FlyoutFieldCount.Text = string.Format(CultureInfo.CurrentCulture, Text("paramsFlyoutOptionCountFormat"), visible);
        FlyoutFields.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
        FlyoutEmpty.Visibility = visible == 0 && !hasKeys ? Visibility.Visible : Visibility.Collapsed;
    }

    private FlyoutOptionEntry BuildFlyoutOptionRow(PortLaunchProfile profile, PortProfileOption option,
        string currentValue, string locale, bool animate)
    {
        string label = option.Label(locale);
        bool console = VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, option);
        if (console) currentValue = VodkaConsolePreset.DisplayValue(currentValue, _flyoutSettingsIni);
        string desc = console ? VodkaConsolePreset.Hint(locale) : option.Description(locale);
        var row = new Grid { ColumnSpacing = 6, RowSpacing = 14, Padding = new Thickness(0, 8, 0, 8),
            BorderBrush = (Brush)Resources["FpLineBrush"] };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FlyoutCurrent.Width) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var dot = new Ellipse
        {
            Width = 6, Height = 6, Fill = (Brush)Resources["FpAccentStrongBrush"],
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
        };
        var reset = new Button
        {
            Style = (Style)Resources["FpActionStyle"], Padding = new Thickness(3),
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = new FontIcon
            {
                Glyph = "\uE7A7", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14, Foreground = (Brush)Resources["FpAccentStrongBrush"],
            },
        };
        string resetTip = Text("portProfileResetItem");
        ToolTipService.SetToolTip(reset, resetTip);
        AutomationProperties.SetName(reset, $"{label} · {resetTip}");
        AutomationProperties.SetAutomationId(reset, $"ParamsFlyoutReset_{option.Key}");
        if (animate)
        {
            LauncherButtonMotion.AttachFade(row);
            LauncherButtonMotion.AttachFade(dot);
            LauncherButtonMotion.AttachFade(reset);
        }

        var labels = new Grid { ColumnSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        labels.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Resources["FpTextBrush"] };
        Grid.SetColumn(dot, 1);
        labels.Children.Add(title);
        labels.Children.Add(dot);
        ToolTipService.SetToolTip(labels, desc.Length > 0 ? desc : label);

        FlyoutOptionEntry? entry = null;
        void Commit(string value)
        {
            if (entry is not null && !_flyoutProfileLoading) CommitFlyoutOptionValue(profile, entry, value);
        }
        Control input;
        ComboBox? aspect = null;
        Action<string> sync;
        var comboStyle = (Style)Resources["FpComboStyle"];
        switch (option.Kind.ToLowerInvariant())
        {
            case "toggle":
                var toggle = new ToggleSwitch
                {
                    MinWidth = 0, OnContent = "", OffContent = "", IsOn = IsFlyoutTruthy(currentValue),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                toggle.Toggled += (_, _) =>
                {
                    if (_flyoutProfileLoading) return;
                    SoundRequested?.Invoke(this, "toggle");
                    Commit(FormatFlyoutToggleValue(option, toggle.IsOn));
                };
                input = toggle;
                sync = value => toggle.IsOn = IsFlyoutTruthy(value);
                break;
            case "checkbox":
                var check = new CheckBox
                {
                    MinWidth = 0, IsChecked = IsFlyoutTruthy(currentValue), HorizontalAlignment = HorizontalAlignment.Center,
                };
                check.Click += (_, _) =>
                {
                    SoundRequested?.Invoke(this, "toggle");
                    Commit(FormatFlyoutToggleValue(option, check.IsChecked == true));
                };
                input = check;
                sync = value => check.IsChecked = IsFlyoutTruthy(value);
                break;
            case "number":
                static double Number(string value) =>
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                        && double.IsFinite(number) ? number : double.NaN;
                var numberBox = new NumberBox
                {
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = option.Placeholder(locale),
                };
                if (option.Min is { } min) numberBox.Minimum = min;
                if (option.Max is { } max) numberBox.Maximum = max;
                if (option.Step is { } step && step > 0) numberBox.SmallChange = step;
                numberBox.Value = Number(currentValue);
                numberBox.ValueChanged += (_, args) =>
                {
                    if (_flyoutProfileLoading) return;
                    if (double.IsNaN(args.NewValue))
                    {
                        if (option.Nullable) Commit(string.Empty);
                        return;
                    }
                    double clamped = Math.Clamp(args.NewValue, numberBox.Minimum, numberBox.Maximum);
                    Commit(clamped.ToString("0.####", CultureInfo.InvariantCulture));
                };
                input = numberBox;
                sync = value => numberBox.Value = Number(value);
                break;
            case "select" or "radio" when option.Choices.Count > 0:
                var combo = new LauncherComboBox { Style = comboStyle, MinWidth = 0, Padding = new Thickness(7, 4, 6, 4) };
                combo.SelectionChanged += (_, _) => ToolTipService.SetToolTip(combo, (combo.SelectedItem as ComboBoxItem)?.Content);
                var choices = console ? VodkaConsolePreset.Choices(option) : option.Choices;
                foreach (var choice in choices)
                    combo.Items.Add(new ComboBoxItem { Content = choice.Label(locale), Tag = choice.Value });
                SelectByValue(combo, choices.FirstOrDefault(choice =>
                    string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase))?.Value ?? currentValue);
                if (VodkaAspectEditor.Supports(profile, option))
                {
                    aspect = VodkaAspectEditor.Attach(_access.Read, combo, _activeFlyoutRepo, locale);
                    aspect.Style = comboStyle;
                    aspect.Padding = combo.Padding;
                    aspect.MinWidth = 0;
                    aspect.GotFocus += FocusStop_GotFocus;
                    row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    row.Children.Add(new TextBlock { Text = VodkaAspectEditor.Label(locale), FontSize = 14,
                        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Resources["FpTextBrush"] });
                    Grid.SetColumn(aspect, 1);
                    row.Children.Add(aspect);
                }
                combo.SelectionChanged += (_, _) =>
                {
                    if (_flyoutProfileLoading || combo.SelectedItem is not ComboBoxItem { Tag: string value }) return;
                    if (option.Kind == "radio") SoundRequested?.Invoke(this, "select");
                    Commit(value);
                };
                input = combo;
                sync = value => SelectByValue(combo, value);
                break;
            default:
                var box = new TextBox { Text = currentValue, PlaceholderText = option.Placeholder(locale),
                    MinWidth = 0, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Stretch };
                box.LostFocus += (_, _) => Commit(box.Text.Trim());
                input = box;
                sync = value => box.Text = value;
                break;
        }

        input.VerticalAlignment = VerticalAlignment.Center;
        input.GotFocus += FocusStop_GotFocus;
        AutomationProperties.SetAutomationId(input, aspect is null ? $"ParamsFlyoutOption_{option.Key}" : "PortOption_resolution");
        AutomationProperties.SetName(input, label);
        AutomationProperties.SetHelpText(input, desc);
        Grid.SetColumn(input, 1);
        Grid.SetColumn(reset, 2);
        FrameworkElement heading = labels;
        if (GameSettingPins.CanPin(profile, option))
        {
            string repo = _activeFlyoutRepo;
            heading = _gameControls.Attach(labels, repo, profile, option, label, Text,
                () => LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                    _access.Current.PortProfileValuesFor(repo), _flyoutSettingsIni, _flyoutControlsIni),
                (Style)Resources["FpActionStyle"], (Brush)Resources["FpAccentStrongBrush"],
                (Brush)Resources["FpMutedBrush"], animate, () => IsCurrentFlyoutProfile(profile) && repo == _activeFlyoutRepo,
                PinsChanged, out var pin, locale, () => FlyoutPins_Click(FlyoutPins, new RoutedEventArgs()));
            pin.Button.GotFocus += FocusStop_GotFocus;
            AutomationProperties.SetAutomationId(pin.Button, "ParamsFlyoutPin_" + option.Key);
            _flyoutPins[option.Key] = pin;
        }
        foreach (FrameworkElement child in new FrameworkElement[] { heading, input, reset })
        {
            Grid.SetRow(child, aspect is null ? 0 : 1);
            row.Children.Add(child);
        }
        string search = $"{label}\n{option.Key}\n{option.TargetKey}\n{desc}" + (aspect is null ? "" : "\n" + VodkaAspectEditor.Label(locale));
        entry = new FlyoutOptionEntry(option, input, aspect, dot, reset, row, sync, search);
        reset.Click += (_, _) => ResetFlyoutOption(profile, entry);
        return entry;
    }

    private void ResetFlyoutOption(PortLaunchProfile profile, FlyoutOptionEntry entry)
    {
        if (!IsCurrentFlyoutProfile(profile) || !_flyoutBindings.Contains(entry))
            return;
        SoundRequested?.Invoke(this, "selected");
        string def = entry.Option.Nullable ? string.Empty : entry.Option.DefaultValue;
        CommitFlyoutOptionValue(profile, entry, def);
    }

    private static bool IsFlyoutTruthy(string value) =>
        value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    private static string FormatFlyoutToggleValue(PortProfileOption option, bool isOn)
    {
        if (option.Target is "ini" or "controls-ini")
        {
            string def = option.DefaultValue.Trim();
            if (def is "0" or "1")
                return isOn ? "1" : "0";
            if (def.Equals("on", StringComparison.OrdinalIgnoreCase) || def.Equals("off", StringComparison.OrdinalIgnoreCase))
                return isOn ? "on" : "off";
            return isOn ? "true" : "false";
        }
        return isOn ? "true" : "false";
    }

    private bool MatchesFlyoutSelection() =>
        string.Equals(_activeFlyoutRepo, CustomLaunch.ProfileRepo(_access.Current.Ui), StringComparison.OrdinalIgnoreCase)
        && string.Equals(_activeFlyoutVersion, _access.Current.Ui.SelectedVersion, StringComparison.OrdinalIgnoreCase);

    private bool IsCurrentFlyoutProfile(PortLaunchProfile profile) =>
        _isOpen && !_isClosing && !_flyoutProfileLoading && ReferenceEquals(profile, _activeFlyoutProfile)
        && MatchesFlyoutSelection()
        && string.Equals(_activeFlyoutInstallDir, FlyoutInstallDir(_activeFlyoutRepo), StringComparison.OrdinalIgnoreCase);

    private void CommitFlyoutOptionValue(PortLaunchProfile profile, FlyoutOptionEntry entry, string newValue)
    {
        // LostFocus / SelectionChanged can arrive after a search, palette or catalog rebuild.
        if (!IsCurrentFlyoutProfile(profile) || !_flyoutBindings.Contains(entry))
            return;
        PortProfileOption option = entry.Option;
        string target = option.Target.ToLowerInvariant();
        var settings = _access.Current;
        bool vodkaConsole = VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, option);
        string Effective()
        {
            string value = LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                settings.PortProfileValuesFor(_activeFlyoutRepo), _flyoutSettingsIni, _flyoutControlsIni);
            return vodkaConsole ? VodkaConsolePreset.DisplayValue(value, _flyoutSettingsIni) : value;
        }
        if (_gameControls.ReadOnly(option) || (_access.Game.IsRunning && vodkaConsole)
            || string.Equals(newValue, Effective(), StringComparison.Ordinal)) return;
        if (_gameControls.EditPin(_activeFlyoutRepo, profile, option, newValue) is bool pinned)
        {
            PinsChanged(pinned);
            return;
        }

        string error;
        bool saved;
        if (vodkaConsole)
        {
            saved = VodkaConsoleEditor.TrySave(_access, _activeFlyoutRepo, profile, option, newValue,
                _activeFlyoutInstallDir, ref _flyoutSettingsIni, out error);
        }
        else if (target is "ini" or "controls-ini")
        {
            saved = FlyoutIniEdit.TrySave(profile, option, newValue, _activeFlyoutInstallDir,
                ref _flyoutSettingsIni, ref _flyoutControlsIni, out error);
        }
        else
        {
            bool isDefault = LauncherPortProfiles.IsBooleanKind(option.Kind)
                ? IsFlyoutTruthy(newValue) == IsFlyoutTruthy(option.DefaultValue)
                : string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase)
                  || (option.Nullable && string.IsNullOrWhiteSpace(newValue));
            saved = _access.Profiles.SetProfileValue(_activeFlyoutRepo, option.Key, isDefault ? null : newValue);
            error = System.IO.Path.GetFileName(LauncherPaths.SettingsFile);

            if (saved && target == "sidecar-ini")
            {
                var installed = _access.Current.FindInstalled(_activeFlyoutRepo);
                if (installed is not null)
                {
                    LauncherPortProfiles.SyncSidecars(profile, settings.PortProfileValuesFor(_activeFlyoutRepo),
                        installed.PortDir, LauncherPaths.DataDir, settings.GameDir);
                }
            }
        }

        _flyoutProfileLoading = true;
        try
        {
            string actual = Effective();
            entry.SyncControl(actual);
            RefreshFlyoutDependsOn(profile);
            UpdateFlyoutResults(profile);
            // LostFocus can fail just before the Apply click. Keep the error visible
            // until a successful edit; Close, Back and Esc remain available.
            ApplyButton.IsEnabled = saved;
            ApplyButton.Opacity = saved ? 1 : 0.5;
            ApplyHint.Text = saved ? FlyoutHint
                : string.Format(CultureInfo.CurrentCulture, Text("portProfileSaveFailedFormat"), error);
        }
        finally { _flyoutProfileLoading = false; }
        RefreshGraphicsTierCard();
        if (saved)
            ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFlyoutDependsOn(PortLaunchProfile profile)
    {
        var stored = _access.Current.PortProfileValuesFor(_activeFlyoutRepo);
        string Lookup(string key)
        {
            PortProfileOption? opt = profile.FindOption(key);
            if (opt is null)
                return stored.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return LauncherPortProfiles.ResolveEffectiveValue(profile, opt, stored, _flyoutSettingsIni, _flyoutControlsIni);
        }

        string? iniName = profile.Storage.SettingsIni is not null
            ? System.IO.Path.GetFileName(LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: _activeFlyoutInstallDir))
            : null;
        _gameControls.Summary(FlyoutPinNote, FlyoutPins, FlyoutPinCount, _activeFlyoutRepo, profile, FlyoutLocale(), Text, iniName);
        foreach (FlyoutOptionEntry entry in _flyoutBindings)
        {
            bool readOnly = _gameControls.ReadOnly(entry.Option) || (_access.Game.IsRunning
                && VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, entry.Option));
            bool enabled = !readOnly && LauncherPortProfiles.EvaluateCondition(entry.Option.DependsOn, Lookup);
            entry.ResetButton.IsEnabled = !readOnly;
            if (entry.Aspect is { } aspect) aspect.IsEnabled = enabled;
            if (_flyoutPins.TryGetValue(entry.Option.Key, out var pin))
            {
                pin.Refresh();
                if (!enabled && GameSettingPins.PinnedValue(profile, entry.Option, stored) is null)
                    pin.Button.IsEnabled = false;
            }
            entry.InputControl.IsEnabled = enabled;
        }
    }

    private Control[] BuildProfileFocusStops()
    {
        var stops = new List<Control>();
        if (FlyoutPins.Visibility == Visibility.Visible && FlyoutPins.IsEnabled) stops.Add(FlyoutPins);
        stops.AddRange([FlyoutWorkshop, FlyoutShare, FlyoutFullButton, CloseButton, FlyoutCategory, FlyoutSearch, FlyoutModifiedOnly]);
        if (GraphicsTierCard.Visibility == Visibility.Visible)
            stops.AddRange([GraphicsTierSlider, GraphicsTierApplyButton]);
        if (_flyoutEditor is { HasResults: true } editor)
        {
            bool Visible(Control control)
            {
                for (DependencyObject? current = control; current is not null; current = VisualTreeHelper.GetParent(current))
                {
                    if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
                    if (ReferenceEquals(current, editor.Root)) return true;
                }
                return false;
            }
            stops.AddRange(editor.FocusStops.Where(Visible));
        }
        foreach (var entry in _flyoutBindings)
        {
            if (entry.Row.Visibility != Visibility.Visible) continue;
            if (entry.Aspect is not null) stops.Add(entry.Aspect);
            if (_flyoutPins.TryGetValue(entry.Option.Key, out var pin)) stops.Add(pin.Button);
            stops.Add(entry.InputControl);
            stops.Add(entry.ResetButton);
        }
        if (FlyoutEmpty.Visibility == Visibility.Visible) stops.Add(FlyoutShowAll);
        stops.Add(ApplyButton);
        return [.. stops];
    }
}
