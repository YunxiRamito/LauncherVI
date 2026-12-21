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
/// 支持实时关键词筛选与「仅看已修改」的高级引擎页（81 项无卡顿）以及双向磁盘同步。
/// 未命中任何配置档的仓库不走这里，经典界面保持 100% 不变。
/// </summary>
public sealed partial class LaunchParamsPane
{
    private sealed class SubPageTabEntry
    {
        internal required PortProfilePage Page { get; init; }
        internal required Button Button { get; init; }
        internal required FontIcon Icon { get; init; }
        internal required TextBlock TitleText { get; init; }
        internal required Border CountBadge { get; init; }
        internal required TextBlock CountText { get; init; }
    }

    private sealed class OptionBinding
    {
        internal required PortProfileOption Option { get; init; }
        internal required FrameworkElement RowRoot { get; init; }
        internal required FrameworkElement InputControl { get; init; }
        internal Ellipse? ModifiedDot { get; init; }
        internal Button? ResetButton { get; init; }
        internal TextBlock? ChoiceHintText { get; init; }
        internal required Action<string> SyncControl { get; init; }
    }

    private sealed class SearchableOptionEntry
    {
        internal required PortProfileOption Option { get; init; }
        internal required OptionBinding Binding { get; init; }
        internal required FrameworkElement Container { get; init; }
        internal required string SearchText { get; init; }
    }

    private sealed class SearchableSectionEntry
    {
        internal required Border Card { get; init; }
        internal required List<SearchableOptionEntry> Items { get; init; }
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
    private int _lastNavLayoutBucket = -1;
    private bool _headerActionsStacked;
    private int _cloudProfileRefreshInFlight;

    private readonly Dictionary<string, bool> _sectionExpandedState = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SubPageTabEntry> _subPageTabs = [];
    private readonly List<List<Button>> _subPageTabRows = [];
    private readonly List<OptionBinding> _activeOptionBindings = [];
    private readonly List<ComboBox> _profileComboBoxes = [];
    private readonly List<Control> _subPageFocusStops = [];
    private readonly List<SearchableSectionEntry> _searchableSections = [];

    private Border? _searchableEmptyCard;
    private Border? _searchableModifiedBadge;
    private TextBlock? _searchableModifiedBadgeText;
    private Button? _searchableResetAllButton;
    private Grid? _searchableToolbarActionGrid;
    private ColumnDefinition? _searchableToolbarCol0;
    private ColumnDefinition? _searchableToolbarCol1;
    private FrameworkElement? _searchableToolbarLeft;
    private FrameworkElement? _searchableToolbarRight;
    private int _searchableTotalCount;

    private void ApplyPortProfileLocalization()
    {
        ProfileReloadText.Text = TextOr("portProfileReload", "刷新配置");
        ProfileOpenDirText.Text = TextOr("portProfileOpenDir", "配置目录");
        ToolTipService.SetToolTip(ProfileReloadButton, TextOr("portProfileReloadTooltip", "从磁盘重新读取配置文件（同步游戏内修改）"));
        ToolTipService.SetToolTip(ProfileOpenDirButton, TextOr("portProfileOpenDirTooltip", "在资源管理器中打开端口配置文件目录"));
        AutomationProperties.SetName(ProfileReloadButton, ProfileReloadText.Text);
        AutomationProperties.SetName(ProfileOpenDirButton, ProfileOpenDirText.Text);

        ProfileExtrasToggleTitle.Text = TextOr("portProfileCustomExtrasTitle", "自定义附加开关与命令行参数");
        ProfileExtrasToggleHint.Text = TextOr("portProfileCustomExtrasHint", "可选添加自定义 --set 键值与额外启动参数");
        AutomationProperties.SetName(ProfileExtrasToggleButton, ProfileExtrasToggleTitle.Text);
    }

    private PortLaunchProfile? ResolveCurrentProfile()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return null;

        var installed = LauncherRuntime.InstalledFor(repo);
        _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
        var record = _optionCatalog?.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = installed?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.Versions.FirstOrDefault();

        return LauncherPortProfiles.ResolveForRepo(repo, version, record, installed?.PortDir);
    }

