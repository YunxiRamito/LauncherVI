using System.Globalization;
using System.Threading;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置抽屉「创意工坊」独立页面：统一浏览、筛选、下载安装、更新与卸载
/// 启动器插件、游戏 Mod 与主题包（主题包与个性化商店共用 <see cref="LauncherThemePackStore"/>）。
/// </summary>
public sealed partial class WorkshopPane : UserControl
{
    private const long ProgressUpdateIntervalMs = 60;

    private readonly Dictionary<string, RowState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Button> _dynamicButtons = [];

    private LauncherPluginHost? _pluginHost;
    private LauncherThemePackStore? _themeStore;
    private LauncherThemeInstallRecords? _themeRecords;
    private LauncherThemeCatalogClient? _themeClient;
    private CancellationToken _lifetime;
    private LauncherText? _text;
    private string _language = "zh-CN";

    private IReadOnlyList<WorkshopItem> _items = [];
    private IReadOnlyList<WorkshopInstalledRecord> _installedRecords = [];
    private HashSet<string> _installedThemeIds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, RecordedInstall> _themeRecordMap = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeThemeId;

    private string _kindFilter = "all";
    private string _searchQuery = string.Empty;
    private bool _installedOnly;
    private bool _loading;
    private bool _loadedOnce;
    private string? _highlightedKey;
    private bool _scrollToHighlighted;
    private string? _catalogNotice;

