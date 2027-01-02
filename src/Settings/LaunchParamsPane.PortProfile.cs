using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// 专项端口配置档的 JSON 驱动动态子页渲染器：
/// 根据 <see cref="PortLaunchProfile"/> 自动生成顶卡、自适应分段子页导航、
/// 各类选项控件（select / toggle / number / text / path / keybinds）、
/// 支持在每个分类中按关键词和修改状态筛选，以及双向磁盘同步。
/// 未命中任何配置档的仓库不走这里，经典界面保持 100% 不变。
/// </summary>
public sealed partial class LaunchParamsPane
{
    private sealed class OptionBinding
    {
        internal required PortProfileOption Option { get; init; }
        internal required FrameworkElement RowRoot { get; init; }
        internal required FrameworkElement InputControl { get; init; }
        internal Ellipse? ModifiedDot { get; init; }
        internal Button? ResetButton { get; init; }
        internal TextBlock? ChoiceHintText { get; init; }
        internal ComboBox? Aspect { get; init; }
        internal required Action<string> SyncControl { get; init; }
    }

    private sealed class SearchableOptionEntry
    {
        internal required PortProfileOption Option { get; init; }
        internal required OptionBinding Binding { get; init; }
        internal required FrameworkElement Container { get; init; }
        internal required string SearchText { get; init; }
        internal required Border Divider { get; init; }
    }

    private sealed class SearchableSectionEntry
    {
        internal required Border Card { get; init; }
        internal required StackPanel Body { get; init; }
        internal required bool InitiallyExpanded { get; init; }
        internal Button? Expander { get; init; }
        internal required string SectionId { get; init; }
        internal required List<SearchableOptionEntry> Items { get; init; }
    }

    private readonly Dictionary<string, GameSettingControls.PinControl> _pinButtons = new(StringComparer.OrdinalIgnoreCase);

    private void SessionChanged()
    {
        if (_activeProfile is null || IsPageActive?.Invoke() == false) return;
        if (_access.Game.IsRunning)
        {
            RefreshDependsOnStates();
            _activeFilter?.Invoke();
        }
        else Refresh();
    }

    private void PinsChanged(bool saved)
    {
        Refresh();
        if (saved) ProfileSyncStatusText.Visibility = Visibility.Collapsed;
        else SetProfileSyncStatus(_loc("gamePinSaveError"));
        SoundRequested?.Invoke(this, "selected");
    }

    private async void ProfilePins_Click(object sender, RoutedEventArgs args)
    {
        if (_activeProfile is not { } profile || XamlRoot is null) return;
        string repo = _activeRepo;
        var result = await _gameControls.ManageAsync(XamlRoot, DialogTheme, repo, profile, CurrentLocale, _loc,
            () => IsLoaded && _activeProfile == profile && repo == CustomLaunch.ProfileRepo(_access.Current.Ui));
        if (result is bool saved) PinsChanged(saved);
    }

    private PortLaunchProfile? _activeProfile;
    private string _activeRepo = string.Empty;
    private string _activeProfilePageId = string.Empty;
    private PortIniDocument? _settingsIni;
    private ControlsIniDocument? _controlsIni;
    private bool _profileLoading;
    private bool _profileExtrasExpanded;
    private string _advancedSearchQuery = string.Empty;
    private bool _advancedModifiedOnly;
    private bool _profileMotion;
    private int _cloudProfileRefreshInFlight;

    private readonly Dictionary<string, bool> _sectionExpandedState = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FullProfileTab> _subPageTabs = [];
    private readonly List<OptionBinding> _activeOptionBindings = [];
    private readonly List<ComboBox> _profileComboBoxes = [];
    private readonly List<Control> _subPageFocusStops = [];
    private readonly List<SearchableSectionEntry> _searchableSections = [];

    private Border? _searchableEmptyCard;
    private Button? _searchableResetAllButton;
    private Button? _modifiedFilterButton;
    private TextBlock? _optionCountLabel;
    private Grid? _filterBar;
    private TextBox? _filterSearch;
    private Action? _activeFilter;

    internal event Action<string>? QuickSettingsRequested;
    internal event EventHandler? SharePresetRequested;
    internal Button SharePresetButton => ProfileShareButton;