    private void RefreshPortProfileMode(PortLaunchProfile? profile, string repo)
    {
        TriggerCloudProfileRefresh(force: false);
        if (profile is null)
        {
            CancelKeybindCapture(playSound: false);
            _activeProfile = null;
            _activeRepo = repo;
            _settingsIni = null;
            _controlsIni = null;
            _subPageTabs.Clear();
            _subPageTabRows.Clear();
            _activeOptionBindings.Clear();
            _profileComboBoxes.Clear();
            _subPageFocusStops.Clear();
            _searchableSections.Clear();

            PortProfileHost.Visibility = Visibility.Collapsed;
            ClassicHeaderHost.Visibility = Visibility.Visible;
            ProfileExtrasToggleButton.Visibility = Visibility.Collapsed;
            ExtraSetsCard.Visibility = Visibility.Visible;
            ExtraArgsCard.Visibility = Visibility.Visible;
            return;
        }

        bool profileChanged = _activeProfile is null
            || !string.Equals(_activeProfile.Id, profile.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_activeRepo, repo, StringComparison.OrdinalIgnoreCase);

        if (profileChanged)
        {
            CancelKeybindCapture(playSound: false);
            _advancedSearchQuery = string.Empty;
            _advancedModifiedOnly = false;
            _keybindsFilterQuery = string.Empty;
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
        ClassicHeaderHost.Visibility = Visibility.Collapsed;
        ProfileExtrasToggleButton.Visibility = Visibility.Visible;
        ApplyProfileExtrasVisibility();

        if (profile.Pages.Count == 0)
        {
            _activeProfilePageId = string.Empty;
        }
        else if (string.IsNullOrEmpty(_activeProfilePageId)
                 || !profile.Pages.Any(p => string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeProfilePageId = profile.Pages[0].Id;
        }

        UpdateProfileHeader(profile, repo);
        RebuildSubPageNav(profile);
        RenderActiveSubPage();
        UpdatePortProfileResponsiveLayout();
    }

    private void UpdateProfileHeader(PortLaunchProfile profile, string repo)
    {
        string locale = CurrentLocale;
        ProfileTitleText.Text = profile.Title(locale);

        string badge = profile.Badge(locale);
        ProfileBadgeText.Text = badge;
        ProfileBadgePill.Visibility = badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);
        string version = settings.Ui.SelectedVersion.Length > 0
            ? settings.Ui.SelectedVersion
            : installed?.Version ?? string.Empty;
        ProfileRepoMetaText.Text = version.Length > 0 ? $"{repo} · {version}" : repo;

        string description = profile.Description(locale);
        ProfileDescriptionText.Text = description;
        ProfileDescriptionText.Visibility = description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePortProfileResponsiveLayout()
    {
        if (_activeProfile is null)
            return;

        double width = ActualWidth;
        bool stackHeader = width > 0 && width < 460;
        if (stackHeader != _headerActionsStacked)
        {
            _headerActionsStacked = stackHeader;
            if (stackHeader)
            {
                ProfileHeaderCol0.Width = new GridLength(1, GridUnitType.Star);
                ProfileHeaderCol1.Width = new GridLength(0);
                Grid.SetRow(ProfileHeaderActions, 1);
                Grid.SetColumn(ProfileHeaderActions, 0);
                Grid.SetColumnSpan(ProfileHeaderActions, 2);
                ProfileHeaderActions.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                ProfileHeaderCol0.Width = new GridLength(1, GridUnitType.Star);
                ProfileHeaderCol1.Width = GridLength.Auto;
                Grid.SetRow(ProfileHeaderActions, 0);
                Grid.SetColumn(ProfileHeaderActions, 1);
                Grid.SetColumnSpan(ProfileHeaderActions, 1);
                ProfileHeaderActions.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }

        int bucket = ComputeNavLayoutBucket(width, _activeProfile.Pages.Count);
        if (bucket != _lastNavLayoutBucket && _activeProfile.Pages.Count > 0)
            RebuildSubPageNav(_activeProfile);

        if (_searchableToolbarActionGrid is not null
            && _searchableToolbarCol0 is not null
            && _searchableToolbarCol1 is not null
            && _searchableToolbarLeft is not null
            && _searchableToolbarRight is not null)
        {
            bool stackToolbar = width > 0 && width < 405;
            if (stackToolbar)
            {
                _searchableToolbarCol0.Width = new GridLength(1, GridUnitType.Star);
                _searchableToolbarCol1.Width = new GridLength(0);
                Grid.SetRow(_searchableToolbarRight, 1);
                Grid.SetColumn(_searchableToolbarRight, 0);
                Grid.SetColumnSpan(_searchableToolbarRight, 2);
                _searchableToolbarRight.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                _searchableToolbarCol0.Width = new GridLength(1, GridUnitType.Star);
                _searchableToolbarCol1.Width = GridLength.Auto;
                Grid.SetRow(_searchableToolbarRight, 0);
                Grid.SetColumn(_searchableToolbarRight, 1);
                Grid.SetColumnSpan(_searchableToolbarRight, 1);
                _searchableToolbarRight.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }
    }

    private static int ComputeNavLayoutBucket(double width, int pageCount)
    {
        if (pageCount <= 3)
            return pageCount;
        if (width <= 0)
            return 2; // 首次布局按标准设置抽屉窄宽（~485 DIP）排布，零闪跳。
        if (width >= 680)
            return 4;
        if (width >= 410)
            return 2;
        return 1;
    }

    private static List<int> ComputeNavRowSizes(int pageCount, double width)
    {
        if (pageCount <= 0)
            return [];
        if (pageCount <= 3)
            return [pageCount];

        int bucket = ComputeNavLayoutBucket(width, pageCount);
        if (bucket >= 4)
        {
            if (pageCount <= 5)
                return [pageCount];
            return DistributeRows(pageCount, maxPerRow: 3);
        }

        if (bucket == 2)
        {
            if (pageCount == 4)
                return [2, 2];
            if (pageCount == 5)
                return [3, 2];
            return DistributeRows(pageCount, maxPerRow: 3);
        }

        return DistributeRows(pageCount, maxPerRow: 2);
    }

    private static List<int> DistributeRows(int total, int maxPerRow)
    {
        var rows = new List<int>();
        int remaining = total;
        while (remaining > 0)
        {
            int take = Math.Min(maxPerRow, remaining);
            rows.Add(take);
            remaining -= take;
        }
        return rows;
    }

    private void RebuildSubPageNav(PortLaunchProfile profile)
    {
        SubPageNavRows.Children.Clear();
        _subPageTabs.Clear();
        _subPageTabRows.Clear();

        if (profile.Pages.Count == 0)
        {
            SubPageNavCard.Visibility = Visibility.Collapsed;
            return;
        }

        SubPageNavCard.Visibility = Visibility.Visible;
        _lastNavLayoutBucket = ComputeNavLayoutBucket(ActualWidth, profile.Pages.Count);
        var rowSizes = ComputeNavRowSizes(profile.Pages.Count, ActualWidth);
        string locale = CurrentLocale;
        int pageIndex = 0;

        foreach (int cols in rowSizes)
        {
            var rowGrid = new Grid { ColumnSpacing = 6 };
            for (int c = 0; c < cols; c++)
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var rowButtons = new List<Button>(cols);
            for (int c = 0; c < cols && pageIndex < profile.Pages.Count; c++, pageIndex++)
            {
                PortProfilePage page = profile.Pages[pageIndex];
                SubPageTabEntry entry = BuildSubPagePill(page, locale);
                Grid.SetColumn(entry.Button, c);
                rowGrid.Children.Add(entry.Button);
                _subPageTabs.Add(entry);
                rowButtons.Add(entry.Button);
            }

            _subPageTabRows.Add(rowButtons);
            SubPageNavRows.Children.Add(rowGrid);
        }

        UpdateSubPageNavVisuals();
        LauncherCornerStyle.Sweep(SubPageNavRows, _rounded);
    }

    private SubPageTabEntry BuildSubPagePill(PortProfilePage page, string locale)
    {
        string title = page.Title(locale);
        string description = page.Description(locale);

        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = string.IsNullOrWhiteSpace(page.IconGlyph) ? "\uE713" : page.IconGlyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 1);
        grid.Children.Add(titleText);

        var countText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var countBadge = new Border
        {
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = countText,
        };
        Grid.SetColumn(countBadge, 2);
        grid.Children.Add(countBadge);

        var button = new Button
        {
            Style = (Style)Resources["PaneSubPagePillStyle"],
            CornerRadius = new CornerRadius(_rounded ? 7 : 0),
            Tag = page.Id,
            Content = grid,
        };
        button.Click += SubPageTab_Click;
        AutomationProperties.SetAutomationId(button, $"PortProfileTab_{page.Id}");
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, description.Length > 0 ? $"{title}\n{description}" : title);

        return new SubPageTabEntry
        {
            Page = page,
            Button = button,
            Icon = icon,
            TitleText = titleText,
            CountBadge = countBadge,
            CountText = countText,
        };
    }

    private void SubPageTab_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string pageId } || _activeProfile is null)
            return;
        if (string.Equals(_activeProfilePageId, pageId, StringComparison.OrdinalIgnoreCase))
            return;