    private Brush _cardBrush = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private Brush _lineBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private Brush _textBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xF3, 0xF5, 0xFB));
    private Brush _mutedBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x96, 0xA1, 0xBE));
    private Brush _accentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x7A, 0xA3));
    private Brush _accentSoftBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x2F, 0x1D, 0x2C));

    public WorkshopPane()
    {
        InitializeComponent();
        UpdateKindFilterVisuals();
    }

    internal event EventHandler? PluginsChanged;
    internal event EventHandler? ThemePackInstalled;
    internal event Action<string>? ThemeSetActiveRequested;
    internal event EventHandler? OpenPluginsRequested;
    internal event Action<string?>? OpenRepositoryPickerRequested;
    internal event EventHandler<string>? SoundRequested;
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    internal void AttachPluginHost(LauncherPluginHost host)
    {
        _pluginHost = host;
    }

    private static string ThemeInstallRecordPath =>
        Path.Combine(LauncherPaths.CacheDir, "theme-packs", "installed.json");

    internal void InitializeThemeStore(LauncherThemePackStore? store, CancellationToken lifetime)
    {
        _themeStore = store;
        _lifetime = lifetime;
        try
        {
            _themeRecords = new LauncherThemeInstallRecords(ThemeInstallRecordPath);
            _themeClient = new LauncherThemeCatalogClient(LauncherHttpAccess.Client);
        }
        catch
        {
            _themeRecords = null;
            _themeClient = null;
        }
    }

    internal void SetActiveThemeId(string? activeThemeId)
    {
        _activeThemeId = activeThemeId;
        if (_loadedOnce)
            RenderList();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _language = text.Language;
        HeadingText.Text = T("settingsWorkshop", "创意工坊");
        SubtitleText.Text = T("workshopSubtitle", "浏览并一键安装启动器插件、游戏 Mod 与主题包。");
        RefreshButtonText.Text = T("workshopRefresh", "刷新");
        SubmitWebButtonText.Text = T("workshopSubmitWeb", "前往投稿");
        DocsWebButtonText.Text = T("workshopDocsWeb", "编写文档");
        SearchBox.PlaceholderText = T("workshopSearchPlaceholder", "搜索插件、Mod、主题、作者或仓库…");
        InstalledOnlyCheckBox.Content = T("workshopInstalledOnly", "仅看已安装");
        FilterAllButton.Content = T("workshopFilterAll", "全部");
        FilterPluginButton.Content = T("workshopFilterPlugin", "插件");
        FilterModButton.Content = T("workshopFilterMod", "Mod");
        FilterThemeButton.Content = T("workshopFilterTheme", "主题");
        AutomationProperties.SetName(RefreshButton, RefreshButtonText.Text);
        AutomationProperties.SetName(SubmitWebButton, SubmitWebButtonText.Text);
        AutomationProperties.SetName(DocsWebButton, DocsWebButtonText.Text);
        RenderList();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        Resources["WorkshopCardBrush"] = card;
        Resources["WorkshopLineBrush"] = line;
        Resources["WorkshopTextBrush"] = text;
        Resources["WorkshopMutedBrush"] = muted;
        Resources["WorkshopAccentBrush"] = accent;
        Resources["WorkshopAccentSoftBrush"] = accentSoft;
        HeaderCard.Background = card;
        HeaderCard.BorderBrush = line;
        UpdateKindFilterVisuals();
        RenderList();
    }

    internal Control[] FocusStops()
    {
        var stops = new List<Control>
        {
            RefreshButton,
            SubmitWebButton,
            DocsWebButton,
            SearchBox,
            InstalledOnlyCheckBox,
            FilterAllButton,
            FilterPluginButton,
            FilterModButton,
            FilterThemeButton,
        };
        stops.AddRange(_dynamicButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
        return stops.ToArray();
    }

    internal void OnOpened()
    {
        ReloadLocalState();
        if (!_loadedOnce && !_loading)
            _ = RefreshCatalogAsync();
        else
            RenderList();
    }

    internal void SetKindFilter(string kind)
    {
        _kindFilter = string.IsNullOrWhiteSpace(kind) ? "all" : kind.ToLowerInvariant();
        _installedOnly = false;
        InstalledOnlyCheckBox.IsChecked = false;
        UpdateKindFilterVisuals();
        OnOpened();
    }

    internal async Task FocusItemAsync(string kind, string id)
    {
        _kindFilter = string.IsNullOrWhiteSpace(kind) ? "all" : kind.ToLowerInvariant();
        _installedOnly = false;
        InstalledOnlyCheckBox.IsChecked = false;
        _searchQuery = string.Empty;
        SearchBox.Text = string.Empty;
        _highlightedKey = ItemKey(kind, id);
        _scrollToHighlighted = true;
        UpdateKindFilterVisuals();

        if (!_loadedOnce && !_loading)
        {
            await RefreshCatalogAsync().ConfigureAwait(true);
        }
        else if (_loadedOnce)
        {
            ReloadLocalState();
            RenderList();
        }
    }

    private string T(string key, string fallback)
    {
        if (_text is null)
            return fallback;
        string val = _text.Get(key);
        return string.IsNullOrWhiteSpace(val) || string.Equals(val, key, StringComparison.Ordinal) ? fallback : val;
    }

    private static string ItemKey(string kind, string id) => $"{kind.ToLowerInvariant()}:{id.ToLowerInvariant()}";

    private void ReloadLocalState()
    {
        _installedRecords = LauncherWorkshopRegistry.Default().Load();
        _installedThemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _themeRecordMap = new Dictionary<string, RecordedInstall>(StringComparer.OrdinalIgnoreCase);
        if (_themeStore is not null)
        {
            foreach (var pack in _themeStore.LoadInstalled())
                _installedThemeIds.Add(pack.Id);
        }
        if (_themeRecords is not null)
        {
            foreach (var pair in _themeRecords.ReadAll())
                _themeRecordMap[pair.Key] = pair.Value;
        }
    }

    internal async Task RefreshCatalogAsync()
    {
        if (_loading)
            return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
        try
        {
            var snapshot = await LauncherWorkshopClient.FetchCatalogAsync(_lifetime).ConfigureAwait(true);
            _items = snapshot.Items;
            _loadedOnce = true;
            _catalogNotice = !string.IsNullOrEmpty(snapshot.ExtensionsError) && !string.IsNullOrEmpty(snapshot.ThemesError)
                ? T("workshopLoadFailed", "无法连接创意工坊目录，请检查网络或代理设置后重试。")
                : null;
            ReloadLocalState();
            RenderList();
        }
        catch (OperationCanceledException)
        {
            // Closing
        }
        catch (Exception ex)
        {
            _catalogNotice = $"{T("workshopLoadFailed", "读取创意工坊目录失败：")} {ex.Message}";
            RenderList();
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        _ = RefreshCatalogAsync();
    }

    private void SubmitWebButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        LauncherPaths.OpenExternal(LauncherWorkshopCatalogParser.WebWorkshopSubmitUrl);
    }

    private void DocsWebButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        LauncherPaths.OpenExternal(LauncherWorkshopCatalogParser.WebWorkshopDocsUrl);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox.Text ?? string.Empty;
        RenderList();
    }

    private void InstalledOnlyCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        _installedOnly = InstalledOnlyCheckBox.IsChecked == true;
        SoundRequested?.Invoke(this, "toggle");
        RenderList();
    }

    private void KindFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string kind)
        {
            _kindFilter = kind;
            SoundRequested?.Invoke(this, "select");
            UpdateKindFilterVisuals();
            RenderList();
        }
    }

    private void UpdateKindFilterVisuals()
    {
        foreach (var btn in new[] { FilterAllButton, FilterPluginButton, FilterModButton, FilterThemeButton })
        {
            bool active = string.Equals(btn.Tag as string, _kindFilter, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? _accentSoftBrush : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            btn.BorderBrush = active ? _accentBrush : _lineBrush;
            btn.Foreground = active ? _accentBrush : _textBrush;
        }
    }

    private HashSet<string> BuiltInPluginIds()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_pluginHost is not null)
        {
            foreach (var p in _pluginHost.Plugins)
            {
                if (p.IsBuiltIn)
                    set.Add(p.Manifest.Id);
            }
        }
        return set;
    }

    private void ClearDynamicButtons()
    {
        foreach (var btn in _dynamicButtons)
            FocusButtonRemoved?.Invoke(btn);
        _dynamicButtons.Clear();
    }

    private void RenderList()
    {
        ClearDynamicButtons();
        ItemsHost.Children.Clear();
        foreach (var row in _states.Values)
            row.ProgressBar = null;

        var builtIns = BuiltInPluginIds();
        string q = _searchQuery.Trim();
        var filtered = _items.Where(item =>
        {
            if (_kindFilter != "all" && !string.Equals(item.Kind, _kindFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            var state = LauncherWorkshopStore.ComputeState(item, _installedRecords, builtIns, _themeRecordMap, _installedThemeIds);
            if (_installedOnly && state is not (WorkshopInstallState.Installed or WorkshopInstallState.UpdateAvailable or WorkshopInstallState.BuiltIn))
                return false;
            if (!string.IsNullOrEmpty(q))
            {
                string hay = $"{item.Id} {item.Author} {item.LocalizedTitle(_language)} {item.LocalizedDescription(_language)} {string.Join(' ', item.TargetRepos)} {string.Join(' ', item.Tags)}";
                if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        })
        .OrderByDescending(i => string.Equals(ItemKey(i.Kind, i.Id), _highlightedKey, StringComparison.OrdinalIgnoreCase))
        .ThenByDescending(i => i.Featured)
        .ThenByDescending(i => i.Downloads)
        .ThenBy(i => i.LocalizedTitle(_language), StringComparer.OrdinalIgnoreCase)
        .ToList();

        if (!string.IsNullOrEmpty(_catalogNotice))
            StatusText.Text = _catalogNotice;
        else if (_loading)
            StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
        else if (filtered.Count == 0)
            StatusText.Text = T("workshopEmpty", "没有匹配的工坊条目。");
        else
            StatusText.Text = string.Format(CultureInfo.CurrentCulture, T("workshopCount", "共 {0} 项工坊内容"), filtered.Count);

        Border? highlightedCard = null;
        foreach (var item in filtered)
        {
            var installState = LauncherWorkshopStore.ComputeState(item, _installedRecords, builtIns, _themeRecordMap, _installedThemeIds);
            var card = BuildCard(item, installState);
            LauncherCornerStyle.Sweep(card);
            ItemsHost.Children.Add(card);
            if (highlightedCard is null && string.Equals(ItemKey(item.Kind, item.Id), _highlightedKey, StringComparison.OrdinalIgnoreCase))
                highlightedCard = card;
        }

        if (_scrollToHighlighted && highlightedCard is not null)
        {
            _scrollToHighlighted = false;
            var targetCard = highlightedCard;
            void BringIntoView()
            {
                DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        targetCard.StartBringIntoView(new BringIntoViewOptions
                        {
                            AnimationDesired = false,
                            VerticalAlignmentRatio = 0.5,
                        });
                    }
                    catch { }
                });
            }
            if (targetCard.IsLoaded)
            {
                BringIntoView();
            }
            else
            {
                void OnCardLoaded(object sender, RoutedEventArgs args)
                {
                    targetCard.Loaded -= OnCardLoaded;
                    BringIntoView();
                }
                targetCard.Loaded += OnCardLoaded;
            }
        }
    }

    private Border BuildCard(WorkshopItem item, WorkshopInstallState state)
    {
        string key = ItemKey(item.Kind, item.Id);
        _states.TryGetValue(key, out var rowState);
        bool isHighlighted = string.Equals(key, _highlightedKey, StringComparison.OrdinalIgnoreCase);

        var card = new Border
        {
            Background = _cardBrush,
            BorderBrush = isHighlighted ? _accentBrush : _lineBrush,
            BorderThickness = new Thickness(isHighlighted ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
        };

        var root = new StackPanel { Spacing = 8 };

        // Top row: Title + Kind badge
        var topGrid = new Grid { ColumnSpacing = 10 };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 2 };
        titleStack.Children.Add(new TextBlock
        {
            Text = item.LocalizedTitle(_language),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        var metaParts = new List<string>
        {
            $"{T("workshopAuthorPrefix", "作者：")}{item.DisplayAuthor}",
            $"v{item.Version}",
        };
        if (item.SizeBytes > 0)
            metaParts.Add(FormatBytes(item.SizeBytes));
        if (item.Downloads > 0)
            metaParts.Add($"↓ {item.Downloads}");
        titleStack.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 11.5,
            Foreground = _mutedBrush,
        });
        topGrid.Children.Add(titleStack);

        var kindBadge = new Border
        {
            Background = _accentSoftBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = KindLabel(item.Kind),
                FontSize = 11,
                Foreground = _accentBrush,
            },
        };
        Grid.SetColumn(kindBadge, 1);
        topGrid.Children.Add(kindBadge);
        root.Children.Add(topGrid);

        // Description
        string desc = item.LocalizedDescription(_language);
        if (!string.IsNullOrWhiteSpace(desc))
        {
            root.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12.5,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        if (!string.IsNullOrWhiteSpace(item.Changelog))
        {
            root.Children.Add(new TextBlock
            {
                Text = $"{T("workshopChangelogPrefix", "更新说明：")}{item.Changelog}",
                FontSize = 11.5,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Target repos hint (mods only)
        if (string.Equals(item.Kind, "mod", StringComparison.OrdinalIgnoreCase) && item.TargetRepos.Count > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = $"{T("workshopTargetRepos", "适配仓库：")}{string.Join(" / ", item.TargetRepos)}",
                FontSize = 11.5,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Active progress or row message
        if (rowState is not null && rowState.Busy)
        {
            double progressValue = rowState.Progress;
            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(progressValue * 100.0, 0, 100),
                IsIndeterminate = progressValue <= 0,
                Height = 4,
            };
            rowState.ProgressBar = progressBar;
            root.Children.Add(progressBar);
        }
        if (rowState is not null && !string.IsNullOrWhiteSpace(rowState.Message))
        {
            root.Children.Add(new TextBlock
            {
                Text = rowState.Message,
                FontSize = 11.5,
                Foreground = rowState.IsError ? _accentBrush : _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Action row
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bool busy = rowState?.Busy == true;

        if (state == WorkshopInstallState.BuiltIn)
        {
            actions.Children.Add(new Border
            {
                Background = _accentSoftBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5, 10, 5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = T("workshopBuiltIn", "随启动器内置"), FontSize = 12, Foreground = _accentBrush },
            });
            var manageBtn = CreateActionButton(T("workshopOpenPlugins", "前往插件管理"), primary: true, enabled: !busy, $"WorkshopOpenPlugins_{item.Id}");
            manageBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                OpenPluginsRequested?.Invoke(this, EventArgs.Empty);
            };
            actions.Children.Add(manageBtn);
        }
        else if (state == WorkshopInstallState.RepoExtraOnly)
        {
            actions.Children.Add(new Border
            {
                Background = _accentSoftBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5, 10, 5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = T("workshopRepoExtra", "随仓库可选组件部署"), FontSize = 12, Foreground = _mutedBrush },
            });
            string? preferredRepo = item.TargetRepos.FirstOrDefault();
            var repoBtn = CreateActionButton(T("workshopOpenRepo", "选择适配仓库"), primary: true, enabled: !busy, $"WorkshopOpenRepo_{item.Id}");
            repoBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                OpenRepositoryPickerRequested?.Invoke(preferredRepo);
            };
            actions.Children.Add(repoBtn);
        }
        else if (state == WorkshopInstallState.NotInstalled || state == WorkshopInstallState.UpdateAvailable)
        {
            string label = state == WorkshopInstallState.UpdateAvailable
                ? T("workshopUpdate", "更新")
                : T("workshopInstall", "安装");
            var installBtn = CreateActionButton(label, primary: true, enabled: !busy, $"WorkshopInstall_{item.Kind}_{item.Id}");
            installBtn.Click += (_, _) => _ = InstallItemAsync(item);
            actions.Children.Add(installBtn);

            if (state == WorkshopInstallState.UpdateAvailable)
            {
                var removeBtn = CreateActionButton(T("workshopUninstall", "卸载"), primary: false, enabled: !busy, $"WorkshopUninstall_{item.Kind}_{item.Id}");
                removeBtn.Click += (_, _) => UninstallItem(item);
                actions.Children.Add(removeBtn);
            }
        }
        else if (state == WorkshopInstallState.Installed)
        {
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            {
                bool isActive = string.Equals(_activeThemeId, item.Id, StringComparison.OrdinalIgnoreCase);
                var applyBtn = CreateActionButton(
                    isActive ? T("workshopActiveTheme", "当前主题") : T("workshopApplyTheme", "立即应用"),
                    primary: !isActive,
                    enabled: !busy && !isActive,
                    $"WorkshopApplyTheme_{item.Id}");
                applyBtn.Click += (_, _) =>
                {
                    SoundRequested?.Invoke(this, "selected");
                    ThemeSetActiveRequested?.Invoke(item.Id);
                };
                actions.Children.Add(applyBtn);
            }
            else
            {
                var openBtn = CreateActionButton(T("workshopOpenFolder", "打开目录"), primary: false, enabled: !busy, $"WorkshopOpen_{item.Kind}_{item.Id}");
                openBtn.Click += (_, _) =>
                {
                    SoundRequested?.Invoke(this, "selected");
                    var rec = _installedRecords.FirstOrDefault(r =>
                        string.Equals(r.Kind, item.Kind, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                    if (rec is not null && Directory.Exists(rec.InstalledPath))
                        LauncherPaths.RevealInExplorer(rec.InstalledPath);
                };
                actions.Children.Add(openBtn);
            }

            var uninstallBtn = CreateActionButton(T("workshopUninstall", "卸载"), primary: false, enabled: !busy, $"WorkshopUninstall_{item.Kind}_{item.Id}");
            uninstallBtn.Click += (_, _) => UninstallItem(item);
            actions.Children.Add(uninstallBtn);
        }

        if (!string.IsNullOrWhiteSpace(item.SourceUrl))
        {
            var srcBtn = CreateActionButton(T("workshopSource", "源码/详情"), primary: false, enabled: true, $"WorkshopSource_{item.Kind}_{item.Id}");
            srcBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                LauncherPaths.OpenExternal(item.SourceUrl);
            };
            actions.Children.Add(srcBtn);
        }

        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private Button CreateActionButton(string label, bool primary, bool enabled, string automationId)
    {
        var btn = new Button
        {
            Content = label,
            IsEnabled = enabled,
            MinHeight = 30,
            Padding = new Thickness(12, 4, 12, 4),
            Background = primary ? _accentSoftBrush : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = primary ? _accentBrush : _lineBrush,
            BorderThickness = new Thickness(1),
            Foreground = primary ? _accentBrush : _textBrush,
            FontSize = 12,
        };
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, label);
        _dynamicButtons.Add(btn);
        FocusButtonCreated?.Invoke(btn);
        return btn;
    }

    private async Task InstallItemAsync(WorkshopItem item)
    {
        SoundRequested?.Invoke(this, "selected");
        string key = ItemKey(item.Kind, item.Id);
        var state = _states.TryGetValue(key, out var existing) ? existing : new RowState();
        if (state.Busy)
            return;
        state.Busy = true;
        state.IsError = false;
        state.Progress = 0;
        state.ProgressBar = null;
        Interlocked.Exchange(ref state.LastProgressUiTick, 0);
        Interlocked.Exchange(ref state.ProgressDispatchPending, 0);
        state.Message = T("workshopDownloading", "正在下载并校验安装包…");
        _states[key] = state;
        RenderList();

        try
        {
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            {
                if (_themeStore is null || _themeClient is null || item.ThemeEntry is null)
                {
                    state.IsError = true;
                    state.Message = T("workshopThemeUnavailable", "主题包商店暂不可用。");
                    return;
                }
                string cacheDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "theme-packs"));
                var progress = new InlineProgress<LauncherThemeDownloadProgress>(p =>
                {
                    double ratio = p.Total > 0 ? Math.Clamp((double)p.Received / p.Total, 0.0, 0.95) : 0;
                    ReportRowProgress(state, ratio);
                });
                string downloaded = await _themeClient.DownloadAsync(item.ThemeEntry, cacheDir, progress, _lifetime).ConfigureAwait(true);
                try
                {
                    // If updating an existing theme, remove the old folder first.
                    if (_installedThemeIds.Contains(item.Id))
                        _themeStore.Uninstall(item.Id);
                    await _themeStore.InstallArchiveAsync(downloaded, _lifetime).ConfigureAwait(true);
                    _themeRecords?.Record(item.ThemeEntry.Id, item.ThemeEntry.Version, DateTimeOffset.UtcNow);
                }
                finally
                {
                    try { if (File.Exists(downloaded)) File.Delete(downloaded); } catch { }
                }

                _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, "theme", CancellationToken.None);
                state.Progress = 1.0;
                state.Message = T("workshopInstalledOk", "安装完成！");
                ReloadLocalState();
                ThemePackInstalled?.Invoke(this, EventArgs.Empty);
                return;
            }

            var extProgress = new InlineProgress<double>(p => ReportRowProgress(state, p));
            var result = await LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
                item,
                requestedRepo: null,
                extProgress,
                _lifetime,
                language: _language).ConfigureAwait(true);

            state.IsError = !result.Ok;
            state.Message = result.Message;
            if (result.Ok)
            {
                _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, item.Kind, CancellationToken.None);
                if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) && _pluginHost is not null)
                {
                    _pluginHost.ScanForNew();
                    PluginsChanged?.Invoke(this, EventArgs.Empty);
                }
                ReloadLocalState();
            }
        }
        catch (OperationCanceledException)
        {
            state.Message = string.Empty;
        }
        catch (Exception ex)
        {
            state.IsError = true;
            state.Message = ex.Message;
        }
        finally
        {
            state.Busy = false;
            state.ProgressBar = null;
            RenderList();
        }
    }

    private void ReportRowProgress(RowState state, double progress)
    {
        double clamped = Math.Clamp(progress, 0.0, 1.0);
        state.Progress = clamped;

        long now = Environment.TickCount64;
        bool forceFinal = clamped >= 1.0;
        long lastTick = Interlocked.Read(ref state.LastProgressUiTick);
        if (!forceFinal && now - lastTick < ProgressUpdateIntervalMs)
            return;

        if (!forceFinal)
        {
            if (Interlocked.CompareExchange(ref state.LastProgressUiTick, now, lastTick) != lastTick)
                return;
        }
        else
        {
            Interlocked.Exchange(ref state.LastProgressUiTick, now);
        }

        if (Interlocked.Exchange(ref state.ProgressDispatchPending, 1) != 0)
            return;

        if (!DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref state.ProgressDispatchPending, 0);
                if (!state.Busy)
                    return;
                var bar = state.ProgressBar;
                if (bar is null)
                    return;
                double current = state.Progress;
                bool indeterminate = current <= 0;
                if (bar.IsIndeterminate != indeterminate)
                    bar.IsIndeterminate = indeterminate;
                if (!indeterminate)
                    bar.Value = Math.Clamp(current * 100.0, 0, 100);
            }))
        {
            Interlocked.Exchange(ref state.ProgressDispatchPending, 0);
        }
    }

    private void UninstallItem(WorkshopItem item)
    {
        SoundRequested?.Invoke(this, "selected");
        string key = ItemKey(item.Kind, item.Id);
        var state = _states.TryGetValue(key, out var existing) ? existing : new RowState();
        _states[key] = state;

        try
        {
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            {
                if (_themeStore is not null)
                {
                    _themeStore.Uninstall(item.Id);
                    _themeRecords?.Prune(_themeStore.LoadInstalled().Select(p => p.Id));
                    state.IsError = false;
                    state.Message = T("workshopUninstalledOk", "已卸载。");
                    ReloadLocalState();
                    ThemePackInstalled?.Invoke(this, EventArgs.Empty);
                }
            }
            else
            {
                if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) && _pluginHost is not null)
                {
                    var (ok, msg) = _pluginHost.Remove(item.Id);
                    LauncherWorkshopRegistry.Default().Remove("plugin", item.Id);
                    state.IsError = !ok;
                    state.Message = msg;
                    PluginsChanged?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    var res = LauncherWorkshopStore.UninstallExtension(item.Kind, item.Id);
                    state.IsError = !res.Ok;
                    state.Message = res.Message;
                }
                ReloadLocalState();
            }
        }
        catch (Exception ex)
        {
            state.IsError = true;
            state.Message = ex.Message;
        }
        RenderList();
    }

    private string KindLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "plugin" => T("workshopFilterPlugin", "插件"),
        "mod" => T("workshopFilterMod", "Mod"),
        "theme" => T("workshopFilterTheme", "主题"),
        _ => kind,
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class RowState
    {
        private double _progress;

        public bool Busy { get; set; }
        public double Progress
        {
            get => Volatile.Read(ref _progress);
            set => Volatile.Write(ref _progress, value);
        }
        public string Message { get; set; } = string.Empty;
        public bool IsError { get; set; }
        public ProgressBar? ProgressBar { get; set; }
        public long LastProgressUiTick;
        public int ProgressDispatchPending;
    }
}