    private void ProfileQuick_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || args.Handled) return;
        args.Handled = true;
        ProfileQuick_Click(sender, args);
    }

    private void ProfileQuick_Click(object sender, RoutedEventArgs args)
    {
        if (_activeProfile is null || IsCapturingKeybind || Visibility != Visibility.Visible) return;
        QuickSettingsRequested?.Invoke(_activeProfilePageId);
    }

    private void ProfileShare_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || args.Handled) return;
        args.Handled = true;
        ProfileShare_Click(sender, args);
    }

    private void ProfileShare_Click(object sender, RoutedEventArgs args)
    {
        if (_activeProfile is null || IsCapturingKeybind || Visibility != Visibility.Visible) return;
        SharePresetRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyPortProfileLocalization()
    {
        ProfileQuickText.Text = TextOr("paramsFlyoutOpenQuick", "打开快调");
        ToolTipService.SetToolTip(ProfileQuickButton, ProfileQuickText.Text);
        AutomationProperties.SetName(ProfileQuickButton, ProfileQuickText.Text);
        string recommendLabel = TextOr("portProfileRecommendGraphics", CurrentLocale switch
        {
            "zh-Hant" => "推薦畫質",
            "en" => "Graphics advice",
            "ja" => "推奨画質",
            _ => "推荐画质",
        });
        ProfileRecommendText.Text = recommendLabel;
        ToolTipService.SetToolTip(ProfileRecommendButton, TextOr("portProfileRecommendGraphicsTooltip", CurrentLocale switch
        {
            "zh-Hant" => "依本機顯示卡向主站查詢建議畫質設定",
            "en" => "Check recommended graphics settings for your GPU",
            "ja" => "お使いの GPU におすすめの画質設定を確認",
            _ => "按本机显卡向主站查询建议画质设置",
        }));
        AutomationProperties.SetName(ProfileRecommendButton, recommendLabel);
        ProfileReloadText.Text = TextOr("portProfileReload", "刷新配置");
        ProfileOpenDirText.Text = TextOr("portProfileOpenDir", "配置目录");
        ProfileShareText.Text = TextOr("workshopPresetShare", "分享至创意工坊");
        ToolTipService.SetToolTip(ProfileShareButton, ProfileShareText.Text);
        AutomationProperties.SetName(ProfileShareButton, ProfileShareText.Text);
        ToolTipService.SetToolTip(ProfileReloadButton, TextOr("portProfileReloadTooltip", "从磁盘重新读取配置文件（同步游戏内修改）"));
        ToolTipService.SetToolTip(ProfileOpenDirButton, TextOr("portProfileOpenDirTooltip", "在资源管理器中打开端口配置文件目录"));
        AutomationProperties.SetName(ProfileReloadButton, ProfileReloadText.Text);
        AutomationProperties.SetName(ProfileOpenDirButton, ProfileOpenDirText.Text);

        ProfileExtrasToggleTitle.Text = TextOr("portProfileCustomExtrasTitle", "自定义附加开关与命令行参数");
        ProfileExtrasToggleHint.Text = TextOr("portProfileCustomExtrasHint", "可选添加自定义 --set 键值与额外启动参数");
        AutomationProperties.SetName(ProfileExtrasToggleButton, ProfileExtrasToggleTitle.Text);
    }

    private PortLaunchProfile? ResolveCurrentProfile(bool forSearch = false)
    {
        var settings = _access.Current;
        string repo = CustomLaunch.ProfileRepo(settings.Ui);
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return null;
        if (settings.Ui.SelectedRepo == LauncherLocalRepository.Id)
            return forSearch
                ? LauncherPortProfiles.FindById(CustomLaunch.WingVInProfile, LauncherPortProfiles.ProfilesForSearch)
                : LauncherPortProfiles.FindById(CustomLaunch.WingVInProfile);

        if (forSearch && _activeProfile is not null && _activeRepo == repo && _renderedVersion == settings.Ui.SelectedVersion)
            return _activeProfile;

        var installed = settings.FindInstalled(repo);
        var catalog = _repos.Current ?? _optionCatalog;
        if (!forSearch) _optionCatalog = catalog;
        var record = catalog?.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = installed?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.LatestCompatible;

        return forSearch
            ? LauncherPortProfiles.ResolveForRepo(repo, LauncherPortProfiles.ProfilesForSearch, version, record)
            : LauncherPortProfiles.ResolveForRepo(repo, version, record, installed?.PortDir);
    }

    private void RefreshPortProfileMode(PortLaunchProfile? profile, string repo)
    {
        TriggerCloudProfileRefresh(force: false);
        bool local = profile is not null && _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id;
        PictureCard.Visibility = ProfileRecommendButton.Visibility = ProfileShareButton.Visibility =
            local ? Visibility.Collapsed : Visibility.Visible;
        if (profile is null)
        {
            CancelPendingProfileRows();
            _renderedPage = null;
            CancelKeybindCapture(playSound: false);
            _activeProfile = null;
            _activeRepo = repo;
            _settingsIni = null;
            _controlsIni = null;
            _subPageTabs.Clear();
            SubPageNavRows.Children.Clear();
            _activeOptionBindings.Clear();
            _pinButtons.Clear();
            _profileComboBoxes.Clear();
            _subPageFocusStops.Clear();
            _searchableSections.Clear();
            _activeFilter = null;
            SubPageContentHost.Children.Clear();
            ClearKeybindEditor();

            PortProfileHost.Visibility = Visibility.Collapsed;
            ClassicHeaderHost.Visibility = Visibility.Visible;
            ProfileExtrasToggleButton.Visibility = Visibility.Collapsed;
            ExtraSetsCard.Visibility = Visibility.Visible;
            ExtraArgsCard.Visibility = Visibility.Visible;
            return;
        }

        bool sameLayout = ReferenceEquals(_activeProfile, profile) && _activeRepo == repo
            && _renderedLocale == CurrentLocale && _renderedRounded == _rounded;
        bool profileChanged = _activeProfile is null
            || !string.Equals(_activeProfile.Id, profile.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_activeRepo, repo, StringComparison.OrdinalIgnoreCase);

        if (profileChanged)
        {
            CancelKeybindCapture(playSound: false);
            _advancedSearchQuery = string.Empty;
            _advancedModifiedOnly = false;
            _sectionExpandedState.Clear();
            ProfileSyncStatusText.Text = string.Empty;
            ProfileSyncStatusText.Visibility = Visibility.Collapsed;
        }

        _activeProfile = profile;
        _activeRepo = repo;

        // 每次 Refresh 都从磁盘重新读取最新 settings.ini / bindings.ini / controls.ini，保证游戏内修改立刻双向回显。
        string? installDir = CurrentProfileInstallDir();
        _settingsIni = LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
        _controlsIni = LauncherControlsIni.Load(profile, installDir: installDir);

        PortProfileHost.Visibility = Visibility.Visible;
        // Keep the local argument editor and its pass-through switch reachable.
        ClassicHeaderHost.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        ProfileExtrasToggleButton.Visibility = !local || _access.Current.Ui.CustomRepositoryPassLaunchParams
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyProfileExtrasVisibility();

        if (profile.Pages.Count == 0)
        {
            _activeProfilePageId = string.Empty;
        }
        else if (string.IsNullOrEmpty(_activeProfilePageId)
                 || !profile.Pages.Any(p => string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase)))
        {
            _advancedModifiedOnly = false;
            _advancedSearchQuery = string.Empty;
            _activeProfilePageId = profile.Pages[0].Id;
        }

        UpdateProfileHeader(profile, repo);
        if (sameLayout && _subPageTabs.Count == profile.Pages.Count)
            UpdateSubPageNavVisuals();
        else
        {
            _renderedPage = null;
            RebuildSubPageNav(profile);
        }
        RenderActiveSubPage();
        UpdatePortProfileResponsiveLayout();
    }

    private void UpdateProfileHeader(PortLaunchProfile profile, string repo)
    {
        string locale = CurrentLocale;

        string details = string.Join("\n", new[] { profile.Title(locale), profile.Description(locale) }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        ToolTipService.SetToolTip(ProfileRepoMetaText, details.Length > 0 ? details : null);
        AutomationProperties.SetHelpText(ProfileRepoMetaText, details);

        var settings = _access.Current;
        var installed = settings.Ui.SelectedRepo == LauncherLocalRepository.Id ? null : settings.FindInstalled(repo);
        string version = settings.Ui.SelectedVersion.Length > 0
            ? settings.Ui.SelectedVersion
            : installed?.Version ?? string.Empty;
        ProfileRepoMetaText.Text = version.Length > 0 ? $"{repo} · {version}" : repo;
    }

    private void UpdatePortProfileResponsiveLayout()
    {
        if (_activeProfile is null)
            return;

        double width = ActualWidth;
        ProfileQuickText.Visibility = width >= 465 ? Visibility.Visible : Visibility.Collapsed;
        ProfileShareText.Visibility = width >= 625 ? Visibility.Visible : Visibility.Collapsed;
        ProfileRecommendText.Visibility = width >= 760 ? Visibility.Visible : Visibility.Collapsed;
        ProfileReloadText.Visibility = ProfileOpenDirText.Visibility =
            width >= 960 ? Visibility.Visible : Visibility.Collapsed;
        if (_filterBar is null || _filterSearch is null) return;
        bool narrow = width is > 0 and < 470;
        Grid.SetRow(_filterSearch, narrow ? 1 : 0);
        Grid.SetColumnSpan(_filterSearch, narrow ? 3 : 1);
        _filterBar.RowSpacing = narrow ? 6 : 0;
    }

    private void RebuildSubPageNav(PortLaunchProfile profile)
    {
        SubPageNavRows.Children.Clear();
        _subPageTabs.Clear();
        SubPageNavCard.Visibility = profile.Pages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (profile.Pages.Count == 0) return;

        foreach (PortProfilePage page in profile.Pages)
        {
            string? shortTitle = profile.Id is "vodka" or "vodka-08" or "vodka-09" or "vodka-rdna"
                && page.Id is "graphics" or "upscaling" or "engine" or "untested" or "keybinds"
                ? TextOr("gameTab_" + page.Id, page.Title(CurrentLocale)) : null;
            var tab = new FullProfileTab(page, CurrentLocale, Resources, _profileMotion, shortTitle);
            tab.Button.Click += SubPageTab_Click;
            tab.Button.KeyDown += (_, args) =>
            {
                if (args.Handled || args.Key != VirtualKey.Enter) return;
                args.Handled = true;
                SubPageTab_Click(tab.Button, args);
            };
            _subPageTabs.Add(tab);
        }
        UpdateSubPageNavVisuals();
        SubPageNavRows.Children.Add(FullProfileTab.CreateStrip(_subPageTabs.ToArray()));
    }

    private void SubPageTab_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string pageId } || _activeProfile is null)
            return;
        if (string.Equals(_activeProfilePageId, pageId, StringComparison.OrdinalIgnoreCase)) return;
        SoundRequested?.Invoke(this, "select");
        SelectProfilePage(pageId);
    }

    internal void PrepareProfilePage(string pageId)
    {
        CancelKeybindCapture(playSound: false);
        _advancedSearchQuery = string.Empty;
        _advancedModifiedOnly = false;
        _activeProfilePageId = pageId;
        Scroller.ChangeView(null, 0, null, true);
    }

    private void SelectProfilePage(string pageId, bool scrollToTop = true)
    {
        if (_activeProfile is null || !_activeProfile.Pages.Any(page =>
            string.Equals(page.Id, pageId, StringComparison.OrdinalIgnoreCase))) return;
        CancelKeybindCapture(playSound: false);
        _advancedSearchQuery = string.Empty;
        _advancedModifiedOnly = false;
        _activeProfilePageId = pageId;
        UpdateSubPageNavVisuals();
        RenderActiveSubPage();
        UpdatePortProfileResponsiveLayout();
        if (scrollToTop) Scroller.ChangeView(null, 0, null, disableAnimation: !_profileMotion);
    }

    private void UpdateSubPageNavVisuals()
    {
        if (_activeProfile is null || _subPageTabs.Count == 0)
            return;

        var stored = _access.Current.PortProfileValuesFor(_activeRepo);
        foreach (var tab in _subPageTabs)
            tab.Update(_activeProfilePageId, CountPageModified(_activeProfile, tab.Page, stored),
                TextOr("portProfileModifiedBadge", "已修改"));
    }

    private int CountPageModified(PortLaunchProfile profile, PortProfilePage page,
        IReadOnlyDictionary<string, string> stored)
    {
        int count = LauncherPortProfiles.CountModified(profile, page, stored, _settingsIni, _controlsIni);
        if (ShouldRenderAsKeybindsPage(profile, page) && profile.KeybindSchema is { } schema)
        {
            var seenKeys = new HashSet<string>(
                page.Sections.SelectMany(s => s.Options).Select(o => o.Key),
                StringComparer.OrdinalIgnoreCase);

            foreach (PortProfileOption setting in schema.Settings)
            {
                if (seenKeys.Add(setting.Key)
                    && LauncherPortProfiles.IsModified(profile, setting, stored, _settingsIni, _controlsIni))
                {
                    count += 1;
                }
            }

            if (_controlsIni != null)
            {
                var bindings = new KeybindAssignments(profile, _controlsIni);
                count += schema.Groups.Sum(g => g.Actions.Count(bindings.IsModified));
            }
        }
        return count;
    }

    private void RenderActiveSubPage()
    {
        CancelKeybindCapture(playSound: false);
        var page = _activeProfile?.Pages.FirstOrDefault(p =>
            string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase))
            ?? _activeProfile?.Pages.FirstOrDefault();
        if (_activeProfile is not null && page is not null && ReferenceEquals(page, _renderedPage)
            && _renderedVersion == _access.Current.Ui.SelectedVersion
            && _renderedInstallDir == CurrentProfileInstallDir())
        {
            SyncRenderedRows(_activeProfile);
            return;
        }
        CancelPendingProfileRows();
        _renderedPage = null;
        SubPageContentHost.Children.Clear();
        _pinButtons.Clear();
        _activeOptionBindings.Clear();
        _profileComboBoxes.Clear();
        _subPageFocusStops.Clear();
        _searchableSections.Clear();
        _activeFilter = null;
        ClearKeybindEditor();
        _searchableEmptyCard = null;
        _searchableResetAllButton = null;
        _modifiedFilterButton = null;
        _optionCountLabel = null;
        _filterBar = null;
        _filterSearch = null;

        if (_activeProfile is null || page is null)
            return;

        _renderedLocale = CurrentLocale;
        _renderedRounded = _rounded;
        _renderedVersion = _access.Current.Ui.SelectedVersion;
        _renderedInstallDir = CurrentProfileInstallDir();
        _profileLoading = true;
        try
        {
            if (ShouldRenderAsKeybindsPage(_activeProfile, page))
            {
                RenderKeybindsPage(_activeProfile, page);
            }
            else
            {
                _renderedPage = page;
                RenderSearchablePage(_activeProfile, page);
            }
        }
        finally
        {
            _profileLoading = false;
        }

        RefreshDependsOnStates();
        LauncherCornerStyle.Sweep(SubPageContentHost, _rounded);
    }

    internal static bool ShouldRenderAsKeybindsPage(PortLaunchProfile profile, PortProfilePage page)
    {
        if (profile.KeybindSchema is null)
            return false;
        if (page.Sections.Any(section => section.Options.Any(option =>
                string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }
        return page.Id.Equals("keybinds", StringComparison.OrdinalIgnoreCase)
            || page.Id.Equals("controls", StringComparison.OrdinalIgnoreCase);
    }

    private OptionBinding BuildOptionRow(PortLaunchProfile profile, PortProfileOption option, string locale, bool showIniKey)
    {
        var stored = _access.Current.PortProfileValuesFor(_activeRepo);
        string currentValue = LauncherPortProfiles.ResolveEffectiveValue(profile, option, stored, _settingsIni, _controlsIni);
        bool modified = LauncherPortProfiles.IsModified(profile, option, stored, _settingsIni, _controlsIni);

        string label = option.Label(locale);
        bool vodkaConsole = VodkaConsolePreset.Supports(_activeRepo, profile, option);
        if (vodkaConsole)
            currentValue = VodkaConsolePreset.DisplayValue(currentValue, _settingsIni);
        string description = vodkaConsole ? VodkaConsolePreset.Hint(locale) : option.Description(locale);

        var modifiedDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = (Brush)Resources["PaneAccentBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = modified && !GameSettingPins.CanPin(profile, option) ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAccessibilityView(modifiedDot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        ToolTipService.SetToolTip(modifiedDot, TextOr("portProfileModifiedBadge", "已修改"));

        var resetButton = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            MinHeight = 30,
            MinWidth = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = (Brush)Resources["PaneAccentBrush"],
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = modified ? Visibility.Visible : Visibility.Collapsed,
            Content = new FontIcon
            {
                Glyph = "\uE7A7",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
            },
        };
        string resetTip = TextOr("portProfileResetItem", "重置为默认");
        ToolTipService.SetToolTip(resetButton, resetTip);
        AutomationProperties.SetAutomationId(resetButton, $"PortOptionReset_{option.Key}");
        AutomationProperties.SetName(resetButton, $"{label} · {resetTip}");

        FrameworkElement headerBlock = BuildOptionHeader(option, label, description, modifiedDot, showIniKey);
        if (GameSettingPins.CanPin(profile, option))
        {
            string repo = _activeRepo;
            headerBlock = _gameControls.Attach(headerBlock, repo, profile, option, label, _loc,
                () => LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                    _access.Current.PortProfileValuesFor(repo), _settingsIni, _controlsIni),
                (Style)Resources["PaneSecondaryButtonStyle"], (Brush)Resources["PaneAccentBrush"],
                (Brush)Resources["PaneMutedBrush"], _profileMotion,
                () => profile == _activeProfile && repo == CustomLaunch.ProfileRepo(_access.Current.Ui),
                PinsChanged, out var pin, CurrentLocale, () => ProfilePins_Click(ProfilePins, new RoutedEventArgs()));
            AutomationProperties.SetAutomationId(pin.Button, "PortOptionPin_" + option.Key);
            _pinButtons[option.Key] = pin;
            _subPageFocusStops.Add(pin.Button);
        }

        string kind = option.Kind.ToLowerInvariant();
        if (kind == "toggle")
        {
            var toggle = new ToggleSwitch
            {
                IsOn = LauncherPortProfiles.IsTruthy(currentValue),
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(toggle, $"PortOption_{option.Key}");
            AutomationProperties.SetName(toggle, label);

            toggle.HorizontalAlignment = HorizontalAlignment.Center;
            var rowGrid = FullField(headerBlock, toggle, resetButton);

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowGrid,
                InputControl = toggle,
                ModifiedDot = modifiedDot,
                ResetButton = resetButton,
                SyncControl = val => toggle.IsOn = LauncherPortProfiles.IsTruthy(val),
            };

            toggle.Toggled += (_, _) =>
            {
                if (_profileLoading)
                    return;
                SoundRequested?.Invoke(this, "toggle");
                string encoded = EncodeToggleValue(option, toggle.IsOn);
                CommitOptionValue(profile, binding, encoded);
            };
            resetButton.Click += (_, _) => ResetOptionToDefault(profile, binding);
            _subPageFocusStops.Add(toggle);
            return binding;
        }

        if (kind == "checkbox")
        {
            var checkBox = new CheckBox
            {
                IsChecked = LauncherPortProfiles.IsTruthy(currentValue),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(checkBox, $"PortOption_{option.Key}");
            AutomationProperties.SetName(checkBox, label);

            checkBox.HorizontalAlignment = HorizontalAlignment.Center;
            var rowGrid = FullField(headerBlock, checkBox, resetButton);

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowGrid,
                InputControl = checkBox,
                ModifiedDot = modifiedDot,
                ResetButton = resetButton,
                SyncControl = val => checkBox.IsChecked = LauncherPortProfiles.IsTruthy(val),
            };

            checkBox.Click += (_, _) =>
            {
                if (_profileLoading)
                    return;
                SoundRequested?.Invoke(this, "toggle");
                string encoded = EncodeToggleValue(option, checkBox.IsChecked == true);
                CommitOptionValue(profile, binding, encoded);
            };
            resetButton.Click += (_, _) => ResetOptionToDefault(profile, binding);
            _subPageFocusStops.Add(checkBox);
            return binding;
        }

        var rowStack = new StackPanel { Spacing = 5 };
        if (kind == "radio" && option.Choices.Count > 0)
        {
            bool horizontal = string.Equals(option.Layout, "horizontal", StringComparison.OrdinalIgnoreCase)
                || (option.Layout.Length == 0 && option.Choices.Count <= 3
                    && option.Choices.All(c => c.Label(locale).Length <= 18));
            var radios = new RadioButtons
            {
                MaxColumns = horizontal ? Math.Max(1, option.Choices.Count) : 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(radios, $"PortOption_{option.Key}");
            AutomationProperties.SetName(radios, label);

            string defaultSuffix = TextOr("portProfileDefaultSuffix", "（默认）");
            foreach (PortProfileChoice choice in option.Choices)
            {
                string choiceLabel = choice.Label(locale);
                bool isDefault = string.Equals(choice.Value, option.DefaultValue, StringComparison.OrdinalIgnoreCase);
                string display = isDefault
                    && !choiceLabel.Contains("默认", StringComparison.Ordinal)
                    && !choiceLabel.Contains("預設", StringComparison.Ordinal)
                    && !choiceLabel.Contains("Default", StringComparison.OrdinalIgnoreCase)
                    && !choiceLabel.Contains("デフォルト", StringComparison.Ordinal)
                    ? choiceLabel + defaultSuffix
                    : choiceLabel;
                radios.Items.Add(new RadioButton
                {
                    Content = display,
                    Tag = choice.Value,
                    Foreground = (Brush)Resources["PaneTextBrush"],
                    FontSize = 12.5,
                    MinWidth = 0,
                });
            }

            SelectRadioTag(radios, currentValue, option.DefaultValue);

            var choiceHint = new TextBlock
            {
                Style = (Style)Resources["PaneHintStyle"],
                Visibility = Visibility.Collapsed,
            };
            UpdateChoiceHint(option, currentValue, locale, choiceHint);

            rowStack.Children.Add(FullField(headerBlock, radios, resetButton, wideInput: true));
            rowStack.Children.Add(choiceHint);

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowStack,
                InputControl = radios,
                ModifiedDot = modifiedDot,
                ResetButton = resetButton,
                ChoiceHintText = choiceHint,
                SyncControl = val =>
                {
                    SelectRadioTag(radios, val, option.DefaultValue);
                    UpdateChoiceHint(option, val, locale, choiceHint);
                },
            };

            radios.SelectionChanged += (_, _) =>
            {
                if (_profileLoading)
                    return;
                if (radios.SelectedItem is RadioButton { Tag: string tag })
                {
                    SoundRequested?.Invoke(this, "select");
                    UpdateChoiceHint(option, tag, locale, choiceHint);
                    CommitOptionValue(profile, binding, tag);
                }
            };
            resetButton.Click += (_, _) => ResetOptionToDefault(profile, binding);
            _subPageFocusStops.Add(radios);
            return binding;
        }

        if (kind == "select")
        {
            var combo = new LauncherComboBox
            {
                FontSize = 12.5,
                Padding = new Thickness(8, 4, 6, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(combo, $"PortOption_{option.Key}");
            AutomationProperties.SetName(combo, label);

            string defaultSuffix = TextOr("portProfileDefaultSuffix", "（默认）");
            var choices = vodkaConsole ? VodkaConsolePreset.Choices(option) : option.Choices;
            foreach (PortProfileChoice choice in choices)
            {
                string choiceLabel = choice.Label(locale);
                bool isDefault = string.Equals(choice.Value, option.DefaultValue, StringComparison.OrdinalIgnoreCase);
                string display = isDefault
                    && !choiceLabel.Contains("默认", StringComparison.Ordinal)
                    && !choiceLabel.Contains("預設", StringComparison.Ordinal)
                    && !choiceLabel.Contains("Default", StringComparison.OrdinalIgnoreCase)
                    && !choiceLabel.Contains("デフォルト", StringComparison.Ordinal)
                    ? choiceLabel + defaultSuffix
                    : choiceLabel;
                combo.Items.Add(new ComboBoxItem { Content = display, Tag = choice.Value });
            }

            SelectComboTag(combo, currentValue, option.DefaultValue);
            void ShowSelectedValue() => ToolTipService.SetToolTip(combo, (combo.SelectedItem as ComboBoxItem)?.Content);
            ShowSelectedValue();
            combo.SelectionChanged += (_, _) => ShowSelectedValue();
            ComboBox? aspect = null;
            if (VodkaAspectEditor.Supports(profile, option))
            {
                aspect = VodkaAspectEditor.Attach(_access.Read, combo, _activeRepo, locale);
                rowStack.Spacing = 12;
                rowStack.Children.Add(FullField(new TextBlock
                {
                    Text = VodkaAspectEditor.Label(locale),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)Resources["PaneTextBrush"],
                    TextWrapping = TextWrapping.Wrap,
                }, aspect));
                aspect.Padding = combo.Padding;
                rowStack.Children.Add(new Border { Height = 1, Background = (Brush)Resources["PaneLineBrush"], Opacity = 0.5 });
                _profileComboBoxes.Add(aspect);
                _subPageFocusStops.Add(aspect);
            }

            var choiceHint = new TextBlock
            {
                Style = (Style)Resources["PaneHintStyle"],
                Visibility = Visibility.Collapsed,
            };
            UpdateChoiceHint(option, currentValue, locale, choiceHint);

            rowStack.Children.Add(FullField(headerBlock, combo, resetButton));
            rowStack.Children.Add(choiceHint);

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowStack,
                InputControl = combo,
                Aspect = aspect,
                ModifiedDot = modifiedDot,
                ResetButton = resetButton,
                ChoiceHintText = choiceHint,
                SyncControl = val =>
                {
                    SelectComboTag(combo, val, option.DefaultValue);
                    UpdateChoiceHint(option, val, locale, choiceHint);
                },
            };

            combo.SelectionChanged += (_, _) =>
            {
                if (_profileLoading)
                    return;
                if (combo.SelectedItem is ComboBoxItem { Tag: string tag })
                {
                    UpdateChoiceHint(option, tag, locale, choiceHint);
                    CommitOptionValue(profile, binding, tag);
                }
            };
            resetButton.Click += (_, _) => ResetOptionToDefault(profile, binding);
            _profileComboBoxes.Add(combo);
            _subPageFocusStops.Add(combo);
            return binding;
        }

        if (kind == "number")
        {
            var box = new NumberBox
            {
                // Inline steppers scroll and clip with the field, including inside a scaled flyout.
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            if (option.Min is { } min)
                box.Minimum = min;
            if (option.Max is { } max)
                box.Maximum = max;
            if (option.Step is { } step && step > 0)
            {
                box.SmallChange = step;
                box.LargeChange = step * 5;
            }
            string placeholder = option.Placeholder(locale);
            box.PlaceholderText = placeholder.Length > 0
                ? placeholder
                : (option.Nullable ? TextOr("portProfileAutoDefault", "自动 / 默认") : option.DefaultValue);
            AutomationProperties.SetAutomationId(box, $"PortOption_{option.Key}");
            AutomationProperties.SetName(box, label);

            ApplyNumberBoxValue(box, currentValue, option.Nullable);

            FrameworkElement numberRow;
            Button? clearBtn = null;
            if (option.Nullable)
            {
                var numGrid = new Grid { ColumnSpacing = 6 };
                numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                clearBtn = new Button
                {
                    Style = (Style)Resources["PaneSecondaryButtonStyle"],
                    Content = TextOr("portProfileClearValue", "清除"),
                    CornerRadius = new CornerRadius(_rounded ? 6 : 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = string.IsNullOrWhiteSpace(currentValue) ? Visibility.Collapsed : Visibility.Visible,
                };
                AutomationProperties.SetAutomationId(clearBtn, $"PortOptionClear_{option.Key}");
                AutomationProperties.SetName(clearBtn, $"{label} · {clearBtn.Content}");

                Grid.SetColumn(box, 0);
                Grid.SetColumn(clearBtn, 1);
                numGrid.Children.Add(box);
                numGrid.Children.Add(clearBtn);
                numberRow = numGrid;
            }
            else
            {
                numberRow = box;
            }

            rowStack.Children.Add(FullField(headerBlock, numberRow, resetButton, wideInput: option.Nullable));

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowStack,
                InputControl = box,
                ModifiedDot = modifiedDot,
                ResetButton = resetButton,
                SyncControl = val =>
                {
                    ApplyNumberBoxValue(box, val, option.Nullable);
                    if (clearBtn is not null)
                        clearBtn.Visibility = string.IsNullOrWhiteSpace(val) ? Visibility.Collapsed : Visibility.Visible;
                },
            };

            box.ValueChanged += (_, args) =>
            {
                if (_profileLoading)
                    return;
                if (double.IsNaN(args.NewValue))
                {
                    if (option.Nullable)
                    {
                        if (clearBtn is not null)
                            clearBtn.Visibility = Visibility.Collapsed;
                        CommitOptionValue(profile, binding, string.Empty);
                    }
                    return;
                }
                double clamped = args.NewValue;
                if (option.Min is { } lo) clamped = Math.Max(lo, clamped);
                if (option.Max is { } hi) clamped = Math.Min(hi, clamped);
                string formatted = FormatNumberValue(clamped, option);
                if (clearBtn is not null)
                    clearBtn.Visibility = Visibility.Visible;
                CommitOptionValue(profile, binding, formatted);
            };
            if (clearBtn is not null)
            {
                clearBtn.Click += (_, _) =>
                {
                    _profileLoading = true;
                    box.Value = double.NaN;
                    clearBtn.Visibility = Visibility.Collapsed;
                    _profileLoading = false;
                    SoundRequested?.Invoke(this, "selected");
                    CommitOptionValue(profile, binding, string.Empty);
                };
            }
            resetButton.Click += (_, _) => ResetOptionToDefault(profile, binding);
            _subPageFocusStops.Add(box);
            return binding;
        }

        // text / path
        bool isPath = kind == "path";
        var textBox = new TextBox
        {
            Text = currentValue,
            PlaceholderText = option.Placeholder(locale),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Disabled,
        };
        AutomationProperties.SetAutomationId(textBox, $"PortOption_{option.Key}");
        AutomationProperties.SetName(textBox, label);

        OptionBinding textBinding = null!;
        textBinding = new OptionBinding
        {
            Option = option,
            RowRoot = rowStack,
            InputControl = textBox,
            ModifiedDot = modifiedDot,
            ResetButton = resetButton,
            SyncControl = val => textBox.Text = val,
        };

        void CommitText()
        {
            if (_profileLoading)
                return;
            CommitOptionValue(profile, textBinding, (textBox.Text ?? string.Empty).Trim());
        }

        textBox.LostFocus += (_, _) => CommitText();
        textBox.KeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA)
            {
                args.Handled = true;
                CommitText();
            }
        };

        if (isPath)
        {
            var pathGrid = new Grid { ColumnSpacing = 6 };
            pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool folderMode = string.Equals(option.PathMode, "folder", StringComparison.OrdinalIgnoreCase);
            var browseBtn = new Button
            {
                Style = (Style)Resources["PaneSecondaryButtonStyle"],
                CornerRadius = new CornerRadius(_rounded ? 6 : 0),
                Content = CreateIconTextContent(folderMode ? "\uE838" : "\uE8E5", TextOr("portProfileBrowse", "浏览…")),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(browseBtn, $"PortOptionBrowse_{option.Key}");
            AutomationProperties.SetName(browseBtn, $"{label} · {TextOr("portProfileBrowse", "浏览…")}");
            browseBtn.Click += async (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                string? picked = folderMode ? await PickPortFolderAsync() : await PickPortFileAsync();
                if (string.IsNullOrWhiteSpace(picked))
                    return;
                _profileLoading = true;
                textBox.Text = picked;
                _profileLoading = false;
                CommitOptionValue(profile, textBinding, picked);
            };

            Grid.SetColumn(textBox, 0);
            Grid.SetColumn(browseBtn, 1);
            pathGrid.Children.Add(textBox);
            pathGrid.Children.Add(browseBtn);
            rowStack.Children.Add(FullField(headerBlock, pathGrid, resetButton, wideInput: true));
            _subPageFocusStops.Add(textBox);
            _subPageFocusStops.Add(browseBtn);
        }
        else
        {
            rowStack.Children.Add(FullField(headerBlock, textBox, resetButton));
            _subPageFocusStops.Add(textBox);
        }

        resetButton.Click += (_, _) => ResetOptionToDefault(profile, textBinding);
        return textBinding;
    }

    private FrameworkElement BuildOptionHeader(PortProfileOption option, string label, string description,
        Ellipse modifiedDot, bool showIniKey)
    {
        var outer = new StackPanel { Spacing = 2 };
        var title = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        title.ColumnDefinitions.Add(new ColumnDefinition());
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(new TextBlock
        {
            Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["PaneTextBrush"], TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(modifiedDot, 1);
        title.Children.Add(modifiedDot);
        outer.Children.Add(title);

        string key = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
        string hint = string.Join("  ·  ", new[]
        {
            showIniKey && !string.Equals(key, label, StringComparison.OrdinalIgnoreCase) ? key : string.Empty,
            FormatRangeHint(option),
            option.AtLaunch ? TextOr("portProfileAtLaunchBadge", "重启生效") : string.Empty,
        }.Where(part => part.Length > 0));
        if (hint.Length > 0)
        {
            var meta = new TextBlock { Text = hint, Style = (Style)Resources["PaneHintStyle"], FontSize = 11 };
            if (option.AtLaunch)
                ToolTipService.SetToolTip(meta, TextOr("portProfileAtLaunchTooltip", "该项仅在下次启动游戏时生效"));
            if (option.AtLaunch && !showIniKey && FormatRangeHint(option).Length == 0)
            {
                title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                meta.VerticalAlignment = VerticalAlignment.Center;
                meta.MaxWidth = 82;
                Grid.SetColumn(meta, 2);
                title.Children.Add(meta);
            }
            else outer.Children.Add(meta);
        }
        if (HasDistinctDescription(label, description))
            outer.Children.Add(new TextBlock { Text = description, Style = (Style)Resources["PaneHintStyle"] });
        return outer;
    }

    private static bool HasDistinctDescription(string title, string description) =>
        !string.IsNullOrWhiteSpace(description)
        && !string.Equals(description.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string FormatRangeHint(PortProfileOption option)
    {
        if (!string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        string range = (option.Min, option.Max) switch
        {
            ({ } min, { } max) => $"{min.ToString("0.#####", CultureInfo.InvariantCulture)}–{max.ToString("0.#####", CultureInfo.InvariantCulture)}",
            ({ } min, null) => $"≥ {min.ToString("0.#####", CultureInfo.InvariantCulture)}",
            (null, { } max) => $"≤ {max.ToString("0.#####", CultureInfo.InvariantCulture)}",
            _ => string.Empty,
        };
        if (range.Length > 0 && option.Unit.Length > 0)
            return $"({range} {option.Unit})";
        if (range.Length > 0)
            return $"({range})";
        if (option.Unit.Length > 0)
            return $"({option.Unit})";
        return string.Empty;
    }

    private static void SelectRadioTag(RadioButtons radios, string value, string fallbackDefault)
    {
        for (int i = 0; i < radios.Items.Count; i++)
        {
            if (radios.Items[i] is RadioButton { Tag: string tag }
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                radios.SelectedIndex = i;
                return;
            }
        }
        for (int i = 0; i < radios.Items.Count; i++)
        {
            if (radios.Items[i] is RadioButton { Tag: string tag }
                && string.Equals(tag, fallbackDefault, StringComparison.OrdinalIgnoreCase))
            {
                radios.SelectedIndex = i;
                return;
            }
        }
        if (radios.Items.Count > 0)
            radios.SelectedIndex = 0;
    }

    private static void SelectComboTag(ComboBox combo, string value, string fallbackDefault)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: string tag }
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: string tag }
                && string.Equals(tag, fallbackDefault, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private static void UpdateChoiceHint(PortProfileOption option, string value, string locale, TextBlock hintText)
    {
        PortProfileChoice? selected = option.Choices.FirstOrDefault(c =>
            string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase));
        string desc = selected?.Description(locale) ?? string.Empty;
        hintText.Text = desc;
        hintText.Visibility = desc.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void ApplyNumberBoxValue(NumberBox box, string value, bool nullable)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && double.IsFinite(parsed))
        {
            box.Value = parsed;
            return;
        }
        box.Value = nullable ? double.NaN : 0;
    }

    private static string FormatNumberValue(double value, PortProfileOption option)
    {
        if (option.Step is { } step && step > 0 && step < 1)
            return value.ToString(step < 0.001 ? "0.#####" : "0.####", CultureInfo.InvariantCulture);
        if (Math.Abs(value - Math.Round(value)) < 1e-6)
            return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string EncodeToggleValue(PortProfileOption option, bool isOn)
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

    private void CommitOptionValue(PortLaunchProfile profile, OptionBinding binding, string newValue)
    {
        if (_activeProfile != profile || !_activeOptionBindings.Contains(binding) || _profileLoading
            || _activeRepo != CustomLaunch.ProfileRepo(_access.Current.Ui)) return;
        PortProfileOption option = binding.Option;
        string target = option.Target.ToLowerInvariant();
        if (_gameControls.ReadOnly(option) || (_access.Game.IsRunning
            && VodkaConsolePreset.Supports(_activeRepo, profile, option))) return;
        if (_gameControls.EditPin(_activeRepo, profile, option, newValue) is bool pinned)
        {
            PinsChanged(pinned);
            return;
        }
        bool saveOk = true;
        string saveError = string.Empty;

        string? installDir = CurrentProfileInstallDir();
        if (VodkaConsolePreset.Supports(_activeRepo, profile, option))
        {
            saveOk = VodkaConsoleEditor.TrySave(_access, _activeRepo, profile, option, newValue, installDir,
                ref _settingsIni, out saveError);
            string console = _access.Current.GetPortProfileValue(_activeRepo, option.Key) ?? option.DefaultValue;
            _profileLoading = true;
            try { binding.SyncControl(VodkaConsolePreset.DisplayValue(console, _settingsIni)); }
            finally { _profileLoading = false; }
            SetProfileSyncStatus(saveOk
                ? TextOr("portProfileSavedSettings", "已自动保存启动配置")
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }
        else if (target is "ini" or "controls-ini")
        {
            saveOk = FlyoutIniEdit.TrySave(profile, option, newValue, installDir,
                ref _settingsIni, ref _controlsIni, out saveError);
            if (!saveOk)
            {
                _profileLoading = true;
                try { binding.SyncControl(LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                    _access.Current.PortProfileValuesFor(_activeRepo), _settingsIni, _controlsIni)); }
                finally { _profileLoading = false; }
            }
            string fileName = target == "ini" ? ResolveSettingsIniFileName(profile, installDir)
                : ResolveControlsIniFileName(profile, installDir);
            SetProfileSyncStatus(saveOk
                ? string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSavedFileFormat", "已自动保存至 {0}"), fileName)
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }
        else
        {
            var settings = _access.Current;
            bool isDefault = LauncherPortProfiles.IsBooleanKind(option.Kind)
                ? LauncherPortProfiles.IsTruthy(newValue) == LauncherPortProfiles.IsTruthy(option.DefaultValue)
                : string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase)
                  || (option.Nullable && string.IsNullOrWhiteSpace(newValue));
            saveOk = _access.Profiles.SetProfileValue(_activeRepo, option.Key, isDefault ? null : newValue);
            if (!saveOk)
            {
                _profileLoading = true;
                try
                {
                    binding.SyncControl(LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                        settings.PortProfileValuesFor(_activeRepo), _settingsIni, _controlsIni));
                }
                finally { _profileLoading = false; }
                saveError = TextOr("portProfileSaveFailed", "无法写入启动配置文件");
            }

            if (saveOk && target == "sidecar-ini")
            {
                var installed = _access.Current.FindInstalled(_activeRepo);
                if (installed is not null)
                {
                    LauncherPortProfiles.SyncSidecars(profile, settings.PortProfileValuesFor(_activeRepo),
                        installed.PortDir, LauncherPaths.DataDir, settings.GameDir);
                }
            }
            SetProfileSyncStatus(saveOk
                ? TextOr("portProfileSavedSettings", "已自动保存启动配置")
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }

        UpdateBindingModifiedVisual(profile, binding);
        RefreshDependsOnStates();
        UpdateSubPageNavVisuals();
        _activeFilter?.Invoke();
        UpdatePreview();
    }

    private void ResetOptionToDefault(PortLaunchProfile profile, OptionBinding binding)
    {
        SoundRequested?.Invoke(this, "selected");
        string defaultVal = binding.Option.Nullable ? string.Empty : binding.Option.DefaultValue;
        _profileLoading = true;
        try
        {
            binding.SyncControl(defaultVal);
        }
        finally
        {
            _profileLoading = false;
        }
        CommitOptionValue(profile, binding, defaultVal);
    }

    private bool _resetPageDialogOpen;

    private async void ConfirmResetSearchablePageAsync(PortLaunchProfile profile)
    {
        if (_resetPageDialogOpen || _pendingProfileRows is not null) return;
        if (_access.Game.IsRunning || profile != _activeProfile || _activeRepo != CustomLaunch.ProfileRepo(_access.Current.Ui)) return;
        if (XamlRoot is not { } root) return;

        var stored = _access.Current.PortProfileValuesFor(_activeRepo);
        int modifiedCount = _activeOptionBindings.Count(binding =>
            LauncherPortProfiles.IsModified(profile, binding.Option, stored, _settingsIni, _controlsIni));
        if (modifiedCount == 0)
        {
            SetProfileSyncStatus(TextOr("portProfileResetPageNone", CurrentLocale switch
            {
                "zh-Hant" => "目前頁面沒有可重設的修改項",
                "en" => "No modified settings to reset on this page",
                "ja" => "このページにリセット対象の変更はありません",
                _ => "当前页面没有可重置的修改项",
            }));
            return;
        }

        string title = TextOr("portProfileResetPage", "全部恢复默认");
        string bodyTemplate = TextOr("portProfileResetPageConfirmFormat", CurrentLocale switch
        {
            "zh-Hant" => "確定將本頁的 {0} 項修改全部恢復為預設值嗎？此操作會立即寫入設定檔且無法復原。",
            "en" => "Reset all {0} modified settings on this page to defaults? This immediately updates the config files and cannot be undone.",
            "ja" => "このページの {0} 件の変更をすべて既定値に戻しますか？設定ファイルへ即座に書き込まれ、元に戻せません。",
            _ => "确定将本页的 {0} 项修改全部恢复为默认值吗？此操作会立即写入配置文件且无法撤销。",
        });
        string confirmLabel = TextOr("portProfileResetPageConfirm", CurrentLocale switch
        {
            "zh-Hant" => "確認重設",
            "en" => "Reset all",
            "ja" => "リセット",
            _ => "确认重置",
        });

        _resetPageDialogOpen = true;
        try
        {
            SoundRequested?.Invoke(this, "selected");
            string repo = _activeRepo;
            var dialog = LauncherDialog.Create(
                root,
                DialogTheme,
                title,
                LauncherDialog.Text(string.Format(CultureInfo.CurrentCulture, bodyTemplate, modifiedCount), DialogTheme),
                primaryButtonText: confirmLabel,
                closeButtonText: _loc("cancel"),
                defaultButton: ContentDialogButton.Close);
            var choice = await LauncherDialog.ShowSerializedAsync(dialog, "launch-params");
            if (choice != ContentDialogResult.Primary)
            {
                SoundRequested?.Invoke(this, "back");
                return;
            }
            if (!IsLoaded || _pendingProfileRows is not null || _access.Game.IsRunning
                || profile != _activeProfile || repo != _activeRepo || repo != CustomLaunch.ProfileRepo(_access.Current.Ui))
                return;
            ResetSearchablePageToDefaults(profile);
        }
        finally
        {
            _resetPageDialogOpen = false;
        }
    }

    private void ResetSearchablePageToDefaults(PortLaunchProfile profile)
    {
        if (_pendingProfileRows is not null) return;
        if (_access.Game.IsRunning || profile != _activeProfile || _activeRepo != CustomLaunch.ProfileRepo(_access.Current.Ui)) return;
        SoundRequested?.Invoke(this, "selected");
        var settings = _access.Current;
        bool touchedIni = false;
        bool touchedControls = false;
        var resets = new List<Action<LauncherSettings>>();
        string repo = _activeRepo;

        string? installDir = CurrentProfileInstallDir();
        _settingsIni = LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
        _controlsIni = LauncherControlsIni.Load(profile, installDir: installDir);
        _profileLoading = true;
        try
        {
            foreach (OptionBinding binding in _activeOptionBindings)
            {
                PortProfileOption option = binding.Option;
                string defaultVal = option.Nullable ? string.Empty : option.DefaultValue;
                string target = option.Target.ToLowerInvariant();
                string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;

                if (target == "ini")
                {
                    if (GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(_activeRepo)) is not null)
                    {
                        resets.Add(draft => GameSettingPins.SetPin(draft, repo, profile, option, null));
                    }
                    if (_settingsIni.Remove(option.Section, targetKey))
                        touchedIni = true;
                }
                else if (target == "controls-ini")
                {
                    _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
                    if (_controlsIni.BackingIni.Remove(option.Section, targetKey))
                        touchedControls = true;
                }
                else
                {
                    resets.Add(draft => draft.SetPortProfileValue(repo, option.Key, null));
                }

                binding.SyncControl(defaultVal);
                UpdateBindingModifiedVisual(profile, binding);
            }
        }
        finally
        {
            _profileLoading = false;
        }

        string saveError = string.Empty;
        bool ok = true;
        if (touchedIni && _settingsIni is not null)
            ok &= LauncherPortIniStore.SaveSettings(profile, _settingsIni, out saveError, installDir: installDir);
        if (touchedControls && _controlsIni is not null)
            ok &= LauncherControlsIni.Save(profile, _controlsIni, out saveError, installDir: installDir);
        if (resets.Count != 0 && !_access.Profiles.EditProfile(repo, draft =>
            {
                foreach (var reset in resets) reset(draft);
            }))
        {
            ok = false;
            saveError = string.IsNullOrWhiteSpace(saveError) ? "settings.json" : saveError + " / settings.json";
        }
        if (!ok) Refresh();
        else foreach (var binding in _activeOptionBindings) UpdateBindingModifiedVisual(profile, binding);

        SetProfileSyncStatus(ok
            ? TextOr("portProfileResetPageDone", "已将该页全部参数恢复为默认值")
            : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));

        RefreshDependsOnStates();
        UpdateSubPageNavVisuals();
        ApplyAdvancedFilter();
        UpdatePreview();
    }

    private void UpdateBindingModifiedVisual(PortLaunchProfile profile, OptionBinding binding)
    {
        var stored = _access.Current.PortProfileValuesFor(_activeRepo);
        bool modified = LauncherPortProfiles.IsModified(profile, binding.Option, stored, _settingsIni, _controlsIni);
        if (binding.ModifiedDot is not null)
            binding.ModifiedDot.Visibility = modified && !_pinButtons.ContainsKey(binding.Option.Key) ? Visibility.Visible : Visibility.Collapsed;
        if (binding.ResetButton is not null)
            binding.ResetButton.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProfileSummary()
    {
        if (_activeProfile is not { } profile) return;
        string? fileName = profile.Storage.SettingsIni is not null
            ? ResolveSettingsIniFileName(profile, CurrentProfileInstallDir())
            : null;
        _gameControls.Summary(ProfilePinNote, ProfilePins, ProfilePinCount, _activeRepo, profile, CurrentLocale, _loc, fileName);
    }

    private void RefreshDependsOnStates(int first = 0)
    {
        if (_activeProfile is null) return;
        if (first == 0)
            UpdateProfileSummary();

        var stored = _access.Current.PortProfileValuesFor(_activeRepo);
        string Lookup(string key)
        {
            PortProfileOption? opt = _activeProfile.FindOption(key);
            if (opt is null)
                return stored.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return LauncherPortProfiles.ResolveEffectiveValue(_activeProfile, opt, stored, _settingsIni, _controlsIni);
        }

        for (int index = first; index < _activeOptionBindings.Count; index++)
        {
            OptionBinding binding = _activeOptionBindings[index];
            bool readOnly = _gameControls.ReadOnly(binding.Option) || (_access.Game.IsRunning
                && VodkaConsolePreset.Supports(_activeRepo, _activeProfile, binding.Option));
            bool enabled = !readOnly && LauncherPortProfiles.EvaluateCondition(binding.Option.DependsOn, Lookup);
            if (_pinButtons.TryGetValue(binding.Option.Key, out var pin))
            {
                pin.Refresh();
                if (!enabled && GameSettingPins.PinnedValue(_activeProfile, binding.Option, stored) is null)
                    pin.Button.IsEnabled = false;
            }
            if (binding.ResetButton is { } reset) reset.IsEnabled = !readOnly;
            if (binding.Aspect is { } aspect) aspect.IsEnabled = enabled;
            if (binding.RowRoot is Panel panel) panel.IsHitTestVisible = !readOnly;
            if (binding.InputControl is Control ctrl)
                ctrl.IsEnabled = enabled;
            binding.RowRoot.Opacity = enabled ? 1.0 : 0.52;
        }
    }

    private void SetProfileSyncStatus(string message)
    {
        ProfileSyncStatusText.Text = message;
        ProfileSyncStatusText.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TriggerCloudProfileRefresh(bool force)
    {
        if (!force && !LauncherPortProfiles.ShouldAutoRefreshCloud(TimeSpan.FromSeconds(30)))
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _cloudProfileRefreshInFlight, 1, 0) != 0)
            return;

        _ = RefreshCloudProfilesAsync(showStatusWhenUnchanged: force);
    }

    private async Task RefreshCloudProfilesAsync(bool showStatusWhenUnchanged)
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

            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!IsLoaded)
                    return;
                if (result.Updated && !IsCapturingKeybind)
                {
                    Refresh();
                    SetProfileSyncStatus(TextOr("portProfileCloudSynced", "已同步云端最新专项配置档"));
                }
                else if (showStatusWhenUnchanged && _activeProfile is not null)
                {
                    SetProfileSyncStatus(TextOr("portProfileReloaded", "已从磁盘同步最新配置"));
                }
            });
        }
        catch (Exception error)
        {
            LauncherLog.Write("port-profiles", $"界面刷新云端配置档异常：{error.Message}");
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _cloudProfileRefreshInFlight, 0);
        }
    }

    private bool _recommendDialogOpen;

    private async void ProfileRecommend_Click(object sender, RoutedEventArgs args)
    {
        if (_recommendDialogOpen || _activeProfile is not { } profile || _text is null || XamlRoot is not { } root)
            return;
        string repo = _activeRepo;
        if (string.IsNullOrWhiteSpace(repo))
            return;
        _recommendDialogOpen = true;
        try
        {
            SoundRequested?.Invoke(this, "selected");
            var installed = _access.Current.FindInstalled(repo);
            string build = _access.Current.Ui.SelectedVersion.Length > 0
                ? _access.Current.Ui.SelectedVersion
                : installed?.Version ?? string.Empty;
            var result = await PortProfileFirstLaunchDialog.ShowAsync(_access,
                root, repo, profile, _access.Current, _text, DialogTheme,
                DispatcherQueue, CancellationToken.None,
                installDir: installed?.PortDir, build: build, manualTrigger: true);
            if (!IsLoaded || profile != _activeProfile || repo != _activeRepo)
                return;
            if (result.Action == PortProfileFirstLaunchAction.SaveAndLaunch)
            {
                Refresh();
                string status = result.SaveWarning is { Length: > 0 } warn
                    ? string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), warn)
                    : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileRecommendAppliedFormat", CurrentLocale switch
                    {
                        "zh-Hant" => "已套用建議畫質（共 {0} 項修改）",
                        "en" => "Applied recommended graphics settings ({0} changed)",
                        "ja" => "推奨画質を適用しました（{0} 件変更）",
                        _ => "已应用建议画质（共 {0} 项修改）",
                    }), result.SavedCount);
                SetProfileSyncStatus(status);
                SoundRequested?.Invoke(this, "selected");
            }
        }
        finally
        {
            _recommendDialogOpen = false;
        }
    }

    private void ProfileReload_Click(object sender, RoutedEventArgs args)
    {
        if (_activeProfile is null)
            return;
        SoundRequested?.Invoke(this, "selected");
        Refresh();
        SetProfileSyncStatus(TextOr("portProfileReloaded", "已从磁盘同步最新配置"));
        TriggerCloudProfileRefresh(force: true);
    }

    private string? CurrentProfileInstallDir() =>
        _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id
            ? System.IO.Path.GetDirectoryName(_access.Current.Ui.CustomRepositoryExecutable)
            : _activeRepo.Length > 0 ? _access.Current.FindInstalled(_activeRepo)?.PortDir : null;

    private static string ResolveSettingsIniFileName(PortLaunchProfile profile, string? installDir)
    {
        string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: installDir);
        string name = System.IO.Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? "settings.ini" : name;
    }

    private static string ResolveControlsIniFileName(PortLaunchProfile profile, string? installDir)
    {
        string path = LauncherPortIniStore.ResolveControlsIniPath(profile, installDir: installDir);
        string name = System.IO.Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? "bindings.ini" : name;
    }

    private void ProfileOpenDir_Click(object sender, RoutedEventArgs args)
    {
        if (_activeProfile is null)
            return;
        SoundRequested?.Invoke(this, "selected");

        string? installDir = CurrentProfileInstallDir();
        string settingsPath = LauncherPortIniStore.ResolveSettingsIniPath(_activeProfile, installDir: installDir);
        string controlsPath = LauncherPortIniStore.ResolveControlsIniPath(_activeProfile, installDir: installDir);
        PortProfilePage? activePage = _activeProfile.Pages.FirstOrDefault(p =>
            string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase));
        bool preferControls = activePage is not null && ShouldRenderAsKeybindsPage(_activeProfile, activePage);
        string primaryPath = preferControls
            ? (controlsPath.Length > 0 ? controlsPath : settingsPath)
            : (settingsPath.Length > 0 ? settingsPath : controlsPath);
        string fallbackPath = preferControls ? settingsPath : controlsPath;
        string targetDir = System.IO.Path.GetDirectoryName(primaryPath)
            ?? System.IO.Path.GetDirectoryName(fallbackPath)
            ?? LauncherPortIniStore.ResolveDataRoot(_activeProfile);
        if (string.IsNullOrWhiteSpace(targetDir))
            targetDir = LauncherPaths.DataDir;

        try
        {
            if (_activeProfile.Id == CustomLaunch.WingVInProfile)
            {
                if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                    LauncherPaths.RevealInExplorer(installDir);
                return;
            }
            LauncherPaths.EnsureDir(targetDir);
            LauncherPaths.RevealInExplorer(targetDir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetProfileSyncStatus(error.Message);
        }
    }

    private void ProfileExtrasToggle_Click(object sender, RoutedEventArgs args)
    {
        _profileExtrasExpanded = !_profileExtrasExpanded;
        SoundRequested?.Invoke(this, "select");
        ApplyProfileExtrasVisibility();
    }

    private void ApplyProfileExtrasVisibility()
    {
        if (_activeProfile is null)
            return;

        bool show = _profileExtrasExpanded && ProfileExtrasToggleButton.Visibility == Visibility.Visible;
        ExtraSetsCard.Visibility = ExtraArgsCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ProfileExtrasChevron.Glyph = _profileExtrasExpanded ? "\uE70E" : "\uE70D";
    }

    private void UpdateProfileExtrasBadge()
    {
        if (_activeProfile is null)
            return;

        var p = CurrentParams;
        int count = p.ExtraSets.Count(e => e.Enabled && !string.IsNullOrWhiteSpace(e.Name)) + p.ExtraArgs.Count;
        if (count > 0)
        {
            ProfileExtrasCountText.Text = string.Format(CultureInfo.CurrentCulture,
                TextOr("portProfileCustomExtrasCountFormat", "{0} 项已配置"), count);
            ProfileExtrasCountBadge.Visibility = Visibility.Visible;
        }
        else
        {
            ProfileExtrasCountBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshPortProfileThemeVisuals()
    {
        if (_activeProfile is null)
            return;
        UpdateSubPageNavVisuals();
        RefreshKeybindThemeVisuals();
        _activeFilter?.Invoke();
    }

    private void ApplyPortProfileCornerRadius()
    {
        ApplyKeybindCornerRadius();
    }

    private Control[] PortProfileFocusStops()
    {
        var stops = new List<Control>
        {
            ProfilePins,
            ProfileRecommendButton,
            ProfileReloadButton,
            ProfileOpenDirButton,
            ProfileShareButton,
            ProfileQuickButton,
        };
        foreach (var tab in _subPageTabs)
            stops.Add(tab.Button);
        stops.AddRange(_subPageFocusStops);
        stops.Add(RepositoryOptionsButton);
        stops.Add(ProfileExtrasToggleButton);
        if (_profileExtrasExpanded)
        {
            stops.Add(NewSetName);
            stops.Add(NewSetValue);
            stops.Add(AddSetButton);
            stops.Add(ExtraArgsBox);
        }
        return stops.Where(control => control.IsEnabled && VisibleInPage(control)).ToArray();

        static bool VisibleInPage(FrameworkElement control)
        {
            for (FrameworkElement? current = control; current is not null; current = current.Parent as FrameworkElement)
                if (current.Visibility != Visibility.Visible)
                    return false;
            return true;
        }
    }

    private Control? FindPortProfileHorizontalStop(Control focused, int direction)
    {
        Control[] headerRow = [ProfilePins, ProfileRecommendButton, ProfileReloadButton, ProfileOpenDirButton, ProfileShareButton, ProfileQuickButton];
        int headerIdx = Array.IndexOf(headerRow, focused);
        if (headerIdx >= 0)
        {
            int next = headerIdx + direction;
            if (next >= 0 && next < headerRow.Length && headerRow[next].IsEnabled && headerRow[next].Visibility == Visibility.Visible)
                return headerRow[next];
            return null;
        }

        int index = _subPageTabs.FindIndex(tab => tab.Button == focused);
        int neighbor = index + direction;
        if (index >= 0 && neighbor >= 0 && neighbor < _subPageTabs.Count
            && Grid.GetRow(_subPageTabs[index].Button) == Grid.GetRow(_subPageTabs[neighbor].Button))
            return _subPageTabs[neighbor].Button;

        return null;
    }

    private static StackPanel CreateIconTextContent(string glyph, string label)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private async Task<string?> PickPortFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            SetProfileSyncStatus(error.Message);
            return null;
        }
    }

    private async Task<string?> PickPortFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            SetProfileSyncStatus(error.Message);
            return null;
        }
    }
}