        CancelKeybindCapture(playSound: false);
        _activeProfilePageId = pageId;
        SoundRequested?.Invoke(this, "select");
        UpdateSubPageNavVisuals();
        RenderActiveSubPage();
        Scroller.ChangeView(null, 0, null, disableAnimation: false);
    }

    private void UpdateSubPageNavVisuals()
    {
        if (_activeProfile is null || _subPageTabs.Count == 0)
            return;

        Brush surface = (Brush)Resources["PaneSurfaceBrush"];
        Brush card = (Brush)Resources["PaneCardBrush"];
        Brush line = (Brush)Resources["PaneLineBrush"];
        Brush text = (Brush)Resources["PaneTextBrush"];
        Brush muted = (Brush)Resources["PaneMutedBrush"];
        Brush accent = (Brush)Resources["PaneAccentBrush"];
        Brush accentSoft = (Brush)Resources["PaneAccentSoftBrush"];
        Brush accentFill = (Brush)Resources["PaneAccentFillBrush"];
        Brush onAccent = (Brush)Resources["PaneOnAccentBrush"];
        Brush onAccentSoft = (Brush)Resources["PaneOnAccentSoftBrush"];

        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);

        foreach (SubPageTabEntry entry in _subPageTabs)
        {
            bool active = string.Equals(entry.Page.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase);
            int modified = CountPageModified(_activeProfile, entry.Page, stored);
            int total = CountPageOptions(entry.Page);

            entry.Button.Background = active ? accentSoft : surface;
            entry.Button.BorderBrush = active ? accent : line;
            entry.Icon.Foreground = active ? onAccentSoft : muted;
            entry.TitleText.Foreground = active ? onAccentSoft : text;

            if (modified > 0)
            {
                entry.CountBadge.Visibility = Visibility.Visible;
                entry.CountBadge.Background = accentFill;
                entry.CountText.Foreground = onAccent;
                entry.CountText.Text = modified.ToString(CultureInfo.InvariantCulture);
            }
            else if (entry.Page.Searchable && total > 0)
            {
                entry.CountBadge.Visibility = Visibility.Visible;
                entry.CountBadge.Background = active ? card : surface;
                entry.CountBadge.BorderBrush = line;
                entry.CountBadge.BorderThickness = new Thickness(1);
                entry.CountText.Foreground = muted;
                entry.CountText.Text = total.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                entry.CountBadge.Visibility = Visibility.Collapsed;
            }
        }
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

            foreach (PortKeybindGroup group in schema.Groups)
            {
                foreach (PortKeybindAction action in group.Actions)
                {
                    if (IsKeybindActionModified(action, schema.DualSlot))
                        count += 1;
                }
            }
        }
        return count;
    }

    private static int CountPageOptions(PortProfilePage page) =>
        page.Sections.Sum(section => section.Options.Count(option =>
            !string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase)));

    private void RenderActiveSubPage()
    {
        CancelKeybindCapture(playSound: false);
        SubPageContentHost.Children.Clear();
        _activeOptionBindings.Clear();
        _profileComboBoxes.Clear();
        _subPageFocusStops.Clear();
        _searchableSections.Clear();
        _keybindRows.Clear();
        _keybindGroupContainers.Clear();
        _searchableEmptyCard = null;
        _searchableModifiedBadge = null;
        _searchableModifiedBadgeText = null;
        _searchableResetAllButton = null;
        _searchableToolbarActionGrid = null;
        _searchableToolbarCol0 = null;
        _searchableToolbarCol1 = null;
        _searchableToolbarLeft = null;
        _searchableToolbarRight = null;
        _keybindsEmptyCard = null;

        if (_activeProfile is null)
            return;

        PortProfilePage? page = _activeProfile.Pages.FirstOrDefault(p =>
            string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase))
            ?? _activeProfile.Pages.FirstOrDefault();
        if (page is null)
            return;

        _profileLoading = true;
        try
        {
            if (ShouldRenderAsKeybindsPage(_activeProfile, page))
            {
                RenderKeybindsPage(_activeProfile, page);
            }
            else if (page.Searchable)
            {
                RenderSearchablePage(_activeProfile, page);
            }
            else
            {
                RenderStandardPage(_activeProfile, page);
            }
        }
        finally
        {
            _profileLoading = false;
        }

        RefreshDependsOnStates();
        LauncherCornerStyle.Sweep(SubPageContentHost, _rounded);
    }

    private static bool ShouldRenderAsKeybindsPage(PortLaunchProfile profile, PortProfilePage page)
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

    private void RenderStandardPage(PortLaunchProfile profile, PortProfilePage page)
    {
        string locale = CurrentLocale;
        foreach (PortProfileSection section in page.Sections)
        {
            var visibleOptions = section.Options
                .Where(o => !string.Equals(o.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (visibleOptions.Count == 0)
                continue;

            var card = CreateSectionCard(profile, section, visibleOptions, locale, compactAdvanced: false, out _);
            SubPageContentHost.Children.Add(card);
        }
    }

    private void RenderSearchablePage(PortLaunchProfile profile, PortProfilePage page)
    {
        string locale = CurrentLocale;
        _searchableTotalCount = CountPageOptions(page);

        // 顶部筛选工具条卡片：即时搜索 + 「仅看已修改」开关 + 已修改计数徽章 + 「全部恢复默认」
        var toolbarCard = new Border
        {
            Style = (Style)Resources["PaneCardStyle"],
            CornerRadius = new CornerRadius(_rounded ? 8 : 0),
        };
        var toolbarStack = new StackPanel { Spacing = 9 };

        string pageDesc = page.Description(locale);
        if (pageDesc.Length > 0)
        {
            toolbarStack.Children.Add(new TextBlock
            {
                Text = pageDesc,
                Style = (Style)Resources["PaneHintStyle"],
            });
        }

        var searchBox = new TextBox
        {
            Text = _advancedSearchQuery,
            PlaceholderText = string.Format(CultureInfo.CurrentCulture,
                TextOr("portProfileSearchPlaceholderFormat", "搜索 {0} 项参数（名称 / 键名 / 说明）…"),
                _searchableTotalCount),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Disabled,
        };
        AutomationProperties.SetAutomationId(searchBox, "PortProfileSearchBox");
        AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);
        searchBox.TextChanged += (_, _) =>
        {
            _advancedSearchQuery = searchBox.Text ?? string.Empty;
            ApplyAdvancedFilter();
        };
        toolbarStack.Children.Add(searchBox);
        _subPageFocusStops.Add(searchBox);

        var actionGrid = new Grid { ColumnSpacing = 10, RowSpacing = 8 };
        var col0 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var col1 = new ColumnDefinition { Width = GridLength.Auto };
        actionGrid.ColumnDefinitions.Add(col0);
        actionGrid.ColumnDefinitions.Add(col1);
        actionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        actionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var leftControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var modifiedOnlyToggle = new ToggleSwitch
        {
            IsOn = _advancedModifiedOnly,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        string modifiedOnlyLabel = TextOr("portProfileModifiedOnly", "仅看已修改");
        AutomationProperties.SetAutomationId(modifiedOnlyToggle, "PortProfileModifiedOnlyToggle");
        AutomationProperties.SetName(modifiedOnlyToggle, modifiedOnlyLabel);
        modifiedOnlyToggle.Toggled += (_, _) =>
        {
            if (_profileLoading)
                return;
            _advancedModifiedOnly = modifiedOnlyToggle.IsOn;
            SoundRequested?.Invoke(this, "toggle");
            ApplyAdvancedFilter();
        };
        _subPageFocusStops.Add(modifiedOnlyToggle);

        var modifiedOnlyText = new TextBlock
        {
            Text = modifiedOnlyLabel,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["PaneTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var modifiedBadgeText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var modifiedBadge = new Border
        {
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = modifiedBadgeText,
        };
        AutomationProperties.SetAutomationId(modifiedBadgeText, "PortProfileModifiedCount");

        leftControls.Children.Add(modifiedOnlyToggle);
        leftControls.Children.Add(modifiedOnlyText);
        leftControls.Children.Add(modifiedBadge);
        Grid.SetRow(leftControls, 0);
        Grid.SetColumn(leftControls, 0);
        actionGrid.Children.Add(leftControls);

        var resetAllButton = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            CornerRadius = new CornerRadius(_rounded ? 6 : 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Content = CreateIconTextContent("\uE777", TextOr("portProfileResetPage", "全部恢复默认")),
        };
        AutomationProperties.SetAutomationId(resetAllButton, "PortProfileResetPageButton");
        AutomationProperties.SetName(resetAllButton, TextOr("portProfileResetPage", "全部恢复默认"));
        resetAllButton.Click += (_, _) => ResetSearchablePageToDefaults(profile, page);
        Grid.SetRow(resetAllButton, 0);
        Grid.SetColumn(resetAllButton, 1);
        actionGrid.Children.Add(resetAllButton);
        _subPageFocusStops.Add(resetAllButton);

        toolbarStack.Children.Add(actionGrid);
        toolbarCard.Child = toolbarStack;
        SubPageContentHost.Children.Add(toolbarCard);

        _searchableModifiedBadge = modifiedBadge;
        _searchableModifiedBadgeText = modifiedBadgeText;
        _searchableResetAllButton = resetAllButton;
        _searchableToolbarActionGrid = actionGrid;
        _searchableToolbarCol0 = col0;
        _searchableToolbarCol1 = col1;
        _searchableToolbarLeft = leftControls;
        _searchableToolbarRight = resetAllButton;

        foreach (PortProfileSection section in page.Sections)
        {
            var visibleOptions = section.Options
                .Where(o => !string.Equals(o.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (visibleOptions.Count == 0)
                continue;

            var card = CreateSectionCard(profile, section, visibleOptions, locale, compactAdvanced: true,
                out List<SearchableOptionEntry> searchableItems);
            _searchableSections.Add(new SearchableSectionEntry { Card = card, Items = searchableItems });
            SubPageContentHost.Children.Add(card);
        }

        _searchableEmptyCard = new Border
        {
            Style = (Style)Resources["PaneCardStyle"],
            CornerRadius = new CornerRadius(_rounded ? 8 : 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = TextOr("portProfileSearchEmpty", "没有匹配的参数，请尝试其他关键词或关闭「仅看已修改」。"),
                Style = (Style)Resources["PaneHintStyle"],
            },
        };
        SubPageContentHost.Children.Add(_searchableEmptyCard);

        UpdateSearchableHeaderStats(profile, page);
        ApplyAdvancedFilter();
    }

    private Border CreateSectionCard(PortLaunchProfile profile, PortProfileSection section,
        IReadOnlyList<PortProfileOption> options, string locale, bool compactAdvanced,
        out List<SearchableOptionEntry> searchableEntries)
    {
        searchableEntries = [];
        string sectionTitle = section.Title(locale);
        string sectionDesc = section.Description(locale);
        bool showSectionDesc = HasDistinctDescription(sectionTitle, sectionDesc);

        var card = new Border
        {
            Style = (Style)Resources["PaneCardStyle"],
            CornerRadius = new CornerRadius(_rounded ? 8 : 0),
        };
        var cardStack = new StackPanel { Spacing = 10 };

        var itemsStack = new StackPanel { Spacing = compactAdvanced ? 8 : 10 };
        bool expanded = !section.Collapsible
            || (_sectionExpandedState.TryGetValue(section.Id, out bool savedExpanded)
                ? savedExpanded
                : section.DefaultExpanded);
        itemsStack.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        if (sectionTitle.Length > 0 || showSectionDesc)
        {
            if (section.Collapsible)
            {
                var chevron = new FontIcon
                {
                    Glyph = expanded ? "\uE70E" : "\uE70D",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 11,
                    Foreground = (Brush)Resources["PaneMutedBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var headerGrid = new Grid { ColumnSpacing = 8 };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleStack = new StackPanel { Spacing = 2 };
                if (sectionTitle.Length > 0)
                {
                    var titleBlock = new TextBlock
                    {
                        Text = sectionTitle,
                        Style = (Style)Resources["PaneLabelStyle"],
                    };
                    AutomationProperties.SetHeadingLevel(titleBlock, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
                    titleStack.Children.Add(titleBlock);
                }
                if (showSectionDesc)
                {
                    titleStack.Children.Add(new TextBlock
                    {
                        Text = sectionDesc,
                        Style = (Style)Resources["PaneHintStyle"],
                    });
                }
                Grid.SetColumn(titleStack, 0);
                Grid.SetColumn(chevron, 1);
                headerGrid.Children.Add(titleStack);
                headerGrid.Children.Add(chevron);

                var toggleBtn = new Button
                {
                    Style = (Style)Resources["PaneSubPagePillStyle"],
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0, 2, 0, 2),
                    Content = headerGrid,
                };
                AutomationProperties.SetAutomationId(toggleBtn, $"PortSectionToggle_{section.Id}");
                AutomationProperties.SetName(toggleBtn, sectionTitle);
                toggleBtn.Click += (_, _) =>
                {
                    bool nowExpanded = itemsStack.Visibility != Visibility.Visible;
                    itemsStack.Visibility = nowExpanded ? Visibility.Visible : Visibility.Collapsed;
                    chevron.Glyph = nowExpanded ? "\uE70E" : "\uE70D";
                    _sectionExpandedState[section.Id] = nowExpanded;
                    SoundRequested?.Invoke(this, "select");
                };
                cardStack.Children.Add(toggleBtn);
                _subPageFocusStops.Add(toggleBtn);
            }
            else
            {
                var headerStack = new StackPanel { Spacing = 2 };
                if (sectionTitle.Length > 0)
                {
                    var titleBlock = new TextBlock
                    {
                        Text = sectionTitle,
                        Style = (Style)Resources["PaneLabelStyle"],
                    };
                    AutomationProperties.SetHeadingLevel(titleBlock, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
                    headerStack.Children.Add(titleBlock);
                }
                if (showSectionDesc)
                {
                    headerStack.Children.Add(new TextBlock
                    {
                        Text = sectionDesc,
                        Style = (Style)Resources["PaneHintStyle"],
                    });
                }
                cardStack.Children.Add(headerStack);
            }
        }

        for (int i = 0; i < options.Count; i++)
        {
            PortProfileOption option = options[i];
            var rowContainer = new StackPanel { Spacing = compactAdvanced ? 7 : 9 };
            if (i > 0)
            {
                rowContainer.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)Resources["PaneLineBrush"],
                    Opacity = 0.40,
                });
            }

            OptionBinding binding = BuildOptionRow(profile, option, locale, compactAdvanced);
            rowContainer.Children.Add(binding.RowRoot);
            itemsStack.Children.Add(rowContainer);
            _activeOptionBindings.Add(binding);

            if (compactAdvanced)
            {
                string choiceHaystack = string.Join(' ', option.Choices.Select(c => $"{c.Value} {c.Label(locale)}"));
                string searchText = string.Join(' ',
                    option.Key,
                    option.TargetKey,
                    option.Label(locale),
                    option.Description(locale),
                    VodkaAspectEditor.Supports(profile, option) ? VodkaAspectEditor.Label(locale) : string.Empty,
                    sectionTitle,
                    choiceHaystack).ToLowerInvariant();
                searchableEntries.Add(new SearchableOptionEntry
                {
                    Option = option,
                    Binding = binding,
                    Container = rowContainer,
                    SearchText = searchText,
                });
            }
        }

        cardStack.Children.Add(itemsStack);
        card.Child = cardStack;
        return card;
    }

    private OptionBinding BuildOptionRow(PortLaunchProfile profile, PortProfileOption option, string locale, bool showIniKey)
    {
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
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
            Visibility = modified ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAccessibilityView(modifiedDot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        ToolTipService.SetToolTip(modifiedDot, TextOr("portProfileModifiedBadge", "已修改"));

        var resetButton = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            MinHeight = 26,
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = modified ? Visibility.Visible : Visibility.Collapsed,
            Content = new FontIcon
            {
                Glyph = "\uE7A7",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11.5,
            },
        };
        string resetTip = TextOr("portProfileResetItem", "重置为默认");
        ToolTipService.SetToolTip(resetButton, resetTip);
        AutomationProperties.SetAutomationId(resetButton, $"PortOptionReset_{option.Key}");
        AutomationProperties.SetName(resetButton, $"{label} · {resetTip}");

        FrameworkElement headerBlock = BuildOptionHeader(option, label, description, modifiedDot, resetButton, showIniKey);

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

            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(headerBlock, 0);
            Grid.SetColumn(toggle, 1);
            rowGrid.Children.Add(headerBlock);
            rowGrid.Children.Add(toggle);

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

            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(headerBlock, 0);
            Grid.SetColumn(checkBox, 1);
            rowGrid.Children.Add(headerBlock);
            rowGrid.Children.Add(checkBox);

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
        rowStack.Children.Add(headerBlock);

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

            rowStack.Children.Add(radios);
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
            var combo = new ComboBox
            {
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
            if (VodkaAspectEditor.Supports(profile, option))
            {
                ComboBox aspect = VodkaAspectEditor.Attach(combo, _activeRepo, locale);
                rowStack.Children.Insert(0, new TextBlock
                {
                    Text = VodkaAspectEditor.Label(locale),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)Resources["PaneTextBrush"],
                    TextWrapping = TextWrapping.Wrap,
                });
                rowStack.Children.Insert(1, aspect);
                _profileComboBoxes.Add(aspect);
                _subPageFocusStops.Add(aspect);
            }

            var choiceHint = new TextBlock
            {
                Style = (Style)Resources["PaneHintStyle"],
                Visibility = Visibility.Collapsed,
            };
            UpdateChoiceHint(option, currentValue, locale, choiceHint);

            rowStack.Children.Add(combo);
            rowStack.Children.Add(choiceHint);

            OptionBinding binding = null!;
            binding = new OptionBinding
            {
                Option = option,
                RowRoot = rowStack,
                InputControl = combo,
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

            rowStack.Children.Add(numberRow);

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
            rowStack.Children.Add(pathGrid);
            _subPageFocusStops.Add(textBox);
            _subPageFocusStops.Add(browseBtn);
        }
        else
        {
            rowStack.Children.Add(textBox);
            _subPageFocusStops.Add(textBox);
        }

        resetButton.Click += (_, _) => ResetOptionToDefault(profile, textBinding);
        return textBinding;
    }

    private FrameworkElement BuildOptionHeader(PortProfileOption option, string label, string description,
        Ellipse modifiedDot, Button resetButton, bool showIniKey)
    {
        var outer = new StackPanel { Spacing = 2, MinWidth = 0 };

        var titleGrid = new Grid { ColumnSpacing = 6 };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftFlow = new StackPanel { Spacing = 2, MinWidth = 0 };
        var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        topLine.Children.Add(modifiedDot);
        topLine.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["PaneTextBrush"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (option.AtLaunch)
        {
            var badge = new Border
            {
                Background = (Brush)Resources["PaneSurfaceBrush"],
                BorderBrush = (Brush)Resources["PaneLineBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(_rounded ? 4 : 0),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = TextOr("portProfileAtLaunchBadge", "重启生效"),
                    FontSize = 10.5,
                    Foreground = (Brush)Resources["PaneMutedBrush"],
                },
            };
            ToolTipService.SetToolTip(badge, TextOr("portProfileAtLaunchTooltip", "该项仅在下次启动游戏时生效"));
            topLine.Children.Add(badge);
        }

        string rangeHint = FormatRangeHint(option);
        if (rangeHint.Length > 0)
        {
            topLine.Children.Add(new TextBlock
            {
                Text = rangeHint,
                FontSize = 11,
                Foreground = (Brush)Resources["PaneMutedBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        leftFlow.Children.Add(topLine);

        if (showIniKey)
        {
            string keyName = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
            if (!string.Equals(keyName, label, StringComparison.OrdinalIgnoreCase))
            {
                leftFlow.Children.Add(new TextBlock
                {
                    Text = keyName,
                    FontSize = 11,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = (Brush)Resources["PaneMutedBrush"],
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }

        Grid.SetColumn(leftFlow, 0);
        Grid.SetColumn(resetButton, 1);
        titleGrid.Children.Add(leftFlow);
        titleGrid.Children.Add(resetButton);
        outer.Children.Add(titleGrid);

        if (HasDistinctDescription(label, description))
        {
            outer.Children.Add(new TextBlock
            {
                Text = description,
                Style = (Style)Resources["PaneHintStyle"],
            });
        }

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
        PortProfileOption option = binding.Option;
        string target = option.Target.ToLowerInvariant();
        string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;
        bool saveOk = true;
        string saveError = string.Empty;

        string? installDir = CurrentProfileInstallDir();
        if (VodkaConsolePreset.Supports(_activeRepo, profile, option))
        {
            saveOk = VodkaConsoleEditor.TrySave(_activeRepo, profile, option, newValue, installDir,
                ref _settingsIni, out saveError);
            string console = LauncherRuntime.Settings.GetPortProfileValue(_activeRepo, option.Key) ?? option.DefaultValue;
            _profileLoading = true;
            try { binding.SyncControl(VodkaConsolePreset.DisplayValue(console, _settingsIni)); }
            finally { _profileLoading = false; }
            SetProfileSyncStatus(saveOk
                ? TextOr("portProfileSavedSettings", "已自动保存启动配置")
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }
        else if (target == "ini")
        {
            _settingsIni ??= LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
            bool elideDefault = profile.Storage.SettingsIni?.ElideDefault ?? true;
            string defaultKeyword = option.DefaultValue.Length > 0
                ? option.DefaultValue
                : (profile.Storage.SettingsIni?.DefaultKeyword ?? "default");
            _settingsIni.SetOrElide(option.Section, targetKey, newValue, defaultKeyword, elideDefault);
            saveOk = LauncherPortIniStore.SaveSettings(profile, _settingsIni, out saveError, installDir: installDir);
            string fileName = ResolveSettingsIniFileName(profile, installDir);
            SetProfileSyncStatus(saveOk
                ? string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSavedFileFormat", "已自动保存至 {0}"), fileName)
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }
        else if (target == "controls-ini")
        {
            _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
            bool elideDefault = profile.Storage.ControlsIni?.ElideDefault ?? false;
            _controlsIni.SetSetting(targetKey, newValue, option.Section, option.DefaultValue, elideDefault);
            saveOk = LauncherControlsIni.Save(profile, _controlsIni, out saveError, installDir: installDir);
            string fileName = ResolveControlsIniFileName(profile, installDir);
            SetProfileSyncStatus(saveOk
                ? string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSavedFileFormat", "已自动保存至 {0}"), fileName)
                : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));
        }
        else
        {
            var settings = LauncherRuntime.Settings;
            bool isDefault = LauncherPortProfiles.IsBooleanKind(option.Kind)
                ? LauncherPortProfiles.IsTruthy(newValue) == LauncherPortProfiles.IsTruthy(option.DefaultValue)
                : string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase)
                  || (option.Nullable && string.IsNullOrWhiteSpace(newValue));
            settings.SetPortProfileValue(_activeRepo, option.Key, isDefault ? null : newValue);
            LauncherRuntime.Save();

            if (target == "sidecar-ini")
            {
                var installed = LauncherRuntime.InstalledFor(_activeRepo);
                if (installed is not null)
                {
                    LauncherPortProfiles.SyncSidecars(profile, settings.PortProfileValuesFor(_activeRepo),
                        installed.PortDir, LauncherPaths.DataDir, settings.GameDir);
                }
            }
            SetProfileSyncStatus(TextOr("portProfileSavedSettings", "已自动保存启动配置"));
        }

        UpdateBindingModifiedVisual(profile, binding);
        RefreshDependsOnStates();
        UpdateSubPageNavVisuals();

        PortProfilePage? activePage = profile.Pages.FirstOrDefault(p =>
            string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase));
        if (activePage is { Searchable: true })
        {
            UpdateSearchableHeaderStats(profile, activePage);
            if (_advancedModifiedOnly)
                ApplyAdvancedFilter();
        }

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

    private void ResetSearchablePageToDefaults(PortLaunchProfile profile, PortProfilePage page)
    {
        SoundRequested?.Invoke(this, "selected");
        var settings = LauncherRuntime.Settings;
        bool touchedIni = false;
        bool touchedControls = false;
        bool touchedSettings = false;

        string? installDir = CurrentProfileInstallDir();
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
                    _settingsIni ??= LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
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
                    settings.SetPortProfileValue(_activeRepo, option.Key, null);
                    touchedSettings = true;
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
        if (touchedSettings)
            LauncherRuntime.Save();

        SetProfileSyncStatus(ok
            ? TextOr("portProfileResetPageDone", "已将该页全部参数恢复为默认值")
            : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), saveError));

        RefreshDependsOnStates();
        UpdateSubPageNavVisuals();
        UpdateSearchableHeaderStats(profile, page);
        ApplyAdvancedFilter();
        UpdatePreview();
    }

    private void UpdateBindingModifiedVisual(PortLaunchProfile profile, OptionBinding binding)
    {
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        bool modified = LauncherPortProfiles.IsModified(profile, binding.Option, stored, _settingsIni, _controlsIni);
        if (binding.ModifiedDot is not null)
            binding.ModifiedDot.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
        if (binding.ResetButton is not null)
            binding.ResetButton.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshDependsOnStates()
    {
        if (_activeProfile is null || _activeOptionBindings.Count == 0)
            return;

        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        string Lookup(string key)
        {
            PortProfileOption? opt = _activeProfile.FindOption(key);
            if (opt is null)
                return stored.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return LauncherPortProfiles.ResolveEffectiveValue(_activeProfile, opt, stored, _settingsIni, _controlsIni);
        }

        foreach (OptionBinding binding in _activeOptionBindings)
        {
            if (binding.Option.DependsOn is null)
                continue;
            bool enabled = LauncherPortProfiles.EvaluateCondition(binding.Option.DependsOn, Lookup);
            if (binding.InputControl is Control ctrl)
                ctrl.IsEnabled = enabled;
            binding.RowRoot.Opacity = enabled ? 1.0 : 0.52;
        }
    }

    private void UpdateSearchableHeaderStats(PortLaunchProfile profile, PortProfilePage page)
    {
        if (_searchableModifiedBadge is null || _searchableModifiedBadgeText is null || _searchableResetAllButton is null)
            return;

        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        int modified = LauncherPortProfiles.CountModified(profile, page, stored, _settingsIni, _controlsIni);

        _searchableModifiedBadgeText.Text = string.Format(CultureInfo.CurrentCulture,
            TextOr("portProfileModifiedCountFormat", "已修改 {0} / {1}"),
            modified, _searchableTotalCount);
        _searchableModifiedBadge.Background = (Brush)Resources[modified > 0 ? "PaneAccentSoftBrush" : "PaneSurfaceBrush"];
        _searchableModifiedBadge.BorderBrush = (Brush)Resources[modified > 0 ? "PaneAccentBrush" : "PaneLineBrush"];
        _searchableModifiedBadgeText.Foreground = (Brush)Resources[modified > 0 ? "PaneOnAccentSoftBrush" : "PaneMutedBrush"];
        _searchableResetAllButton.IsEnabled = modified > 0;
    }

    private void ApplyAdvancedFilter()
    {
        if (_activeProfile is null || _searchableSections.Count == 0)
            return;

        string query = (_advancedSearchQuery ?? string.Empty).Trim().ToLowerInvariant();
        string[] tokens = query.Length > 0
            ? query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            : [];
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        int totalVisible = 0;

        foreach (SearchableSectionEntry section in _searchableSections)
        {
            int sectionVisible = 0;
            foreach (SearchableOptionEntry item in section.Items)
            {
                bool match = true;
                if (_advancedModifiedOnly
                    && !LauncherPortProfiles.IsModified(_activeProfile, item.Option, stored, _settingsIni, _controlsIni))
                {
                    match = false;
                }
                if (match && tokens.Length > 0)
                {
                    foreach (string token in tokens)
                    {
                        if (!item.SearchText.Contains(token, StringComparison.Ordinal))
                        {
                            match = false;
                            break;
                        }
                    }
                }

                item.Container.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match)
                {
                    sectionVisible += 1;
                    totalVisible += 1;
                }
            }
            section.Card.Visibility = sectionVisible > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_searchableEmptyCard is not null)
            _searchableEmptyCard.Visibility = totalVisible == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        _activeRepo.Length > 0 ? LauncherRuntime.InstalledFor(_activeRepo)?.PortDir : null;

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

        ExtraSetsCard.Visibility = _profileExtrasExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExtraArgsCard.Visibility = _profileExtrasExpanded ? Visibility.Visible : Visibility.Collapsed;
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

        PortProfilePage? activePage = _activeProfile.Pages.FirstOrDefault(p =>
            string.Equals(p.Id, _activeProfilePageId, StringComparison.OrdinalIgnoreCase));
        if (activePage is { Searchable: true })
            UpdateSearchableHeaderStats(_activeProfile, activePage);
    }

    private void ApplyPortProfileCornerRadius()
    {
        var navPill = new CornerRadius(_rounded ? 7 : 0);
        var badge = new CornerRadius(_rounded ? 5 : 0);
        foreach (SubPageTabEntry entry in _subPageTabs)
        {
            entry.Button.CornerRadius = navPill;
            entry.CountBadge.CornerRadius = badge;
        }
        if (_searchableModifiedBadge is not null)
            _searchableModifiedBadge.CornerRadius = badge;
        if (_searchableResetAllButton is not null)
            _searchableResetAllButton.CornerRadius = new CornerRadius(_rounded ? 6 : 0);
        ApplyKeybindCornerRadius();
    }

    private Control[] PortProfileFocusStops()
    {
        var stops = new List<Control>
        {
            ProfileReloadButton,
            ProfileOpenDirButton,
        };
        foreach (SubPageTabEntry tab in _subPageTabs)
            stops.Add(tab.Button);
        stops.AddRange(_subPageFocusStops);
        stops.Add(ProfileExtrasToggleButton);
        if (_profileExtrasExpanded)
        {
            stops.Add(NewSetName);
            stops.Add(NewSetValue);
            stops.Add(AddSetButton);
            stops.Add(ExtraArgsBox);
        }
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    private Control? FindPortProfileHorizontalStop(Control focused, int direction)
    {
        Control[] headerRow = [ProfileReloadButton, ProfileOpenDirButton];
        int headerIdx = Array.IndexOf(headerRow, focused);
        if (headerIdx >= 0)
        {
            int next = headerIdx + direction;
            if (next >= 0 && next < headerRow.Length && headerRow[next].IsEnabled && headerRow[next].Visibility == Visibility.Visible)
                return headerRow[next];
            return null;
        }

        foreach (List<Button> row in _subPageTabRows)
        {
            int idx = row.IndexOf((focused as Button)!);
            if (idx >= 0)
            {
                int next = idx + direction;
                if (next >= 0 && next < row.Count && row[next].IsEnabled && row[next].Visibility == Visibility.Visible)
                    return row[next];
                return null;
            }
        }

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
