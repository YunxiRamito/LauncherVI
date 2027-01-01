using System.Globalization;
using System.Threading;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 「创意工坊」的发现页：统一浏览、筛选、下载安装、更新与卸载
/// 启动器插件、游戏 Mod 与主题包（主题包与个性化商店共用 <see cref="LauncherThemePackStore"/>）。
/// </summary>
public sealed partial class WorkshopPane : UserControl
{
    private Engine.LauncherPortOperation _deployment = null!;
    private Engine.LauncherUpdateCoordinator _updateTracker = null!;
    private RepositoryAccess _repos = null!;
    private WindowSettings _access = null!;
    private LauncherPresets _presetService = null!;
    internal void AttachServices(Engine.LauncherPortOperation deployment, Engine.LauncherUpdateCoordinator transfers, RepositoryAccess repos, WindowSettings access)
    {
        _deployment = deployment;
        _updateTracker = transfers;
        _repos = repos;
        _access = access;
        _presetService = new(access.Read, repos.Read, deployment, access.TryCommit);
    }

    private const long ProgressUpdateIntervalMs = 60;

    private readonly Dictionary<string, RowState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Button> _dynamicButtons = [];
    private readonly List<Control> _picks = [];
    private readonly bool _animateDetails = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;

    private LauncherPluginHost? _pluginHost;
    private LauncherThemePackStore? _themeStore;
    private bool _themeReadFailed = true;
    private LauncherThemeInstallRecords? _themeRecords;
    private LauncherThemeCatalogClient? _themeClient;
    private CancellationToken _lifetime;
    private LauncherText? _text;
    private string _language = "zh-CN";

    private IReadOnlyList<WorkshopItem> _items = [];
    private IReadOnlyList<WorkshopInstalledRecord> _installedRecords = [];
    private IReadOnlyList<ModTargetBuild> _packBuilds = [];
    private readonly HashSet<string> _installedThemeIds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, RecordedInstall> _themeRecordMap = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeThemeId;

    private string _kindFilter = "all";
    private WorkshopSortMode _sortMode = WorkshopSortMode.Newest;
    private bool _sortSyncing;
    private DispatcherQueueTimer? _searchDelay;
    internal Button ClearFilterControl => ClearFiltersButton;
    internal void StopSearchDelay() => _searchDelay?.Stop();
    private string _searchQuery = string.Empty;
    private bool _installedOnly;
    private bool _batchSelectMode;
    private bool _loading;
    private Task _catalogRefresh = Task.CompletedTask;
    private bool _extensionsUnavailable;
    private bool _themesUnavailable;
    private bool _themesPartial;
    private bool _inventoryDirty;
    private bool _loadedOnce;
    private int _focusGeneration;
    private string? _highlightedKey;
    private bool _scrollToHighlighted;
    internal LauncherDialogTheme DialogTheme { get; set; }
    private bool _rounded = true;
    private string? _catalogNotice;

    private readonly Brush _cardBrush;
    private readonly Brush _lineBrush;
    private readonly Brush _textBrush;
    private readonly Brush _mutedBrush;
    private readonly Brush _accentBrush;
    private readonly Brush _accentSoftBrush;
    private readonly Brush _onAccentSoftBrush;

    public WorkshopPane()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            LauncherOnlineStatus.Changed += WorkshopNetworkChanged;
            ApplyWorkshopNetwork();
        };
        Unloaded += (_, _) => LauncherOnlineStatus.Changed -= WorkshopNetworkChanged;
        _cardBrush = (Brush)Resources["WorkshopCardBrush"];
        _lineBrush = (Brush)Resources["WorkshopLineBrush"];
        _textBrush = (Brush)Resources["WorkshopTextBrush"];
        _mutedBrush = (Brush)Resources["WorkshopMutedBrush"];
        _accentBrush = (Brush)Resources["WorkshopAccentBrush"];
        _accentSoftBrush = (Brush)Resources["WorkshopAccentSoftBrush"];
        _onAccentSoftBrush = (Brush)Resources["WorkshopOnAccentSoftBrush"];
        LauncherSearchTheme.Apply(SearchBox, _accentBrush, _lineBrush, highContrast: false);
        if (_animateDetails)
        {
            LauncherButtonMotion.AttachFade(SaveActions);
            LauncherButtonMotion.AttachFade(BatchHost);
            LauncherButtonMotion.AttachFade(SubmitWebButton);
            LauncherButtonMotion.AttachFade(ShareSaveButton);
            LauncherButtonMotion.AttachFade(PresetTargetText);
            LauncherButtonMotion.AttachFade(InstalledOnlyCheckBox);
            LauncherButtonMotion.AttachFade(PacksOnlyCheckBox);
            LauncherButtonMotion.AttachFade(LibraryButton);
            LauncherButtonMotion.AttachFade(SortComboBox);
            LauncherButtonMotion.AttachFade(ThemeManagementScroll);
            LauncherButtonMotion.AttachFade(ThemeManagementStatus);
            LauncherButtonMotion.AttachFade(ThemeAnimationCheckBox);
            LauncherButtonMotion.AttachFade(ThemeSoundCheckBox);
            LauncherButtonMotion.AttachFade(ThemeDualModeCheckBox);
            // Items are replaced as a batch on filter or column changes. Animating
            // every removal and reinsertion can hide a populated list for several
            // frames and retains full-size previews from the previous column count.
        }
        // Keep the workshop card grid transition-free so switching tabs/filters never
        // leaves overlapping ghost cards or stalls layout with per-card animation batches.
        ItemsHost.ChildrenTransitions = null;
        StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            ToolTipService.SetToolTip(StatusText, StatusText.Text);
            _statusExpanded = false;
            StatusText.MaxLines = 2;
            UpdateStatusExpandButton();
        });
        ItemsHost.SizeChanged += (_, args) => ArrangeTiles(args.NewSize.Width);
        if (_animateDetails)
        {
            LauncherButtonMotion.AttachFade(PresetTools);
            LauncherButtonMotion.AttachFade(PresetEmptyPanel);
            foreach (var button in PresetButtons) LauncherButtonMotion.AttachFade(button);
        }
        UpdateKindFilterVisuals();
    }

    // Keep both workshop forms on the same palette, with one native title and scroll presenter.
    private ContentDialog WorkshopForm(string id, string title, StackPanel body, string? primary, string? secondary = null)
    {
        var dialog = LauncherDialog.Create(XamlRoot, DialogTheme, title, body, primary, secondary,
            T(primary is null ? "close" : "cancel", ""), ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, id);
        LauncherCornerStyle.Sweep(body, _rounded);
        return dialog;
    }

    private readonly WorkshopInstallNotifications _installNotifications = new();
    internal IModuleNotifications<EventArgs> PluginsChanged => _installNotifications.Plugins;
    internal IModuleNotifications<EventArgs> ModsChanged => _installNotifications.Mods;
    internal IModuleNotifications<EventArgs> ThemePackInstalled => _installNotifications.Themes;
    internal event Action<string>? ThemeSetActiveRequested;
    internal event EventHandler? OpenPluginsRequested;
    internal event EventHandler? OpenAccountSettingsRequested;
    internal event Action<string?>? OpenRepositoryPickerRequested;

    private bool _loginPromptOpen;
    private bool _statusExpanded;

    private void StatusText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        UpdateStatusExpandButton();

    private void StatusText_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (StatusExpandButton.Visibility != Visibility.Visible) return;
        ToggleStatusExpanded();
    }

    private void StatusExpandButton_Click(object sender, RoutedEventArgs e) => ToggleStatusExpanded();

    private void ToggleStatusExpanded()
    {
        _statusExpanded = !_statusExpanded;
        StatusText.MaxLines = _statusExpanded ? 0 : 2;
        SoundRequested?.Invoke(this, "select");
        UpdateStatusExpandButton();
    }

    private void UpdateStatusExpandButton()
    {
        bool hasOverflow = _statusExpanded || StatusText.IsTextTrimmed ||
            (StatusText.Text is { Length: > 0 } text && text.Count(c => c == '\n') >= 2);
        StatusExpandButton.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        string label = _statusExpanded
            ? T("workshopStatusCollapse", "收起")
            : T("workshopStatusExpand", "展开详情");
        StatusExpandButton.Content = label;
        AutomationProperties.SetName(StatusExpandButton, label);
    }

    private async Task PromptLoginAsync(string message)
    {
        StatusText.Text = message;
        if (_loginPromptOpen || _lifetime.IsCancellationRequested || XamlRoot is not { } root)
            return;
        _loginPromptOpen = true;
        try
        {
            var dialog = LauncherDialog.Create(
                root,
                DialogTheme,
                T("aiSignInTitle", "需要登录账号"),
                LauncherDialog.Text(message, DialogTheme),
                primaryButtonText: T("workshopGoLogin", "前往登录"),
                closeButtonText: T("cancel", "取消"),
                defaultButton: ContentDialogButton.Primary);
            AutomationProperties.SetAutomationId(dialog, "WorkshopLoginPromptDialog");
            var res = await LauncherDialog.ShowSerializedAsync(dialog, "workshop").ConfigureAwait(true);
            if (res != ContentDialogResult.Primary || _lifetime.IsCancellationRequested)
            {
                SoundRequested?.Invoke(this, "back");
                return;
            }
            SoundRequested?.Invoke(this, "selected");
            if (OpenAccountSettingsRequested is not null)
            {
                OpenAccountSettingsRequested.Invoke(this, EventArgs.Empty);
                return;
            }
            for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is SettingsPane pane)
                {
                    pane.SelectAccountCategory();
                    return;
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }
        finally
        {
            _loginPromptOpen = false;
        }
    }
    internal event EventHandler<string>? SoundRequested;
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    // Transfer summaries may also be shown on the Mods page. The catalog
    // itself should only build rows while its own page is actually in use.
    private bool IsWorkshopPageActive => !_themeManagement && Visibility == Visibility.Visible && CanShowSummary?.Invoke() != false;

    internal void RefreshLocalStateIfLoaded()
    {
        _ = RecountModUpdatesAsync();
        if (!_loadedOnce || !IsWorkshopPageActive)
        {
            _inventoryDirty = true;
            return;
        }
        ReloadLocalState();
        RenderList();
    }

    internal void AttachPluginHost(LauncherPluginHost host)
    {
        _pluginHost = host;
        host.ModRepairHandler = HandlePluginModRepairAsync;
    }

    private async Task<(bool Ok, string Message)> HandlePluginModRepairAsync(ModBridgeSnapshot expected, CancellationToken cancellation)
    {
        if (WorkshopOffline) return (false, CatalogReadOnlyMessage);
        using var op = _deployment.TryEnter();
        if (op is null)
            return (false, T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));

        IReadOnlyList<WorkshopItem> catalog = _modUpdateCatalog ?? [];
        if (!catalog.Any(i => i.Kind == "mod" && i.Id.Equals(expected.ModId, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(cancellation).ConfigureAwait(true)).Items;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LauncherLog.Write("workshop", $"Plugin repair catalog fetch skipped: {error.Message}");
            }
        }

        string language = _language;
        var res = await Task.Run(() => LauncherWorkshopStore.RepairModByIdAsync(
            expected, cancellation, catalogOverride: catalog, language: language), cancellation);

        if (res.Ok)
        {
            ReloadLocalState();
            if (_loadedOnce) RenderList();
            _installNotifications.ModsChanged();
        }
        return res;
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
        if (string.Equals(_activeThemeId, activeThemeId, StringComparison.OrdinalIgnoreCase)) return;
        _activeThemeId = activeThemeId;
        if (_themeManagement) RenderInstalledThemes();
        else if (_loadedOnce)
            RenderList();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _language = text.Language;
        ToolTipService.SetToolTip(SearchBox, T("workshopSubtitle", ""));
        RefreshButtonText.Text = T("workshopRefresh", "刷新");
        SubmitWebButtonText.Text = T("workshopSubmitWeb", "前往投稿");
        SearchBox.PlaceholderText = T("workshopSearchPlaceholder", "搜索插件、Mod、主题、作者或仓库…");
        InstalledOnlyCheckBox.Content = T("workshopInstalledOnly", "仅看已安装");
        string packsOnly = PackText("仅看模组包", "僅看模組包", "Mod packs only", "Mod パックのみ");
        PacksOnlyCheckBox.Content = packsOnly;
        AutomationProperties.SetName(PacksOnlyCheckBox, packsOnly);
        FilterPresetText.Text = P("Tab");
        AutomationProperties.SetName(FilterPresetButton, FilterPresetText.Text);
        FilterAllButton.Content = T("workshopFilterAll", "全部");
        FilterPluginButton.Content = T("workshopFilterPlugin", "插件");
        FilterModButton.Content = T("workshopFilterMod", "Mod");
        FilterThemeButton.Content = T("workshopFilterTheme", "主题");
        ThemeAnimationCheckBox.Content = ThemeAnimationLabel;
        ThemeSoundCheckBox.Content = ThemeSoundLabel;
        ThemeDualModeCheckBox.Content = ThemeDualModeLabel;
        BrowseThemesButton.Content = T("workshopBrowseThemes", "浏览工坊主题");
        ImportThemeButton.Content = T("workshopImportTheme", "从本地导入");
        if (_themeManagement) RenderInstalledThemes();
        FilterSaveText.Text = T("savesSection", "存档");
        AutomationProperties.SetName(FilterSaveButton, FilterSaveText.Text);
        UpdateSaveToolbar();
        AutomationProperties.SetName(RefreshButton, RefreshButtonText.Text);
        UpdateSortComboBox();
        UpdateLibraryButton();
        ToolTipService.SetToolTip(RefreshButton, RefreshButtonText.Text);
        AutomationProperties.SetName(SubmitWebButton, SubmitWebButtonText.Text);
        UpdateStatusExpandButton();
        UpdateWorkshopSearchHint();
        ClearFiltersButton.Content = T("workshopClearFilters", "清除筛选");
        NoMatchesTitle.Text = T("workshopEmpty", "没有匹配的工坊条目。");
        RenderList();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        PaneAdaptivePalette.ApplyBase(Resources, "Workshop", card, line, text, muted, accent, accentSoft);
    }

    internal void ApplyExtendedPalette(Brush surface, Brush onAccentSoft, bool highContrast = false)
    {
        PaneAdaptivePalette.ApplyExtended(Resources, "Workshop", surface, onAccentSoft, highContrast);
        LauncherSearchTheme.Apply(SearchBox, highContrast ? _accentSoftBrush : _accentBrush, _lineBrush, highContrast);
        // Finish the owner's localization + palette pass with a single list rebuild.
        UpdateKindFilterVisuals();
        RenderList();
    }

    internal void ApplyCornerRadius(CornerRadius radius)
    {
        _rounded = radius.TopLeft > 0;
        var cardDesign = new CornerRadius(8);
        var controlDesign = new CornerRadius(6);

        LauncherCornerStyle.Apply(HeaderCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        LauncherCornerStyle.Apply(SortComboBox, Control.CornerRadiusProperty, controlDesign, _rounded);
        foreach (var button in new[]
                 {
                     RefreshButton, LibraryButton, SubmitWebButton, StatusExpandButton,
                     FilterAllButton, FilterPluginButton, FilterModButton, FilterThemeButton,
                     BrowseThemesButton, ImportThemeButton,
                     FilterSaveButton, ShareSaveButton, MySavesButton, SaveFilterButton, ClearFiltersButton,
                 })
        {
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        }
        foreach (var button in PresetButtons)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        foreach (var button in _dynamicButtons)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        LauncherCornerStyle.Sweep(BatchHost, _rounded);
        LauncherCornerStyle.Sweep(ItemsHost, _rounded);
        LauncherCornerStyle.Sweep(ThemeManagementScroll, _rounded);
    }

    private Button PublishAction => _kindFilter switch
    {
        "save" => ShareSaveButton,
        "preset" => PresetPublishButton,
        _ => SubmitWebButton,
    };

    private Button[] CategoryButtons => [FilterAllButton, FilterPluginButton, FilterModButton, FilterThemeButton, FilterSaveButton, FilterPresetButton];

    private Control[] SecondaryControls => _kindFilter switch
    {
        "save" => [MySavesButton, SaveFilterButton],
        "preset" => [PresetScopeButton, PresetFilterButton, PresetSaveButton],
        "mod" => [InstalledOnlyCheckBox, PacksOnlyCheckBox],
        "theme" => [InstalledOnlyCheckBox, ThemeAnimationCheckBox, ThemeSoundCheckBox, ThemeDualModeCheckBox],
        _ => [InstalledOnlyCheckBox],
    };

    internal Control[] FocusStops()
    {
        if (_themeManagement)
            return [BrowseThemesButton, ImportThemeButton, ThemeBatchButton, .. _picks.Where(p => p.IsLoaded),
                .. _dynamicButtons.Where(button => button.IsEnabled && button.IsLoaded)];
        var stops = new List<Control> { StatusExpandButton, SearchBox, SortComboBox, RefreshButton, LibraryButton, PublishAction };
        if (NoMatches.Visibility == Visibility.Visible) stops.Add(ClearFiltersButton);
        stops.AddRange(CategoryButtons);
        stops.AddRange(SecondaryControls);
        if (_kindFilter == "preset" && PresetEmptyPanel.Visibility == Visibility.Visible)
            stops.Add(PresetEmptyButton);
        stops.RemoveAll(control => !control.IsEnabled || control.Visibility != Visibility.Visible);
        stops.AddRange(_picks.Where(control => control.IsLoaded));
        stops.AddRange(_dynamicButtons.Where(b => b.IsLoaded && b.IsEnabled && b.Visibility == Visibility.Visible));
        return stops.ToArray();
    }

    private int _inventoryGeneration, _cardGeneration;
    private bool _openingQueued;

    internal void OnOpened()
    {
        StopSearchDelay();
        if (_themeManagement)
        {
            EnsureThemeArtwork();
            return;
        }
        if (!_cardsComplete) NoMatches.Visibility = Visibility.Collapsed;
        if (_kindFilter == "preset") { _ = LoadPresetsAsync(); return; }
        if (_kindFilter == "save") { _ = LoadSavesAsync(); return; }
        // Opening the settings rail and selecting the category can run in the
        // same dispatch. Let the pane paint before touching disk or creating cards.
        if (_openingQueued || _loading || _lifetime.IsCancellationRequested) return;
        if (!_loadedOnce) StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
        _openingQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _openingQueued = false;
            if (_lifetime.IsCancellationRequested || !IsWorkshopPageActive ||
                _kindFilter is "preset" or "save" || _loading) return;
            _ = _loadedOnce && !_reloadOnReconnect ? RefreshInventoryAsync() : RefreshCatalogAsync();
        });
    }

    private async Task RefreshInventoryAsync()
    {
        try
        {
            // A second instance may have cleared history or changed favorites while we were away.
            bool dirty = _inventoryDirty;
            var inventory = ReloadInventoryAsync();
            int generation = _inventoryGeneration;
            await ReloadWorkshopLibraryAsync();
            if (!await inventory || generation != _inventoryGeneration || _lifetime.IsCancellationRequested ||
                !IsWorkshopPageActive || _kindFilter is "preset" or "save") return;
            if (dirty || !_cardsComplete || _renderedInventory != _inventoryKey ||
                !_renderedLibrary.Favorites.SetEquals(_library.Favorites) || !_renderedLibrary.Recent.SequenceEqual(_library.Recent))
                RenderList();
            ShowPendingResult();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Inventory unavailable: {error.GetType().Name}");
            if (!_lifetime.IsCancellationRequested && _kindFilter is not ("preset" or "save"))
                StatusText.Text = T("workshopLoadFailed", "");
        }
    }

    private void ShowPendingResult()
    {
        if (_pendingTransferResult is { } result && !_loading && Visibility == Visibility.Visible)
        {
            StatusText.Text = result;
            _pendingTransferResult = null;
        }
    }

    internal void SetKindFilter(string kind)
    {
        string next = string.IsNullOrWhiteSpace(kind) ? "all" : kind.ToLowerInvariant();
        bool unchanged = string.Equals(_kindFilter, next, StringComparison.OrdinalIgnoreCase)
            && _libraryView == LibraryView.All
            && string.IsNullOrEmpty(_searchQuery)
            && !_installedOnly
            && PacksOnlyCheckBox.IsChecked != true
            && ThemeAnimationCheckBox.IsChecked != true && ThemeSoundCheckBox.IsChecked != true
            && ThemeDualModeCheckBox.IsChecked != true
            && !_batchSelectMode
            && _highlightedKey is null
            && ItemsHost.Children.Count > 0;
        if (!unchanged)
        {
            _batchSelectMode = false;
            _kindFilter = next;
            PacksOnlyCheckBox.IsChecked = false;
            ResetThemeTags();
            _libraryView = LibraryView.All;
            _highlightedKey = null;
            _scrollToHighlighted = false;
            _searchQuery = "";
            SearchBox.Text = "";
            _installedOnly = false;
            InstalledOnlyCheckBox.IsChecked = false;
            // The inventory refresh is queued. Retire old cards and their pending
            // append callbacks before the new category becomes interactive.
            ++_cardGeneration;
            ClearRenderedItems();
            if (next is not ("preset" or "save"))
                StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
            UpdateKindFilterVisuals();
        }
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        OnOpened();
        if (next == "theme" && IsWorkshopPageActive)
            FilterThemeButton.Focus(FocusState.Programmatic);
    }

    internal async Task FocusItemAsync(string kind, string id)
    {
        SetItemFocus(kind, id);
        bool missing = !_items.Any(i => i.Kind == kind && i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (_loading || !_loadedOnce || (kind == "plugin" && (_extensionsUnavailable || missing)) ||
            (kind == "theme" && (_themesUnavailable || _themesPartial || missing)))
        {
            await RefreshCatalogAsync().ConfigureAwait(true);
        }
        else if (_loadedOnce)
        {
            ReloadLocalState();
            RenderList();
        }
    }

    private void SetItemFocus(string kind, string id)
    {
        _focusGeneration++;
        _batchSelectMode = false;
        _kindFilter = string.IsNullOrWhiteSpace(kind) ? "all" : kind.ToLowerInvariant();
        PacksOnlyCheckBox.IsChecked = false;
        ResetThemeTags();
        _libraryView = LibraryView.All;
        _installedOnly = false;
        InstalledOnlyCheckBox.IsChecked = false;
        _searchQuery = string.Empty;
        SearchBox.Text = string.Empty;
        _highlightedKey = ItemKey(kind, id);
        _scrollToHighlighted = true;
        UpdateKindFilterVisuals();
    }

    // Only the explicit companion action opens a picker. Protocol links still just focus a card.
    internal async Task OpenModPickerAsync(string modId, Func<bool> isCurrentPage)
    {
        SetItemFocus("mod", modId);
        int generation = _focusGeneration;
        bool Current() => generation == _focusGeneration && isCurrentPage() &&
            !_lifetime.IsCancellationRequested && _kindFilter == "mod" && !_installedOnly &&
            PacksOnlyCheckBox.IsChecked != true && _searchQuery.Length == 0 && _highlightedKey == ItemKey("mod", modId);
        WorkshopItem? FindTarget() => _items.FirstOrDefault(i => i.Kind == "mod" &&
            i.Id.Equals(modId, StringComparison.OrdinalIgnoreCase));

        // OnOpened may already be loading the catalog. Retry a cached miss (including a
        // successful theme fetch paired with an unavailable extensions catalog) just once.
        if (_loading || !_loadedOnce || _extensionsUnavailable || FindTarget() is null)
            await RefreshCatalogAsync().ConfigureAwait(true);
        else
        {
            ReloadLocalState();
            RenderList();
        }

        if (!Current()) return;
        if (_extensionsUnavailable)
        {
            StatusText.Text = T("workshopLoadFailed", "无法连接创意工坊目录，请检查网络或代理设置后重试。");
            return;
        }
        if (FindTarget() is not { } item)
        {
            StatusText.Text = $"{T("workshopEmpty", "没有匹配的工坊条目。")} ({modId})";
            return;
        }
        if (item.Pack is null && !item.TryPackage(out _))
        {
            StatusText.Text = MissingModPackage;
            return;
        }
        if (InstallationBlock(item) is { } reason)
        {
            StatusText.Text = reason;
            return;
        }
        if (!IsLoaded || XamlRoot is null)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs e) => ready.TrySetResult();
            Loaded += OnLoaded;
            try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), _lifetime); }
            catch (TimeoutException) { return; }
            finally { Loaded -= OnLoaded; }
        }
        bool CanShowPicker() => Current() && IsLoaded && !_loading && ReferenceEquals(item, FindTarget());
        if (CanShowPicker())
            await ManageModAsync(item, stillCurrent: CanShowPicker);
    }

    private string T(string key, string fallback)
    {
        if (_text is null)
            return fallback;
        string val = _text.Get(key);
        return string.IsNullOrWhiteSpace(val) || string.Equals(val, key, StringComparison.Ordinal) ? fallback : val;
    }

    private static string ItemKey(string kind, string id) => $"{kind.ToLowerInvariant()}:{id.ToLowerInvariant()}";

    private string ThemeUnavailableMessage =>
        T("themeWebViewUnavailable", "请安装或更新 Microsoft Edge WebView2 运行时以使用主题。");

    // The window validates the package inventory asynchronously once per store change.
    // Rendering a card, revisiting a page or updating a Mod must never rescan theme assets.
    private sealed record Inventory(IReadOnlyList<WorkshopInstalledRecord> Records, Dictionary<string, RecordedInstall> Themes,
        IReadOnlyList<ModTargetBuild> PackBuilds);

    private static Inventory ReadInventory(LauncherThemeInstallRecords? themes)
    {
        var records = LauncherWorkshopStore.VisibleModRecords(LauncherWorkshopRegistry.Default().Load());
        var versions = new Dictionary<string, RecordedInstall>(StringComparer.OrdinalIgnoreCase);
        if (themes is not null)
            foreach (var pair in themes.ReadAll()) versions[pair.Key] = pair.Value;
        // Read build capabilities with the inventory, never per card or per search keystroke.
        var builds = records.Any(r => r.Enabled && r.PackComponents is { Count: > 0 })
            ? LauncherWorkshopStore.LoadDeployedBuilds() : Array.Empty<ModTargetBuild>();
        return new(records, versions, builds);
    }

    private string? _inventoryKey, _renderedInventory;
    private WorkshopLibrary _renderedLibrary = WorkshopLibrary.Empty;
    private bool _cardsComplete;

    private void ApplyInventory(Inventory state)
    {
        _inventoryKey = null;
        _inventoryDirty = false;
        _installedRecords = state.Records;
        _packBuilds = state.PackBuilds;
        _themeRecordMap = state.Themes;
    }

    private void ReloadLocalState()
    {
        _inventoryGeneration++;
        ApplyInventory(ReadInventory(_themeRecords));
    }

    private async Task<bool> ReloadInventoryAsync()
    {
        int generation = ++_inventoryGeneration;
        var themes = _themeRecords;
        var (snapshot, key) = await Task.Run(() =>
        {
            var inventory = ReadInventory(themes);
            // Registry entries can outlive files removed outside the launcher.
            var present = inventory.Records.Select(LauncherWorkshopStore.IsRecordPresentOnDisk).ToArray();
            return (inventory, System.Text.Json.JsonSerializer.Serialize(new { inventory, present }));
        }, _lifetime);
        if (_lifetime.IsCancellationRequested || generation != _inventoryGeneration) return false;
        ApplyInventory(snapshot);
        _inventoryKey = key;
        return true;
    }

    internal Task RefreshCatalogAsync()
    {
        if (_loading) return _catalogRefresh;
        return _catalogRefresh = RefreshCatalogCoreAsync();
    }

    private async Task RefreshCatalogCoreAsync()
    {
        _reloadOnReconnect = false;
        StopSearchDelay();
        NoMatches.Visibility = Visibility.Collapsed;
        _loading = true;
        _extensionsUnavailable = true;
        _themesUnavailable = true;
        _themesPartial = false;
        _catalogNotice = null;
        RefreshButton.IsEnabled = false;
        CatalogProgress.Visibility = Visibility.Visible;
        StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
        try
        {
            bool showedCache = false;
            await ReloadWorkshopLibraryAsync();
            if (!_loadedOnce)
            {
                var cachedItems = await Task.Run(LauncherWorkshopClient.ReadCachedCatalogPreview, _lifetime);
                if (cachedItems != null && await ReloadInventoryAsync())
                {
                    _items = cachedItems;
                    // A disk preview is never a source for repairs, installs or update checks.
                    _loadedOnce = true;
                    showedCache = true;
                    if (Visibility == Visibility.Visible && _kindFilter is not ("preset" or "save"))
                        RenderList();
                }
            }
            var snapshot = await ReadWorkshopCatalogAsync();
            if (snapshot.ExtensionsError is null)
                await Task.Run(() => LauncherWorkshopRegistry.Default().UpgradeDependencies(snapshot.Items), _lifetime);
            await ReloadInventoryAsync();
            _lifetime.ThrowIfCancellationRequested();
            _items = snapshot.Items;
            if (_themeManagement) AttachThemeArtwork(_items);
            _extensionsUnavailable = WorkshopOffline || _reloadOnReconnect || snapshot.ExtensionsError is not null;
            if (!_extensionsUnavailable)
            {
                _modUpdateCatalog = snapshot.Items;
                _ = RecountModUpdatesAsync();
            }
            _loadedOnce = true;
            _themesUnavailable = WorkshopOffline || _reloadOnReconnect || snapshot.ThemesError is not null;
            _themesPartial = snapshot.ThemesPartial;
            if (_extensionsUnavailable)
                _catalogNotice = (snapshot.ExtensionsFromCache || showedCache)
                    ? T("workshopLoadFailedCached", "无法刷新 Mod 和插件目录，当前显示缓存内容。")
                    : T("workshopExtensionsLoadFailed", "无法加载 Mod 和插件目录，请检查网络或代理设置后重试。");
        }
        catch (OperationCanceledException)
        {
            // Closing
            return;
        }
        catch (Exception ex)
        {
            _catalogNotice = $"{T("workshopLoadFailed", "读取创意工坊目录失败：")} {ex.Message}";
        }
        finally
        {
            _loading = false;
            CatalogProgress.Visibility = Visibility.Collapsed;
            if (!_lifetime.IsCancellationRequested && _kindFilter is not ("preset" or "save"))
                RefreshButton.IsEnabled = true;
            if (_reloadOnReconnect) QueueWorkshopReconnect();
        }
        if (_kindFilter is "preset" or "save") return;
        RenderList();
        ShowPendingResult();
    }

    private void StatusGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool stacked = e.NewSize.Width < 540;
        Grid.SetColumnSpan(StatusHost, stacked ? 2 : 1);
        Grid.SetRow(BatchHost, stacked ? 1 : 0);
        Grid.SetColumn(BatchHost, stacked ? 0 : 1);
        Grid.SetColumnSpan(BatchHost, stacked ? 2 : 1);
    }

    private void HeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => ArrangeToolbar(e.NewSize.Width);

    private void ArrangeToolbar(double width)
    {
        // Keep search, sort and refresh together, reserving one consistent slot for publishing.
        bool stacked = width < (SortComboBox.Visibility == Visibility.Visible ? 520 : 380);
        Grid.SetColumnSpan(SearchTools, stacked ? 2 : 1);
        Grid.SetRow(HeaderActions, stacked ? 1 : 0);
        Grid.SetColumn(HeaderActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(HeaderActions, stacked ? 2 : 1);
        HeaderGrid.RowSpacing = stacked ? 6 : 0;
        bool wrap = width < (_kindFilter is "preset" or "save" ? 820 :
            _kindFilter == "mod" ? (_language is "en" or "ja" ? 756 : 604) :
            _kindFilter == "theme" ? (_language is "en" or "ja" ? 1010 : 792) :
            _language is "en" or "ja" ? 590 : 470);
        Grid.SetColumnSpan(KindButtons, wrap ? 2 : 1);
        Grid.SetColumn(SecondaryActions, wrap ? 0 : 1);
        Grid.SetColumnSpan(SecondaryActions, wrap ? 2 : 1);
        Grid.SetRow(SecondaryActions, wrap ? 1 : 0);
        SecondaryActions.Margin = new Thickness(0, wrap ? 6 : 0, 0, 0);
    }

    internal Control? FindHorizontalStop(Control current, int direction)
    {
        Control[] row = _themeManagement && current.Parent is LauncherRankBadgeWrapPanel actions
            ? actions.Children.OfType<Control>().ToArray() :
            current == SortComboBox || current == RefreshButton || current == LibraryButton || current == PublishAction
            ? [SortComboBox, RefreshButton, LibraryButton, PublishAction]
            : current is Button button && CategoryButtons.Contains(button) ? CategoryButtons : SecondaryControls;
        int index = Array.IndexOf(row, current);
        if (index < 0 || direction == 0) return null;
        for (int i = index + direction; i >= 0 && i < row.Length; i += direction)
            if (row[i].IsEnabled && row[i].Visibility == Visibility.Visible) return row[i];
        return null;
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        _ = _kindFilter switch { "preset" => LoadPresetsAsync(), "save" => LoadSavesAsync(), _ => RefreshCatalogAsync() };
    }

    private void SubmitWebButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        LauncherPaths.OpenExternal(LauncherWorkshopClient.ResolveWebsiteUrl(LauncherWorkshopCatalogParser.WebWorkshopSubmitPath));
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_searchQuery == (SearchBox.Text ?? string.Empty)) return;
        _searchQuery = SearchBox.Text ?? string.Empty;
        if (_kindFilter == "preset")
        {
            _ = LoadPresetsAsync(debounce: true);
            return;
        }
        if (_kindFilter == "save") _saveLimit = 24;
        if (!IsWorkshopPageActive) return;
        if (_searchQuery.Length == 0)
        {
            RenderList();
            return;
        }
        // Each rebuild evaluates local installations and binds preview images.
        // Coalesce an IME edit or a burst of typing into one UI-thread pass.
        if (_searchDelay is null)
        {
            _searchDelay = DispatcherQueue.CreateTimer();
            _searchDelay.IsRepeating = false;
            _searchDelay.Interval = TimeSpan.FromMilliseconds(120);
            _searchDelay.Tick += (_, _) => RenderList();
        }
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "select");
        SetKindFilter("all");
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void InstalledOnlyCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_installedOnly == (InstalledOnlyCheckBox.IsChecked == true)) return;
        _installedOnly = InstalledOnlyCheckBox.IsChecked == true;
        SoundRequested?.Invoke(this, "toggle");
        RenderList();
    }

    private void PacksOnly_Click(object sender, RoutedEventArgs e)
    {
        _batchSelectMode = false;
        SoundRequested?.Invoke(this, "toggle");
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        RenderList();
    }

    private void KindFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string kind)
        {
            bool changingPresets = (_kindFilter == "preset") != (kind == "preset");
            _batchSelectMode = false;
            _kindFilter = kind;
            if (kind != "mod") PacksOnlyCheckBox.IsChecked = false;
            if (kind != "theme") ResetThemeTags();
            if (kind is "preset" or "save") _libraryView = LibraryView.All;
            if (changingPresets) _searchQuery = SearchBox.Text = "";
            WorkshopScrollViewer.ChangeView(null, 0, null, true);
            SoundRequested?.Invoke(this, "select");
            UpdateKindFilterVisuals();
            if (kind is "preset" or "save" || ((!_loadedOnce || _reloadOnReconnect) && !_loading)) OnOpened();
            else RenderList();
        }
    }

    private void UpdateWorkshopSearchHint()
    {
        if (_kindFilter == "mod")
        {
            SearchBox.PlaceholderText = PackText("搜索 Mod、组件、作者或仓库…", "搜尋 Mod、元件、作者或倉庫…",
                "Search mods, components, authors or repositories…", "Mod、コンポーネント、作者、リポジトリを検索…");
            ToolTipService.SetToolTip(SearchBox, SearchBox.PlaceholderText);
        }
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
    }

    private string SortModeLabel(WorkshopSortMode mode) => mode switch
    {
        WorkshopSortMode.Featured => T("workshopSortFeatured", "推荐优先"),
        WorkshopSortMode.Downloads => T("workshopSortDownloads", "最多下载"),
        WorkshopSortMode.Name => T("workshopSortName", "按名称"),
        _ => T("workshopSortNewest", "最近更新"),
    };

    private void UpdateSortComboBox()
    {
        SortComboBox.Visibility = SubmitWebButton.Visibility;
        string label = T("workshopSortLabel", "排序方式");
        AutomationProperties.SetName(SortComboBox, label);
        ToolTipService.SetToolTip(SortComboBox, label);

        _sortSyncing = true;
        try
        {
            var modes = new[]
            {
                WorkshopSortMode.Newest,
                WorkshopSortMode.Featured,
                WorkshopSortMode.Downloads,
                WorkshopSortMode.Name,
            };
            if (SortComboBox.Items.Count != modes.Length)
            {
                SortComboBox.Items.Clear();
                foreach (var mode in modes)
                    SortComboBox.Items.Add(new ComboBoxItem { Content = SortModeLabel(mode), Tag = mode });
            }
            else
            {
                for (int i = 0; i < modes.Length; i++)
                {
                    if (SortComboBox.Items[i] is ComboBoxItem item)
                    {
                        item.Content = SortModeLabel(modes[i]);
                        item.Tag = modes[i];
                    }
                }
            }
            int selected = Array.IndexOf(modes, _sortMode);
            SortComboBox.SelectedIndex = selected >= 0 ? selected : 0;
        }
        finally
        {
            _sortSyncing = false;
        }
    }

    private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sortSyncing || SortComboBox.SelectedItem is not ComboBoxItem { Tag: WorkshopSortMode mode })
            return;
        if (mode == _sortMode)
            return;
        _sortMode = mode;
        _highlightedKey = null;
        _scrollToHighlighted = false;
        SoundRequested?.Invoke(this, "select");
        if (!IsWorkshopPageActive || _kindFilter is "save" or "preset")
            return;
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        RenderList();
    }

    private void UpdateKindFilterVisuals()
    {
        var controlDesign = new CornerRadius(6);
        CatalogProgress.Visibility = _loading && _kindFilter is not ("save" or "preset")
            ? Visibility.Visible : Visibility.Collapsed;
        var publish = PublishAction;
        foreach (var button in new[] { SubmitWebButton, ShareSaveButton, PresetPublishButton })
            button.Visibility = button == publish ? Visibility.Visible : Visibility.Collapsed;
        InstalledOnlyCheckBox.Visibility = SubmitWebButton.Visibility;
        PacksOnlyCheckBox.Visibility = _kindFilter == "mod" ? Visibility.Visible : Visibility.Collapsed;
        ThemeAnimationCheckBox.Visibility = ThemeSoundCheckBox.Visibility = ThemeDualModeCheckBox.Visibility =
            _kindFilter == "theme" ? Visibility.Visible : Visibility.Collapsed;
        UpdateSortComboBox();
        UpdateLibraryButton();
        UpdatePresetToolbar();
        UpdateSaveToolbar();
        UpdateWorkshopSearchHint();
        if (_kindFilter is not ("save" or "preset")) RefreshButton.IsEnabled = !_loading;
        ArrangeToolbar(HeaderGrid.ActualWidth);
        foreach (var btn in CategoryButtons)
        {
            bool active = string.Equals(btn.Tag as string, _kindFilter, StringComparison.OrdinalIgnoreCase);
            AutomationProperties.SetItemStatus(btn, active ? T("shellActive", "已选中") : "");
            btn.Style = Resources[active ? "WorkshopFilterActiveButtonStyle" : "WorkshopFilterButtonStyle"] as Style;
            LauncherCornerStyle.Apply(btn, Control.CornerRadiusProperty, controlDesign, _rounded);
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

    private Dictionary<string, string> LoadedPluginVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_pluginHost is not null)
        {
            foreach (var p in _pluginHost.Plugins)
            {
                if (!p.IsBuiltIn && !string.IsNullOrWhiteSpace(p.Manifest.Id))
                    map[p.Manifest.Id] = p.Manifest.Version;
            }
        }
        return map;
    }

    internal static TResult InvokeOnUiSync<TResult>(DispatcherQueue dq, Func<TResult> action)
    {
        if (dq.HasThreadAccess)
            return action();

        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dq.TryEnqueue(() =>
            {
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }))
        {
            throw new OperationCanceledException();
        }
        return tcs.Task.GetAwaiter().GetResult();
    }

    internal static void InvokeOnUiSync(DispatcherQueue dq, Action action) =>
        InvokeOnUiSync(dq, () => { action(); return true; });

    private async Task<WorkshopOperationResult> InstallOrUpdatePluginWithHostAsync(
        WorkshopItem pluginItem,
        IProgress<double>? progress,
        CancellationToken cancellation)
    {
        if (!string.Equals(pluginItem.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ||
            LauncherWorkshopStore.IsBundledWidgetId(pluginItem.Id) ||
            BuiltInPluginIds().Contains(pluginItem.Id))
        {
            return new WorkshopOperationResult(false, T("workshopCompanionUnavailableDesc", "该配套插件暂不可用，将仅安装 Mod 本体。"));
        }

        var host = _pluginHost;
        var pending = LauncherWorkshopStore.GetPendingPluginOperation(pluginItem.Id);
        if (pending != PendingPluginOperation.None)
            return new(false, PendingPluginLabel(pending), PendingRestart: true);
        var inventory = ReadUpdateInventory();
        if (IsManualPlugin(pluginItem.Id, inventory, verifyFiles: true))
            return new(false, ManualPluginNotice);
        string? previous = inventory.FirstOrDefault(r => IsWorkshopPlugin(r) &&
            r.Id.Equals(pluginItem.Id, StringComparison.OrdinalIgnoreCase))?.Version;
        var loaded = host?.Plugins.FirstOrDefault(p => p.Manifest.Id.Equals(pluginItem.Id, StringComparison.OrdinalIgnoreCase));
        bool alreadyLoaded = loaded is not null;
        bool? wasEnabled = loaded?.Enabled;

        var queue = DispatcherQueue;
        Func<string, bool>? prepare = host is not null && alreadyLoaded
            ? id => InvokeOnUiSync(queue, () => host.PreparePluginReplace(id))
            : null;
        Action<string, bool>? complete = host is not null && alreadyLoaded
            ? (id, restoreEnabled) => InvokeOnUiSync(queue, () => host.CompletePluginReplace(id, restoreEnabled))
            : null;

        var result = await LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
            pluginItem,
            requestedRepo: null,
            progress,
            cancellation,
            language: _language,
            preparePluginReplace: prepare,
            completePluginReplace: complete).ConfigureAwait(true);

        if (result.Ok)
        {
            if (host is not null)
            {
                if (!result.PendingRestart)
                {
                    if (!alreadyLoaded) host.ScanForNew();
                    if (!PluginsPane.VersionLoaded(host, pluginItem.Id, pluginItem.Version))
                        result = await RestoreAfterPluginFailureAsync(host, pluginItem.Id, previous, wasEnabled);
                    else if (host.IsDisabled(pluginItem.Id))
                        result = result with { Message = $"{result.Message} · {T("pluginsDisabled", "已停用")}" };
                }
                _installNotifications.PluginsChanged();
            }
            if (result.Ok)
                _ = LauncherWorkshopClient.ReportDownloadAsync(pluginItem.Id, "plugin", CancellationToken.None);
            ReloadLocalState();
            await RecountModUpdatesAsync();
        }

        return result;
    }

    internal async Task PromptAndRemoveOrphanCompanionsAsync(
        XamlRoot root,
        LauncherDialogTheme theme,
        string language,
        Func<string, string, string> loc,
        IReadOnlyList<string> removedModIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>> removedModCompanions,
        Action<string>? sound = null)
    {
        if (_pluginHost is null || removedModIds.Count == 0 || _lifetime.IsCancellationRequested)
            return;

        var records = LauncherWorkshopRegistry.Default().Load();
        // Cached cards are for display only. Re-evaluate the live catalogue
        // after the confirmation dialog, or use the local ownership ledger alone.
        IReadOnlyList<WorkshopItem> LiveCatalog() => WorkshopOffline ? [] : _modUpdateCatalog ?? [];
        var candidates = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            removedModIds,
            records,
            LiveCatalog(),
            removedModCompanions,
            BuiltInPluginIds(),
            language);
        var available = candidates.Where(c => LauncherWorkshopStore.GetPendingPluginOperation(c.PluginId) ==
            PendingPluginOperation.None).ToArray();
        if (available.Length == 0)
            return;

        var toRemove = await WorkshopModDialogs.ShowCompanionUninstallDialogAsync(
            root, theme, available, language, loc, sound).ConfigureAwait(true);
        if (toRemove.Count == 0 || _lifetime.IsCancellationRequested)
            return;

        // The dialog may have been open while another build or plugin version was installed.
        var registry = LauncherWorkshopRegistry.Default();
        var stillUnused = LauncherWorkshopStore.FindOrphanCompanionsAfterModRemoval(
            removedModIds, registry.Load(), LiveCatalog(), removedModCompanions, BuiltInPluginIds(), language);
        var removedNames = new List<string>(toRemove.Count);
        var notices = new List<string>();
        foreach (var cand in toRemove)
        {
            if (!stillUnused.Any(c => c.PluginId.Equals(cand.PluginId, StringComparison.OrdinalIgnoreCase) &&
                c.PluginRecord.InstalledAt == cand.PluginRecord.InstalledAt &&
                c.PluginRecord.Sha256 == cand.PluginRecord.Sha256))
                continue;

            var result = RemoveWorkshopPlugin(cand.PluginId, language);
            if (!result.Ok || LauncherWorkshopStore.GetPendingPluginOperation(cand.PluginId) != PendingPluginOperation.None)
                notices.Add($"{cand.DisplayName} · {result.Message}");
            else removedNames.Add(cand.DisplayName);
        }

        if (removedNames.Count > 0 || notices.Count > 0)
        {
            _installNotifications.PluginsChanged();
            RefreshLocalStateIfLoaded();
            if (removedNames.Count > 0)
                notices.Insert(0, string.Format(CultureInfo.CurrentCulture,
                    loc("workshopCompanionRemovedStatus", "已同时移除配套插件：{0}"),
                    string.Join(" / ", removedNames)));
            StatusText.Text = string.Join("\n", notices);
        }
    }

    private void ClearDynamicButtons()
    {
        foreach (var btn in _dynamicButtons)
            FocusButtonRemoved?.Invoke(btn);
        _dynamicButtons.Clear();
    }

    private void ClearRenderedItems()
    {
        NoMatches.Visibility = Visibility.Collapsed;
        ClearDynamicButtons();
        _presetLikeButtons.Clear();
        _picks.Clear();
        BatchHost.Child = null;
        _cardsComplete = false;
        ItemsHost.Children.Clear();
        foreach (var row in _states.Values)
            row.ProgressBar = null;
    }

    private void RenderList()
    {
        StopSearchDelay();
        int generation = ++_cardGeneration;
        _cardsComplete = false;
        if (_lifetime.IsCancellationRequested || !IsWorkshopPageActive) return;
        ClearRenderedItems();

        if (_kindFilter == "preset")
        {
            RenderPresets();
            return;
        }
        if (_kindFilter == "save")
        {
            RenderSaves();
            return;
        }
        // A catalog or transfer may have finished while a different tab was visible.
        if (_inventoryDirty) ReloadLocalState();
        var builtIns = BuiltInPluginIds();
        string q = _searchQuery.Trim();
        var states = new Dictionary<WorkshopItem, (WorkshopInstallState State, WorkshopModInstallSummary? Summary)>(ReferenceEqualityComparer.Instance);
        var matched = _items.Where(item =>
        {
            if (!InLibraryView(item)) return false;
            // Hide stale legacy listings if a newer schema with this ID is already installed.
            int schemaChange = CompareToInstalledTheme(item);
            if (item.Kind == "theme" && schemaChange < 0) return false;
            if (_kindFilter != "all" && !string.Equals(item.Kind, _kindFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_kindFilter == "mod" && PacksOnlyCheckBox.IsChecked == true && item.Pack is null)
                return false;
            if (_kindFilter == "theme" && !item.MatchesThemeTags(ThemeAnimationCheckBox.IsChecked == true,
                ThemeSoundCheckBox.IsChecked == true, ThemeDualModeCheckBox.IsChecked == true)) return false;
            if (!string.IsNullOrEmpty(q))
            {
                string hay = $"{item.Id} {item.Author} {item.LocalizedTitle(_language)} {item.LocalizedDescription(_language)} {string.Join(' ', item.TargetRepos)} {string.Join(' ', item.Tags)} {ThemeLabels(item)}";
                if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    item.Pack?.Components.Any(c => MatchesPackSearch(c, q)) != true)
                    return false;
            }
            var summary = item.Kind == "mod" ? LauncherWorkshopStore.InspectModInstalls(item, _installedRecords, _packBuilds) : null;
            var state = LauncherWorkshopStore.ComputeState(item, _installedRecords, builtIns, _themeRecordMap, _installedThemeIds, summary);
            if (item.Kind == "theme" && _unsupportedThemes.ContainsKey(item.Id))
                state = WorkshopInstallState.Installed;
            else if (state == WorkshopInstallState.Installed && schemaChange > 0)
                state = WorkshopInstallState.UpdateAvailable;
            if (_installedOnly && state is not (WorkshopInstallState.Installed or WorkshopInstallState.UpdateAvailable or WorkshopInstallState.BuiltIn) &&
                !(item.Kind == "plugin" && IsManualPlugin(item.Id, _installedRecords)))
                return false;
            states[item] = (state, summary);
            return true;
        });
        var filtered = WorkshopCatalogSort.Order(
            matched,
            _sortMode,
            _language,
            _highlightedKey,
            _libraryView == LibraryView.Recent ? _library.Recent : null);

        string? notice = _catalogNotice;
        if (WorkshopOffline)
            notice = _items.Count > 0 ? CatalogReadOnlyMessage : T("workshopOfflineEmpty", "离线中，尚无工坊缓存。");
        else if (!_loading && _themesUnavailable && (_kindFilter == "theme" || (_kindFilter == "all" && notice is null)))
        {
            string themeNotice = T("workshopThemesLoadFailed", "无法加载在线主题目录，请稍后刷新重试。");
            notice = string.IsNullOrEmpty(notice) ? themeNotice : notice + Environment.NewLine + themeNotice;
        }
        else if (!_loading && _themesPartial && _kindFilter == "theme")
        {
            string partial = T("workshopThemesPartial", "部分主题目录暂时无法加载，已显示可用主题。");
            notice = string.IsNullOrEmpty(notice) ? partial : notice + Environment.NewLine + partial;
        }
        bool canReset = filtered.Count == 0 && !_loading && _items.Count != 0 &&
            (_libraryView != LibraryView.All || _installedOnly || q.Length != 0 || _kindFilter != "all");
        NoMatchesTitle.Text = _libraryView switch
        {
            not LibraryView.All when _libraryReadFailed => T("workshopLibraryError", ""),
            LibraryView.Favorites when _library.Favorites.Count == 0 => T("workshopNoFavorites", ""),
            LibraryView.Recent when _library.Recent.Count == 0 => T("workshopNoHistory", ""),
            _ => T("workshopEmpty", "")
        };
        NoMatches.Visibility = canReset ? Visibility.Visible : Visibility.Collapsed;
        if (_themeReadFailed && _kindFilter is "all" or "theme")
            StatusText.Text = ThemeReadError
                + (string.IsNullOrEmpty(notice) ? "" : Environment.NewLine + notice);
        else if (!string.IsNullOrEmpty(notice))
            StatusText.Text = notice;
        else if (_loading)
            StatusText.Text = T("workshopLoading", "正在加载创意工坊目录…");
        else if (filtered.Count == 0 && !canReset)
            StatusText.Text = T("workshopEmpty", "没有匹配的工坊条目。");
        else
            StatusText.Text = _libraryView == LibraryView.All
                ? string.Format(CultureInfo.CurrentCulture, T("workshopCount", "共 {0} 项工坊内容"), filtered.Count)
                : $"{LibraryViewLabel(_libraryView)} ({filtered.Count})";

        PackageSelection<WorkshopItem>? selection = null;
        bool hasBatchableMods = false;
        // Use the card's eligibility check for both the entry button and the actual picks.
        PackageSelection<WorkshopItem>? BatchForEligibleMod()
        {
            hasBatchableMods = true;
            if (!_batchSelectMode) return null;
            if (selection is not null) return selection;
            selection = new PackageSelection<WorkshopItem>("WorkshopBatch", T, _picks,
                () => SoundRequested?.Invoke(this, "toggle"));
            var install = CreateActionButton(T("workshopInstall", "安装"), true, false, "WorkshopBatchInstall");
            selection.Action(install, InstallSelectedAsync);
            return selection;
        }

        var renderedInventory = _inventoryKey;
        var renderedLibrary = _library;
        int index = 0;
        void AppendCards()
        {
            if (generation != _cardGeneration || _lifetime.IsCancellationRequested ||
                !IsWorkshopPageActive) return;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int first = index;
            while (index < filtered.Count)
            {
                var item = filtered[index++];
                var (installState, summary) = states[item];
                if (item.Kind == "plugin" && installState == WorkshopInstallState.UpdateAvailable &&
                    PluginUpdateSource(item, _installedRecords) is null)
                    installState = WorkshopInstallState.Installed;
                var card = BuildCard(item, installState, BatchForEligibleMod, summary);
                LauncherCornerStyle.Sweep(card, _rounded);
                ItemsHost.Children.Add(card);
                if (_scrollToHighlighted && string.Equals(ItemKey(item.Kind, item.Id), _highlightedKey, StringComparison.OrdinalIgnoreCase))
                    RevealCard(card, generation);
                if (index - first >= 6 || (index - first >= 2 && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 7))
                    break;
            }
            ArrangeTiles(ItemsHost.ActualWidth, force: true);
            if (index < filtered.Count)
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, AppendCards);
                return;
            }
            _renderedInventory = renderedInventory;
            _renderedLibrary = renderedLibrary;
            _cardsComplete = true;
            // Publish select-all only after every matching row has joined this generation.
            if (!hasBatchableMods)
            {
                _batchSelectMode = false;
                return;
            }
            bool selecting = selection is not null;
            var toggle = selecting
                ? CreateActionButton(T("cancel", "取消"), false, true, "WorkshopBatchExit")
                : CreateActionButton(T("workshopBatchMode", "批量安装"), false, true, "WorkshopBatchEnter");
            toggle.Click += (_, _) =>
            {
                if (generation != _cardGeneration) return;
                SoundRequested?.Invoke(this, selecting ? "back" : "select");
                _batchSelectMode = !selecting;
                RenderList();
            };
            if (selection is not null)
            {
                selection.Tools.Children.Add(toggle);
                LauncherCornerStyle.Sweep(selection.Tools, _rounded);
                BatchHost.Child = selection.Tools;
            }
            else
            {
                BatchHost.Child = toggle;
            }
        }
        AppendCards();
    }

    private void RevealCard(FrameworkElement targetCard, int generation)
    {
        _scrollToHighlighted = false;
        void BringIntoView()
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (generation != _cardGeneration || !targetCard.IsLoaded) return;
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

    private void ArrangeTiles(double width, bool force = false) => ArrangeCardGrid(ItemsHost, width, force);

    private static void ArrangeCardGrid(Grid host, double width, bool force)
    {
        // Measure the usable grid, after the pane gutters and scrollbar. Keep the
        // compact breakpoints, then reserve 256 DIPs per tile including its actions.
        const double wideTileWidth = 256;
        double gap = host.ColumnSpacing;
        int columns = width >= 5 * wideTileWidth + 4 * gap ? 5
            : width >= 4 * wideTileWidth + 3 * gap ? 4
            : width >= 884 ? 3 : width >= 464 ? 2 : 1;
        if (!force && host.ColumnDefinitions.Count == columns) return;
        host.ColumnDefinitions.Clear();
        host.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < host.Children.Count; i++)
        {
            if (i % columns == 0) host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var tile = (FrameworkElement)host.Children[i];
            Grid.SetColumn(tile, i % columns);
            Grid.SetRow(tile, i / columns);
        }
    }

    private FrameworkElement BuildCard(WorkshopItem item, WorkshopInstallState state,
        Func<PackageSelection<WorkshopItem>?> batchForEligibleMod, WorkshopModInstallSummary? modSummary)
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
            Padding = new Thickness(10, 7, 10, 7),
        };

        var root = new StackPanel { Spacing = 3 };
        var layout = new Grid { RowSpacing = 7 };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(root, 1);
        layout.Children.Add(root);
        string title = item.LocalizedTitle(_language);
        root.Children.Add(CardHeading(item, title));

        var details = new List<string>();
        var metaParts = new List<string>
        {
            item.DisplayAuthor,
            $"v{item.Version}",
        };
        int requiredComponents = 0;
        if (item.Pack is { } pack)
        {
            var baseline = PackBaseline(pack);
            requiredComponents = baseline.Count;
            if (baseline.Bytes > 0)
            {
                var size = LauncherPaths.FormatBytes(baseline.Bytes);
                if (baseline.Bytes < item.SizeBytes)
                {
                    size = string.Format(CultureInfo.CurrentCulture,
                        PackText("{0} 起", "{0} 起", "from {0}", "{0} から"), size);
                    details.Add(PackText("全部组件", "全部元件", "All components", "全コンポーネント") +
                        " · " + LauncherPaths.FormatBytes(item.SizeBytes));
                }
                metaParts.Add(size);
            }
        }
        else if (item.SizeBytes > 0)
            metaParts.Add(FormatBytes(item.SizeBytes));
        root.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts), MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        string labels = ThemeLabels(item);
        if (labels.Length > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = labels, FontSize = 12, Foreground = _accentBrush, TextWrapping = TextWrapping.Wrap,
            });
            details.Add(labels);
        }
        bool themeBlocked = item.IsThemeBlocked(LauncherThemeSupport.IsSupported) ||
            (item.Kind == "theme" && !_installedThemes.ContainsKey(item.Id));
        string? block = InstallationBlock(item, installedMod: modSummary is { InstalledRepoCount: > 0 });
        bool compatible = block is null;
        // A failed inventory or offline catalog is already explained above the list.
        if (block is not null && block != CatalogReadOnlyMessage && block != ThemeReadError)
        {
            root.Children.Add(new TextBlock
            {
                Text = block,
                FontSize = 11.5,
                Foreground = _accentBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Description
        string desc = item.LocalizedDescription(_language);
        if (!string.IsNullOrWhiteSpace(desc))
        {
            root.Children.Add(new TextBlock
            {
                Text = desc,
                MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12.5,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        string changelog = item.LocalizedChangelog(_language);
        if (!string.IsNullOrWhiteSpace(changelog))
            details.Add(T("workshopChangelogPrefix", "更新说明：") + changelog);
        if (compatible && !string.IsNullOrWhiteSpace(item.MinLauncherVersion))
            details.Add(LauncherVersionRequirement.Label(item.MinLauncherVersion, _language));

        bool isMod = string.Equals(item.Kind, "mod", StringComparison.OrdinalIgnoreCase);
        if (isMod && item.Pack is null && !item.TryPackage(out _)) details.Add(MissingModPackage);
        int requirementCount = 0;
        if (isMod && item.TargetRepos.Count > 0)
            details.Add(T("workshopTargetRepos", "适配仓库：") + string.Join(" / ", item.TargetRepos));
        if (item.EffectiveDependencies.Count > 0)
        {
            var required = WorkshopModDialogs.Requirements(item, _items, _language);
            requirementCount = required.Length;
            var prefix = isMod && required.Length > 1 && required.All(r => r.Item is null or { Kind: "mod" })
                ? WorkshopModDialogs.RequiredCount(required.Length, _language) + " · "
                : T("workshopDependenciesPrefix", "前置依赖：");
            if (required.Length > 0)
                details.Add(prefix + string.Join(" / ", required.Select(r => r.Name)));
        }
        if (isMod && item.CompanionPlugins.Count > 0)
        {
            var companionNames = item.CompanionPlugins
                .Select(c => _items.FirstOrDefault(p =>
                    string.Equals(p.Kind, "plugin", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.Id, c.Id, StringComparison.OrdinalIgnoreCase))?.LocalizedTitle(_language) ?? c.Id)
                .ToList();
            if (companionNames.Count > 0)
                details.Add(T("workshopCompanionPrefix", "配套插件：") + string.Join(" / ", companionNames));
        }
        if (isMod || requirementCount > 0)
            AddCardSummary(layout, item, modSummary is { InstalledRepoCount: > 0 }, requiredComponents, requirementCount, details);
        if (modSummary is { InstalledRepoCount: > 0 })
        {
            var installedRepoNames = modSummary.ActiveRecords
                .Select(r => r.TargetRepo == LauncherLocalRepository.Id ? T("customRepository", "自定义仓库") :
                    string.IsNullOrWhiteSpace(r.TargetRepo) ? r.InstalledPath : r.TargetRepo)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            int disabledCount = modSummary.InstalledRepoCount - modSummary.EnabledRepoCount;
            string installedSummary = disabledCount > 0
                ? string.Format(CultureInfo.CurrentCulture,
                    T("workshopModInstalledSummaryDisabled", "已安装到 {0} 个仓库（{1} 个已禁用）：{2}"),
                    modSummary.InstalledRepoCount, disabledCount, string.Join(" / ", installedRepoNames))
                : string.Format(CultureInfo.CurrentCulture,
                    T("workshopModInstalledSummary", "已安装到 {0} 个仓库：{1}"),
                    modSummary.InstalledRepoCount, string.Join(" / ", installedRepoNames));
            details.Add(installedSummary);
        }
        if (item.Id == "community.vi-emotes") details.Add(T("modsOverlayTip", ""));
        if (item.Id == "community.leonidasub") details.Add(T("modsSubtitleTip", ""));
        var preview = AttachPreview(layout, item);
        var downloads = CardDownloads(item, out string downloadLabel);
        details.Insert(0, string.Join(" · ", metaParts.Append(downloadLabel)));
        if (desc.Length > 0) details.Insert(0, desc);
        details.Insert(0, title);
        ToolTipService.SetToolTip(root, new TextBlock
        {
            MaxWidth = 410, TextWrapping = TextWrapping.Wrap, Text = string.Join(Environment.NewLine, details)
        });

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
        var actions = new StackPanel { Spacing = 4 };
        bool busy = rowState?.Busy == true;
        Button? configure = null;

        var pending = item.Kind == "plugin" ? LauncherWorkshopStore.GetPendingPluginOperation(item.Id) : PendingPluginOperation.None;
        if (pending != PendingPluginOperation.None)
        {
            actions.Children.Add(CreateActionButton(PendingPluginLabel(pending), primary: false, enabled: false,
                $"WorkshopPendingPlugin_{item.Id}"));
        }
        else if (state == WorkshopInstallState.BuiltIn || (item.Kind == "plugin" && IsManualPlugin(item.Id, _installedRecords)))
        {
            if (state == WorkshopInstallState.BuiltIn)
                actions.Children.Add(new Border
                {
                    Background = _accentSoftBrush,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 5, 10, 5),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = T("workshopBuiltIn", "随启动器内置"), FontSize = 12, Foreground = _onAccentSoftBrush },
                });
            else root.Children.Add(new TextBlock
            {
                Text = ManualPluginNotice, TextWrapping = TextWrapping.Wrap, Foreground = _mutedBrush, FontSize = 11.5,
            });
            var manageBtn = CreateActionButton(T("workshopOpenPlugins", "前往插件管理"), primary: true, enabled: !busy, $"WorkshopOpenPlugins_{item.Id}");
            manageBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                OpenPluginsRequested?.Invoke(this, EventArgs.Empty);
            };
            actions.Children.Add(manageBtn);
        }
        else if (isMod)
        {
            configure = AddModCardActions(item, modSummary!, actions, busy, block);
        }
        else if (state == WorkshopInstallState.RepoExtraOnly)
        {
            // Do not expose the repository picker for a missing plug-in archive.
            actions.Children.Add(CreateActionButton(T("workshopInstall", "安装"), true, false,
                $"WorkshopInstall_{item.Kind}_{item.Id}"));
        }
        else if (state == WorkshopInstallState.NotInstalled || state == WorkshopInstallState.UpdateAvailable)
        {
            string label = state == WorkshopInstallState.UpdateAvailable
                ? T("workshopUpdate", "更新")
                : T("workshopInstall", "安装");
            var installBtn = CreateActionButton(label, primary: true, enabled: !busy && compatible, $"WorkshopInstall_{item.Kind}_{item.Id}");
            var observedTheme = item.Kind == "theme" ? _installedThemes.GetValueOrDefault(item.Id) : null;
            installBtn.Click += (_, _) =>
            {
                if (item.Kind == "theme" && !ReferenceEquals(observedTheme, _installedThemes.GetValueOrDefault(item.Id))) return;
                if (item.Kind == "plugin" && state == WorkshopInstallState.UpdateAvailable)
                    _ = UpdateWorkshopPluginAsync(item);
                else
                {
                    SoundRequested?.Invoke(this, "selected");
                    _ = InstallItemAsync(item);
                }
            };
            actions.Children.Add(installBtn);

            if (state == WorkshopInstallState.UpdateAvailable)
            {
                var removeBtn = CreateActionButton(T("workshopUninstall", "卸载"), primary: false, enabled: !busy, $"WorkshopUninstall_{item.Kind}_{item.Id}");
                removeBtn.Click += (_, _) => _ = UninstallItemAsync(item);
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
                    enabled: !busy && !isActive && !themeBlocked,
                    $"WorkshopApplyTheme_{item.Id}");
                applyBtn.Click += (_, _) =>
                {
                    if (themeBlocked || !_installedThemes.ContainsKey(item.Id)) return;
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
            uninstallBtn.Click += (_, _) => _ = UninstallItemAsync(item);
            actions.Children.Add(uninstallBtn);
        }

        if (LauncherPaths.ExternalWebUrl(item.SourceUrl) is { } sourceUrl)
        {
            var srcBtn = CreateActionButton(T("workshopSource", "源码/详情"), primary: false, enabled: true, $"WorkshopSource_{item.Kind}_{item.Id}");
            srcBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                LauncherPaths.OpenExternal(sourceUrl);
            };
            actions.Children.Add(srcBtn);
        }

        if (actions.Children.FirstOrDefault() is Border badge)
        {
            actions.Children.Remove(badge);
            badge.HorizontalAlignment = HorizontalAlignment.Left;
            root.Children.Add(badge);
        }
        var primary = actions.Children.FirstOrDefault() as Button;
        if (primary is not null) actions.Children.Remove(primary);
        var more = CreateMoreButton($"WorkshopMore_{item.Kind}_{item.Id}");
        var menu = new Flyout { Content = actions };
        AttachLibraryActions(item, root, preview, more, menu, actions, details);
        foreach (var button in actions.Children.OfType<Button>())
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Click += (_, _) => menu.Hide();
        }
        more.Flyout = menu;
        var tags = new Grid { ColumnSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        tags.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        tags.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (!busy && isMod && compatible && item.TryPackage(out _) && batchForEligibleMod() is { } selection)
            tags.Children.Add(selection.Add(item, title, $"WorkshopSelect_{item.Id}"));
        Grid.SetColumn(downloads, 1);
        tags.Children.Add(downloads);
        AddCardActions(layout, primary, more, tags, configure);
        card.Child = layout;
        return item.Pack is null ? card : StackPackCard(card, item.Id);
    }

    // Configuration stays available beside a disabled update on older launchers.
    private static void AddCardActions(Grid layout, Button? primary, Button? secondary, FrameworkElement? leading = null,
        Button? configure = null)
    {
        var tools = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        tools.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (leading is not null) tools.Children.Add(leading);
        if (secondary is not null)
        {
            Grid.SetColumn(secondary, primary is null ? 2 : 1);
            tools.Children.Add(secondary);
        }
        if (configure is not null)
        {
            tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(configure, 2);
            tools.Children.Add(configure);
        }
        if (primary is not null)
        {
            primary.MinWidth = configure is null ? 80 : 56;
            Grid.SetColumn(primary, tools.ColumnDefinitions.Count - 1);
            tools.Children.Add(primary);
        }
        Grid.SetRow(tools, layout.RowDefinitions.Count - 1);
        layout.Children.Add(tools);
    }

    private Button CreateMoreButton(string id, bool enabled = true)
    {
        string label = T("more", "更多");
        var button = CreateActionButton(label, false, enabled, id);
        button.Style = (Style)Resources["WorkshopIconButtonStyle"];
        button.Content = new FontIcon { Glyph = "\uE712", FontSize = 14 };
        button.Width = 36;
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private Button CreateActionButton(string label, bool primary, bool enabled, string automationId)
    {
        var btn = new Button
        {
            Content = label,
            IsEnabled = enabled,
            Style = Resources[primary ? "WorkshopAccentButtonStyle" : "WorkshopSecondaryButtonStyle"] as Style,
            MinHeight = 30,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
        };
        LauncherCornerStyle.Apply(btn, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, label);
        _dynamicButtons.Add(btn);
        FocusButtonCreated?.Invoke(btn);
        return btn;
    }

    private async Task ManageModAsync(WorkshopItem item, WorkshopModConflict? manageOnly = null,
        Func<bool>? stillCurrent = null, bool configureOnly = false)
    {
        if (item.Pack is not null)
        {
            await ManagePackAsync(item, manageOnly, stillCurrent);
            return;
        }
        if (manageOnly is null) SoundRequested?.Invoke(this, "selected");
        string key = ItemKey(item.Kind, item.Id);
        var state = _states.TryGetValue(key, out var existing) ? existing : new RowState();
        if (state.Busy || state.CheckingConflicts)
            return;

        if (XamlRoot is null)
            return;

        int generation = _cardGeneration;
        string category = _kindFilter;
        string query = _searchQuery;
        string customPath = _access.Current.Ui.CustomRepositoryExecutable;
        bool CanShowPicker() => XamlRoot is not null && !_lifetime.IsCancellationRequested &&
            customPath == _access.Current.Ui.CustomRepositoryExecutable &&
            (stillCurrent?.Invoke() ?? (generation == _cardGeneration && category == _kindFilter &&
                query == _searchQuery && IsWorkshopPageActive));

        IReadOnlyList<ModTargetBuild> deployedBuilds;
        WorkshopModInstallSummary modSummary;
        state.CheckingConflicts = true;
        _states[key] = state;
        try
        {
            int inventoryGeneration = ++_inventoryGeneration;
            var themes = _themeRecords;
            var snapshot = await Task.Run(() =>
            {
                var inventory = ReadInventory(themes);
                return (inventory, targets: LauncherWorkshopStore.LoadManualModTargets(),
                    summary: LauncherWorkshopStore.InspectModInstalls(item, inventory.Records));
            });
            if (inventoryGeneration != _inventoryGeneration || !CanShowPicker()) return;
            ApplyInventory(snapshot.inventory);
            deployedBuilds = snapshot.targets;
            modSummary = snapshot.summary;
        }
        finally { state.CheckingConflicts = false; }
        deployedBuilds = deployedBuilds.Where(b => b.IsCustom || LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, b) ||
            modSummary.ActiveRecords.Any(r => LauncherWorkshopStore.MatchesTargetBuild(r, b))).ToArray();
        string? block = InstallationBlock(item, installedMod: modSummary.InstalledRepoCount > 0)
            ?? (item.TryPackage(out _) ? null : MissingModPackage);
        bool compatible = manageOnly is null && block is null;
        if ((configureOnly || !compatible) && modSummary.InstalledRepoCount == 0) return;
        if (manageOnly is not null)
        {
            deployedBuilds = deployedBuilds.Where(b => b == manageOnly.Build).ToArray();
            if (deployedBuilds.Count != 1 || !modSummary.ActiveRecords.Any(r => SameOwner(r, manageOnly))) return;
        }
        if (!compatible)
        {
            // The picker normally schedules updates for every checked outdated build.
            // Permit removal only, including when several outdated builds are checked.
            deployedBuilds = deployedBuilds.Where(build => modSummary.ActiveRecords.Any(
                record => LauncherWorkshopStore.MatchesTargetBuild(record, build))).ToArray();
        }
        var dialogTheme = DialogTheme;

        string title = modSummary.InstalledRepoCount > 0
            ? string.Format(CultureInfo.CurrentCulture, T("workshopModManageDialogTitle", "管理「{0}」安装"), item.LocalizedTitle(_language))
            : string.Format(CultureInfo.CurrentCulture, T("workshopModInstallDialogTitle", "安装「{0}」"), item.LocalizedTitle(_language));
        string intro = configureOnly
            ? PackText("勾选要新增的安装位置，取消勾选可卸载。已有安装保留当前版本。",
                "勾選新增的安裝位置，取消勾選可解除安裝。現有安裝保留目前版本。",
                "Select new locations to install or clear a location to uninstall. Existing versions are kept.",
                "追加する場所を選択し、削除する場所のチェックを外してください。導入済みのバージョンは維持されます。")
            : modSummary.InstalledRepoCount > 0
                ? T("workshopModManageDialogIntro", "勾选新仓库以安装或更新，取消勾选已安装仓库以卸载。")
                : deployedBuilds.Any(b => b.IsCustom)
                    ? WorkshopModDialogs.CustomPickerIntro(_language)
                    : T("workshopModInstallDialogIntro", "选择要安装此 Mod 的已部署仓库（安装包只下载一次并自动校验）：");

        string? backupNotice = modSummary.InstalledRepoCount == 0 && item.BackupNotice
            ? item.LocalizedBackupNotice(_language,
                T("workshopBackupNoticeDefault", "提示：修改器或存档类 Mod 可能修改游戏进度，建议先在「存档」页备份存档。"))
            : null;

        var conflicts = new Dictionary<ModTargetBuild, WorkshopModConflict>();
        var records = _installedRecords;
        var catalog = _items;

        if (compatible)
        {
            var runtime = item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins
                ? catalog.FirstOrDefault(LauncherWorkshopStore.IsViseRuntimePackage) : null;
            // A catalog refresh can rebuild the card during this scan. Only an
            // actual transfer should render progress or disable the rebuilt card.
            state.CheckingConflicts = true;
            _states[key] = state;
            try
            {
                await Task.Run(() =>
                {
                    foreach (var build in deployedBuilds)
                    {
                        if (build.IsCustom) continue; // Root proxies and VISE are not offered on a custom target.
                        var candidate = runtime is not null && LauncherWorkshopStore.VisePrefix(build.Directory) is null
                            ? runtime : item;
                        if (WorkshopModConflict.Find(candidate, build, records) is { } issue)
                            conflicts[build] = issue;
                    }
                }).ConfigureAwait(true);
            }
            finally { state.CheckingConflicts = false; }
            if (!CanShowPicker()) return;
        }

        var companions = compatible && manageOnly is null
            ? LauncherWorkshopCatalogParser.ResolveCompanionPlugins(
                item, catalog, records, BuiltInPluginIds(), LoadedPluginVersions())
            : [];

        var picker = await WorkshopModDialogs.ShowRepoPickerDialogAsync(_updateTracker,
            XamlRoot,
            dialogTheme,
            title,
            manageOnly is not null
                ? T("workshopDllManageIntro", "仅管理此构建。取消勾选并确认可卸载当前 Mod。完成后请重新选择要安装的 Mod。") +
                    "\n" + manageOnly.Build.Directory
                : block ?? intro,
            deployedBuilds,
            compatible ? item.TargetRepos : [],
            manageOnly is null ? modSummary.ActiveRecords : modSummary.ActiveRecords.Where(r => SameOwner(r, manageOnly)).ToArray(),
            compatible ? item.Version : null,
            item.InstallLayout,
            backupNotice,
            T,
            _language,
            s => SoundRequested?.Invoke(this, s),
            viseRuntime: LauncherWorkshopStore.IsViseRuntimePackage(item) ? item :
                compatible && item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins
                    ? _items.FirstOrDefault(LauncherWorkshopStore.IsViseRuntimePackage) : null,
            conflicts: conflicts,
            catalog: catalog, targetItem: compatible ? item : null, installed: records,
            companions: companions, canShow: CanShowPicker, canPreview: () => CanInstallCatalogItem(item),
            keepInstalled: configureOnly || !compatible,
            customSelected: _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id).ConfigureAwait(true);

        if (!CanShowPicker()) return;
        if (picker.ManageConflict is { CanManage: true } selected)
        {
            var owner = catalog.FirstOrDefault(i => i.Kind == "mod" &&
                i.Id.Equals(selected.Owner!.Id, StringComparison.OrdinalIgnoreCase));
            if (owner is not null) await ManageModAsync(owner, selected).ConfigureAwait(true);
            return;
        }

        if (picker.GoToRepoPicker)
        {
            OpenRepositoryPickerRequested?.Invoke(item.TargetRepos.FirstOrDefault());
            return;
        }
        if (!picker.Confirmed || (picker.InstallTargets.Count == 0 && picker.RemoveRecords.Count == 0))
            return;

        await ApplyModSelectionAsync(item, picker, state, catalog, XamlRoot, dialogTheme, manageOnly);
    }

    private async Task ApplyModSelectionAsync(WorkshopItem item, ModRepoPickerResult picker, RowState state,
        IReadOnlyList<WorkshopItem> catalog, XamlRoot root, LauncherDialogTheme dialogTheme,
        WorkshopModConflict? manageOnly = null, WorkshopModUpdate? update = null,
        IReadOnlyList<WorkshopItem>? approvedDependencies = null, CancellationToken? batchToken = null,
        Action<long, long>? bytes = null)
    {
        string key = ItemKey(item.Kind, item.Id);
        using var cacheBatch = DownloadPackageCache.BeginBatch();
        string DependencyFailure(WorkshopItem dependency, string reason) =>
            string.Format(CultureInfo.CurrentCulture, T("workshopDepFailed", "前置依赖「{0}」安装失败：{1}"),
                dependency.LocalizedTitle(_language), reason);
        string? DependencyBlock(IEnumerable<WorkshopItem> dependencies)
        {
            foreach (var dep in dependencies)
                if (InstallationBlock(dep) is { } reason) return DependencyFailure(dep, reason);
            return null;
        }

        if (picker.InstallTargets.Any(t => t.IsCustom && !WorkshopModDialogs.SupportsCustomTarget(item, t)))
        {
            StatusText.Text = WorkshopModDialogs.CustomUnsupported(_language);
            return;
        }

        // Prerequisite dependency resolution across selected install targets (cycle-safe).
        IReadOnlyList<WorkshopItem> dependenciesToInstall = [];
        if (picker.InstallTargets.Count > 0 && item.EffectiveDependencies.Count > 0)
        {
            var installedIds = ComputeInstalledExtensionIdsForTargets(picker.InstallTargets);
            var depPlan = LauncherWorkshopCatalogParser.ResolveDependencies(item, catalog, installedIds);
            // An installed, disabled prerequisite must never be reinstalled or silently enabled.
            var unavailable = depPlan.MissingDependencies.FirstOrDefault(dep => dep.Kind == "mod" &&
                picker.InstallTargets.Any(target =>
                    (target.IsCustom && !WorkshopModDialogs.SupportsCustomTarget(dep, target)) ||
                    (dep.TargetRepos.Count != 0 && !dep.TargetRepos.Contains(target.Repo, StringComparer.OrdinalIgnoreCase)) ||
                    _installedRecords.Any(r => r.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase) &&
                        LauncherWorkshopStore.MatchesTargetBuild(r, target) && !LauncherWorkshopStore.DependencyActive(r))));
            if (unavailable is not null || depPlan.CycleDetected || depPlan.UnresolvedDependencyIds.Count > 0)
            {
                state.IsError = true;
                state.Message = T("workshopModUpdateDependency", "前置依赖缺失或已变更，请在创意工坊中核对。") + " " +
                    (unavailable?.LocalizedTitle(_language) ?? string.Join(", ", depPlan.UnresolvedDependencyIds));
                _states[key] = state;
                RenderList();
                return;
            }
            // Check the entire plan before downloading or installing any earlier dependency.
            if (DependencyBlock(depPlan.MissingDependencies) is { } incompatible)
            {
                state.IsError = true;
                state.Message = incompatible;
                _states[key] = state;
                RenderList();
                return;
            }
            // The picker already disclosed the automatic VISE install per build.
            // Keep the existing confirmation for any other dependency or warning.
            if (update is not null)
            {
                // The batch confirmation lists the exact prerequisites for each selected build.
                // A prerequisite installed by an earlier row drops out of the plan automatically.
                if (depPlan.CycleDetected || depPlan.UnresolvedDependencyIds.Count > 0 ||
                    depPlan.MissingDependencies.Any(dep => approvedDependencies?.Contains(dep) != true ||
                        (dep.Kind == "mod" && _installedRecords.Any(r =>
                            r.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase) &&
                            LauncherWorkshopStore.MatchesTargetBuild(r, update.Build)))))
                {
                    state.IsError = true;
                    state.Message = T("workshopModUpdateDependency", "前置依赖缺失或已变更，请在创意工坊中核对。");
                    return;
                }
                dependenciesToInstall = depPlan.MissingDependencies;
            }
            else if (depPlan.MissingDependencies.Count == 1 &&
                item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins &&
                LauncherWorkshopStore.IsViseRuntimePackage(depPlan.MissingDependencies[0]) &&
                depPlan.UnresolvedDependencyIds.Count == 0 && !depPlan.CycleDetected)
            {
                dependenciesToInstall = depPlan.MissingDependencies;
            }
            else if (depPlan.MissingDependencies.Count > 0 || depPlan.UnresolvedDependencyIds.Count > 0)
            {
                bool proceed = await WorkshopModDialogs.ShowDependencyConfirmDialogAsync(
                    root,
                    dialogTheme,
                    item,
                    depPlan,
                    _language,
                    T,
                    s => SoundRequested?.Invoke(this, s)).ConfigureAwait(true);
                if (!proceed)
                    return;
                dependenciesToInstall = depPlan.MissingDependencies;
            }
        }

        if (_lifetime.IsCancellationRequested) return;
        var approvedDependents = await WorkshopDependencyDialog.ConfirmAsync(
            root, dialogTheme, _language, picker.RemoveRecords, uninstall: true);
        if (approvedDependents is null || _lifetime.IsCancellationRequested) return;
        if (update is null && picker.InstallTargets.Count != 0 && !CanInstallCatalogItem(item))
        {
            StatusText.Text = InstallationBlock(item) ?? T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
            return;
        }
        // The user may return home and start a game while the download is running.
        // A batch update already holds the same lease for its entire queue.
        using var operation = update == null ? _deployment.TryEnter() : null;
        if (update == null && operation == null)
        {
            StatusText.Text = T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
            return;
        }
        state.Busy = true;
        state.IsError = false;
        state.Progress = 0;
        state.ProgressBar = null;
        Interlocked.Exchange(ref state.LastProgressUiTick, 0);
        Interlocked.Exchange(ref state.ProgressDispatchPending, 0);
        state.Message = T("workshopDownloading", "正在下载并校验安装包…");
        _states[key] = state;
        RenderList();

        using var ownTransfer = update == null && picker.InstallTargets.Count > 0 ? StartTransfer() : null;
        using var ownCoordTask = update == null && picker.InstallTargets.Count > 0
            ? _updateTracker.Track(
                "mod",
                item.LocalizedTitle(_language),
                string.Join(", ", picker.InstallTargets.Select(t => WorkshopModDialogs.TargetLabel(t, T)).Distinct()),
                picker.InstallTargets[0].Repo,
                isUpdate: false)
            : null;
        using var modDownloadScope = ownCoordTask is null ? null : ownCoordTask.BindDownload();
        ownCoordTask?.ReportStatus(T("workshopDownloading", "正在下载并校验安装包…"));
        using var ownCoordCts = ownCoordTask is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(batchToken ?? ownTransfer?.Token ?? _lifetime, ownCoordTask.Token);
        if (ownCoordTask is not null) bytes = ownCoordTask.ReportBytes;
        state.Activity = ownTransfer ?? state.Activity;
        state.Activity?.Stage(item.LocalizedTitle(_language));
        var cancellation = ownCoordCts?.Token ?? batchToken ?? ownTransfer?.Token ?? _lifetime;
        IReadOnlyDictionary<string, IReadOnlyList<string>> removedModCompanionMap = picker.RemoveRecords.Count > 0
            ? LauncherWorkshopStore.CaptureModCompanionMap(picker.RemoveRecords)
            : new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        bool shouldPromptOrphanCompanions = false;
        bool cancelled = false;
        try
        {
            if (picker.InstallTargets.FirstOrDefault(t => t.IsCustom) is { } custom &&
                !await Task.Run(() => LauncherWorkshopStore.CurrentDeploymentTarget(custom), cancellation))
            {
                state.IsError = true;
                state.Message = T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
                return;
            }
            if (update is not null)
            {
                if (!await Task.Run(() => LauncherWorkshopStore.IsCurrentModUpdate(update), cancellation))
                {
                    state.IsError = true;
                    state.Message = T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
                    return;
                }
                cancellation.ThrowIfCancellationRequested();
            }
            var extProgress = new LauncherWorkshopStore.TransferProgress(new InlineProgress<double>(p => ReportRowProgress(state, p)), bytes);

            // Re-read the ledger after all dialogs, before any dependency, removal or download.
            var blocked = await Task.Run(() =>
            {
                var latest = LauncherWorkshopRegistry.Default().Load();
                if (manageOnly is not null)
                {
                    var check = WorkshopModConflict.Find(manageOnly.Incoming, manageOnly.Build, latest);
                    if (check?.CanManage != true || !SameOwner(check.Owner!, manageOnly) ||
                        picker.RemoveRecords.Count != 1 || !SameOwner(picker.RemoveRecords[0], manageOnly))
                        return check ?? (manageOnly with { Issue = WorkshopDllIssue.Unverified });
                }
                var planned = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in picker.InstallTargets)
                {
                    foreach (var dep in dependenciesToInstall.Where(d => d.Kind == "mod" && NeedsDependency(d, target, latest)))
                        if (WorkshopModConflict.Find(dep, target, latest, planned) is { } missing) return missing;
                    if (WorkshopModConflict.Find(item, target, latest, planned) is { } issue) return issue;
                }
                return null;
            }).ConfigureAwait(true);
            if (blocked is not null)
            {
                state.IsError = true;
                state.Message = WorkshopModDialogs.DescribeConflict(blocked, catalog, _language, T);
                return;
            }

            // A local theme scan may have completed while confirmation or conflict checks were pending.
            if (DependencyBlock(dependenciesToInstall.Where(dep => dep.Kind == "theme")) is { } changedTheme)
            {
                state.IsError = true;
                state.Message = changedTheme;
                return;
            }

            // Install missing dependencies first in topological order, dispatching each by its Kind.
            foreach (var dep in dependenciesToInstall)
            {
                cancellation.ThrowIfCancellationRequested();
                state.Progress = 0;
                state.Activity?.Stage(dep.LocalizedTitle(_language));
                if (!dep.TryPackage(out _))
                {
                    state.IsError = true;
                    state.Message = string.Format(CultureInfo.CurrentCulture,
                        T("workshopDepFailed", "前置依赖「{0}」安装失败：{1}"),
                        dep.LocalizedTitle(_language),
                        dep.SourceOnly ? T("workshopSource", "源码/详情") : MissingModPackage);
                    return;
                }

                if (string.Equals(dep.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
                {
                    var currentInstalled = ComputeInstalledExtensionIdsForTargets(picker.InstallTargets);
                    if (currentInstalled.Contains(dep.Id))
                        continue;

                    state.Message = string.Format(CultureInfo.CurrentCulture,
                        T("workshopDepInstalling", "正在安装前置依赖「{0}」…"), dep.LocalizedTitle(_language));
                    RenderList();

                    var pluginDepRes = await InstallOrUpdatePluginWithHostAsync(
                        dep,
                        extProgress,
                        cancellation).ConfigureAwait(true);

                    if (!pluginDepRes.Ok)
                    {
                        state.IsError = true;
                        state.Message = string.Format(CultureInfo.CurrentCulture,
                            T("workshopDepFailed", "前置依赖「{0}」安装失败：{1}"),
                            dep.LocalizedTitle(_language),
                            pluginDepRes.Message);
                        return;
                    }
                    continue;
                }

                if (string.Equals(dep.Kind, "theme", StringComparison.OrdinalIgnoreCase))
                {
                    if (_installedThemeIds.Contains(dep.Id) && !_unsupportedThemes.ContainsKey(dep.Id)) continue;

                    state.Message = string.Format(CultureInfo.CurrentCulture,
                        T("workshopDepInstalling", "正在安装前置依赖「{0}」…"), dep.LocalizedTitle(_language));
                    RenderList();

                    var themeProgress = new InlineProgress<LauncherThemeDownloadProgress>(p =>
                    {
                        double ratio = p.Total > 0 ? Math.Clamp((double)p.Received / p.Total, 0.0, 0.95) : 0;
                        ReportRowProgress(state, ratio);
                    });
                    if (await InstallThemePackageAsync(dep, themeProgress, cancellation, allowUpgrade: false) is { } failure)
                    {
                        state.IsError = true;
                        state.Message = DependencyFailure(dep, failure);
                        return;
                    }
                    _ = LauncherWorkshopClient.ReportDownloadAsync(dep.Id, "theme", CancellationToken.None);
                    ReloadLocalState();
                    _installNotifications.ThemesChanged();
                    continue;
                }

                var missingTargets = picker.InstallTargets
                    .Where(target => NeedsDependency(dep, target, _installedRecords))
                    .ToList();

                if (missingTargets.Count == 0)
                    continue;

                state.Message = string.Format(CultureInfo.CurrentCulture,
                    T("workshopDepInstalling", "正在安装前置依赖「{0}」…"), dep.LocalizedTitle(_language));
                RenderList();

                var depResult = await LauncherWorkshopStore.SyncModUnderOperationAsync(
                    dep,
                    missingTargets,
                    removeRecords: [],
                    extProgress,
                    cancellation,
                    language: _language, dependencyCatalog: catalog).ConfigureAwait(true);

                if (depResult.InstalledCount > 0)
                    _ = LauncherWorkshopClient.ReportDownloadAsync(dep.Id, dep.Kind, CancellationToken.None);

                ReloadLocalState();
                if (!depResult.Ok)
                {
                    state.IsError = true;
                    state.Message = string.Format(CultureInfo.CurrentCulture,
                        T("workshopDepFailed", "前置依赖「{0}」安装失败：{1}"), dep.LocalizedTitle(_language), depResult.Summary);
                    _installNotifications.ModsChanged();
                    return;
                }
            }

            state.Message = T("workshopDownloading", "正在下载并校验安装包…");
            RenderList();

            cancellation.ThrowIfCancellationRequested();
            state.Progress = 0;
            state.Activity?.Stage(item.LocalizedTitle(_language));
            IReadOnlyList<WorkshopInstalledRecord> selectedInstallations = update == null ? _installedRecords : [update.Installed];
            var batchResult = await LauncherWorkshopStore.SyncModUnderOperationAsync(
                item,
                picker.InstallTargets,
                picker.RemoveRecords,
                extProgress,
                cancellation,
                language: _language, update: update, approvedDependents: approvedDependents,
                dependencyCatalog: catalog).ConfigureAwait(true);

            batchResult = await LauncherWorkshopStore.RetryBlockedModUpdatesAsync(batchResult, item,
                picker.InstallTargets, selectedInstallations, _language, cancellation,
                (selection, warning) => ConfirmMissingSnapshotAsync(root, dialogTheme, selection, warning),
                approved => LauncherWorkshopStore.SyncModUnderOperationAsync(item, [approved.Build], [],
                    extProgress, cancellation, language: _language, update: approved, dependencyCatalog: catalog));

            state.RollbackUnavailable = batchResult.Details.Any(d => d.Ok &&
                d.Deployment?.Snapshot == ModSnapshotState.Unavailable);
            state.IsError = !batchResult.Ok;
            string message = batchResult.Summary;
            if (batchResult.ShowBackupNotice)
            {
                string tip = item.LocalizedBackupNotice(_language,
                    T("workshopBackupNoticeDefault", "提示：修改器或存档类 Mod 可能修改游戏进度，建议先在「存档」页备份存档。"));
                if (!string.IsNullOrWhiteSpace(tip))
                    message = $"{message}\n{tip}";
            }
            state.Message = message;

            if (batchResult.InstalledCount > 0)
                _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, item.Kind, CancellationToken.None);

            // Install/update selected companion plugins (from RepoPicker or Mod Update dialog).
            List<WorkshopItem> companionsToInstall = [];
            if (batchResult.InstalledCount > 0)
            {
                if (update is not null)
                {
                    foreach (var compDecl in item.CompanionPlugins)
                    {
                        if (_pendingUpdateCompanions.Remove(compDecl.Id, out var compPlugin))
                            companionsToInstall.Add(compPlugin);
                    }
                }
                else if (picker.SelectedCompanionPlugins is { Count: > 0 })
                {
                    companionsToInstall.AddRange(picker.SelectedCompanionPlugins);
                }
            }

            if (companionsToInstall.Count > 0)
            {
                var readyNames = new List<string>();
                var failedLines = new List<string>();
                foreach (var comp in companionsToInstall)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!string.Equals(comp.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ||
                        LauncherWorkshopStore.IsBundledWidgetId(comp.Id) ||
                        !LauncherVersionRequirement.Allows(comp.MinLauncherVersion) ||
                        !comp.TryPackage(out _))
                    {
                        continue;
                    }
                    string compTitle = comp.LocalizedTitle(_language);
                    state.Progress = 0;
                    state.Activity?.Stage(compTitle);
                    state.Message = string.Format(CultureInfo.CurrentCulture,
                        T("workshopCompanionInstalling", "正在安装配套插件「{0}」…"), compTitle);
                    RenderList();

                    var compRes = await InstallOrUpdatePluginWithHostAsync(comp, extProgress, cancellation)
                        .ConfigureAwait(true);
                    if (compRes.Ok && compRes.PendingRestart)
                    {
                        message += $"\n{compTitle} · {compRes.Message}";
                    }
                    else if (compRes.Ok)
                    {
                        readyNames.Add(compTitle);
                    }
                    else
                    {
                        state.IsError = true;
                        failedLines.Add(string.Format(CultureInfo.CurrentCulture,
                            T("workshopCompanionFailed", "配套插件「{0}」安装失败：{1}"), compTitle, compRes.Message));
                    }
                }

                if (readyNames.Count > 0)
                    message = $"{message}\n{string.Format(CultureInfo.CurrentCulture, T("workshopCompanionInstalledSummary", "配套插件已就绪：{0}"), string.Join(" / ", readyNames))}";
                if (failedLines.Count > 0)
                    message = $"{message}\n{string.Join("\n", failedLines)}";
                state.Message = message;
            }

            shouldPromptOrphanCompanions = update is null && batchResult.UninstalledCount > 0 && picker.RemoveRecords.Count > 0;

            ReloadLocalState();
            if (batchResult.InstalledCount > 0)
            {
                var installedIds = _installedRecords.Where(r => r.Kind == "plugin" && Directory.Exists(r.InstalledPath))
                    .Select(r => r.Id).Concat(LoadedPluginVersions().Keys).Concat(BuiltInPluginIds());
                var hints = LauncherWorkshopStore.MissingCompanionHints(
                    _installedRecords.Where(r => item.Id.Equals(r.Id, StringComparison.OrdinalIgnoreCase)),
                    catalog, installedIds, _language, T);
                foreach (var hint in hints)
                    if (!companionsToInstall.Any(p => p.Id.Equals(hint.PluginId, StringComparison.OrdinalIgnoreCase)))
                        state.Message += "\n" + hint.Message;
            }
            _installNotifications.ModsChanged();
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            state.IsError = update is not null;
            state.Message = T("consoleStateCancelled", "已取消");
            if (update is not null && cancellation.IsCancellationRequested) throw;
        }
        catch (Exception ex)
        {
            state.IsError = true;
            state.Message = ex.Message;
        }
        finally
        {
            if (ownCoordTask is not null)
            {
                if (cancelled || (state.IsError && cancellation.IsCancellationRequested))
                    ownCoordTask.Cancelled(T("consoleStateCancelled", "已取消"));
                else
                    ownCoordTask.Complete(!state.IsError, state.Message);
            }
            state.Busy = false;
            state.ProgressBar = null;
            state.Activity = null;
            if (update is null) _ = RecountModUpdatesAsync();
            RenderList();
        }

        if (shouldPromptOrphanCompanions && !_lifetime.IsCancellationRequested)
        {
            await PromptAndRemoveOrphanCompanionsAsync(
                root,
                dialogTheme,
                _language,
                T,
                [item.Id],
                removedModCompanionMap,
                s => SoundRequested?.Invoke(this, s)).ConfigureAwait(true);
        }
    }

    private static bool SameOwner(WorkshopInstalledRecord record, WorkshopModConflict conflict) =>
        conflict.Owner is { } owner && record.SourceType == "workshop" && record.Id.Equals(owner.Id, StringComparison.OrdinalIgnoreCase) &&
        record.Sha256 == owner.Sha256 && record.InstalledAt == owner.InstalledAt && record.Enabled == owner.Enabled &&
        LauncherWorkshopStore.MatchesTargetBuild(record, conflict.Build) &&
        LauncherWorkshopRegistry.SameNormalizedPath(record.InstalledPath, owner.InstalledPath);

    private static bool NeedsDependency(WorkshopItem dep, ModTargetBuild target, IReadOnlyList<WorkshopInstalledRecord> records) =>
        LauncherWorkshopStore.IsViseRuntimePackage(dep)
            ? LauncherWorkshopStore.VisePrefix(target.Directory) is null
            : !records.Any(r =>
                string.Equals(r.Id, dep.Id, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.MatchesTargetBuild(r, target) &&
                LauncherWorkshopStore.DependencyActive(r));

    private HashSet<string> ComputeInstalledExtensionIdsForTargets(IReadOnlyList<ModTargetBuild> targets)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Built-in & loaded plugins
        if (_pluginHost is not null)
        {
            foreach (var p in _pluginHost.Plugins)
            {
                if (!string.IsNullOrWhiteSpace(p.Manifest.Id))
                    result.Add(p.Manifest.Id);
            }
        }

        // Tracked user plugins
        foreach (var r in _installedRecords)
        {
            if (string.Equals(r.Kind, "plugin", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(r.InstalledPath) &&
                Directory.Exists(r.InstalledPath))
            {
                result.Add(r.Id);
            }
        }

        // Installed themes
        foreach (string themeId in _installedThemeIds)
            if (!_unsupportedThemes.ContainsKey(themeId)) result.Add(themeId);

        if (targets.Count == 0)
            return result;

        // Mods installed across EVERY selected target build (layout-aware, including appdata-mods)
        var activeMods = _installedRecords
            .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase) && LauncherWorkshopStore.DependencyActive(r))
            .ToList();

        var candidateIds = activeMods.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string id in candidateIds)
        {
            bool presentEverywhere = targets.All(target => activeMods.Any(r =>
                string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.MatchesTargetBuild(r, target)));
            if (presentEverywhere)
                result.Add(id);
        }
        // A manually installed runtime has no ledger. Conversely, a disabled or partially
        // removed runtime can still have tracked files without a usable loader.
        if (targets.All(target => LauncherWorkshopStore.VisePrefix(target.Directory) is not null &&
            !_installedRecords.Any(r => r.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.MatchesTargetBuild(r, target) && !LauncherWorkshopStore.DependencyActive(r))))
            result.Add(LauncherWorkshopCatalogParser.ViseRuntimeId);
        else
            result.Remove(LauncherWorkshopCatalogParser.ViseRuntimeId);
        return result;
    }

    private string? InstallationBlock(WorkshopItem item, bool installedMod = false)
    {
        if (item.Kind == "theme")
        {
            if (_themeReadFailed) return ThemeReadError;
            if (_unsupportedThemes.TryGetValue(item.Id, out var incompatible)) return IncompatibleThemeMessage(incompatible);
            if (_themeStore is null || _themeClient is null || item.ThemeEntry is null)
                return T("workshopThemeUnavailable", "主题包商店暂不可用。");
        }
        if (!CanInstallCatalogItem(item)) return CatalogReadOnlyMessage;
        if (item.IsThemeBlocked(LauncherThemeSupport.IsSupported)) return ThemeUnavailableMessage;
        if (!LauncherVersionRequirement.Allows(item.MinLauncherVersion))
            return installedMod ? InstalledModVersionNotice(item.MinLauncherVersion)
                : LauncherVersionRequirement.Label(item.MinLauncherVersion, _language);
        return LauncherWorkshopStore.IsCompatibleWorkshopPackage(item)
            ? null : LauncherWorkshopStore.CompatibilityNotice(_language);
    }

    private async Task<(bool Ok, string Message)> InstallItemAsync(WorkshopItem item, Action<double>? reportProgress = null)
    {
        if (InstallationBlock(item) is { } reason) return (false, reason);
        string key = ItemKey(item.Kind, item.Id);
        var state = _states.TryGetValue(key, out var existing) ? existing : new RowState();
        using var operation = item.Kind == "plugin" ? _deployment.TryEnter() : null;
        if (state.Busy || (_removingThemes && item.Kind == "theme") || (item.Kind == "plugin" && operation is null))
        {
            StatusText.Text = T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
            return (false, T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
        }
        using var transfer = StartTransfer();
        transfer.Stage(item.LocalizedTitle(_language));
        bool isUpdate = item.Kind == "theme" ? _installedThemeIds.Contains(item.Id) :
            _installedRecords.Any(r => r.Kind == item.Kind && r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        using var task = _updateTracker.Track(item.Kind, item.LocalizedTitle(_language),
            KindLabel(item.Kind), isUpdate: isUpdate);
        using var downloadScope = task.BindDownload();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token, task.Token);
        bool cancelled = false;
        state.Activity = transfer;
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
            task.ReportStatus(state.Message);
            void OnProgress(double value)
            {
                task.ReportRatio(value);
                reportProgress?.Invoke(value);
            }
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            {
                var progress = new InlineProgress<LauncherThemeDownloadProgress>(p =>
                {
                    double ratio = p.Total > 0 ? Math.Clamp((double)p.Received / p.Total, 0.0, 0.95) : 0;
                    ReportRowProgress(state, ratio, OnProgress);
                });
                if (await InstallThemePackageAsync(item, progress, linked.Token, allowUpgrade: true) is { } failure)
                {
                    state.IsError = true;
                    state.Message = failure;
                    return (false, failure);
                }

                _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, "theme", CancellationToken.None);
                state.Progress = 1.0;
                state.Message = T("workshopInstalledOk", "安装完成！");
                ReloadLocalState();
                _installNotifications.ThemesChanged();
                return (true, state.Message);
            }

            reportProgress?.Invoke(0);
            var extProgress = new LauncherWorkshopStore.TransferProgress(new InlineProgress<double>(p => ReportRowProgress(state, p, OnProgress)), task.ReportBytes);
            WorkshopOperationResult result;
            if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
            {
                result = await InstallOrUpdatePluginWithHostAsync(item, extProgress, linked.Token).ConfigureAwait(true);
                state.IsError = !result.Ok;
                state.Message = result.Message;
            }
            else
            {
                result = await LauncherWorkshopStore.InstallOrUpdateExtensionAsync(
                    item,
                    requestedRepo: null,
                    extProgress,
                    linked.Token,
                    language: _language).ConfigureAwait(true);

                state.IsError = !result.Ok;
                state.Message = result.Message;
                if (result.Ok)
                {
                    _ = LauncherWorkshopClient.ReportDownloadAsync(item.Id, item.Kind, CancellationToken.None);
                    ReloadLocalState();
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            state.Message = T("consoleStateCancelled", "已取消");
            return (false, state.Message);
        }
        catch (Exception ex)
        {
            state.IsError = true;
            LauncherLog.Write("workshop", $"Install failed: {ex.Message}");
            state.Message = item.Kind == "plugin" ? T("updatesActionFailed", "更新未完成，请重新检查后重试。") : ex.Message;
        }
        finally
        {
            if (cancelled || (state.IsError && linked.IsCancellationRequested))
                task.Cancelled(T("consoleStateCancelled", "已取消"));
            else task.Complete(!state.IsError, state.Message);
            state.Activity = null;
            state.Busy = false;
            state.ProgressBar = null;
            if (_themeManagement && item.Kind == "theme") RenderInstalledThemes();
            else RenderList();
        }
        return (!state.IsError, state.Message);
    }

    private void ReportRowProgress(RowState state, double progress, Action<double>? reportProgress = null)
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

        var activity = state.Activity;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                // A queued tick must not update a subsequent retry of the same item.
                if (!ReferenceEquals(state.Activity, activity)) return;
                Interlocked.Exchange(ref state.ProgressDispatchPending, 0);
                if (!state.Busy)
                    return;
                state.Activity?.Update(state.Progress);
                reportProgress?.Invoke(state.Progress);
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

    private async Task UninstallItemAsync(WorkshopItem item)
    {
        if (item.Kind == "mod")
        {
            _ = ManageModAsync(item);
            return;
        }
        SoundRequested?.Invoke(this, "selected");
        string key = ItemKey(item.Kind, item.Id);
        var state = _states.TryGetValue(key, out var existing) ? existing : new RowState();
        _states[key] = state;

        try
        {
            if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
            {
                var confirmed = _unsupportedThemes.GetValueOrDefault(item.Id);
                var confirmedPack = _installedThemes.GetValueOrDefault(item.Id);
                if (confirmed == null && confirmedPack == null) return;
                var lifetime = _lifetime;
                if (!await ConfirmThemeRemovalAsync(item.Id, confirmed?.DisplayName ?? item.LocalizedTitle(_language)) ||
                    lifetime.IsCancellationRequested || lifetime != _lifetime ||
                    !ReferenceEquals(confirmed, _unsupportedThemes.GetValueOrDefault(item.Id)) ||
                    !ReferenceEquals(confirmedPack, _installedThemes.GetValueOrDefault(item.Id))) return;
                if (!_themeReadFailed && _themeStore is not null)
                {
                    bool removed;
                    try { removed = await _themeStore.UninstallAsync(item.Id, confirmed, confirmedPack, lifetime); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                    if (lifetime.IsCancellationRequested || lifetime != _lifetime) return;
                    if (removed)
                    {
                        _installedThemeIds.Remove(item.Id);
                        _installedThemes.Remove(item.Id);
                        _unsupportedThemes.Remove(item.Id);
                        _themeRecords?.Forget(item.Id);
                    }
                    ReloadLocalState();
                    state.IsError = !removed;
                    state.Message = removed
                        ? T("workshopUninstalledOk", "已卸载。")
                        : ThemeReadError;
                    _installNotifications.ThemesChanged();
                }
            }
            else
            {
                if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
                {
                    var selected = _installedRecords.FirstOrDefault(r => r.Kind == "plugin" &&
                        r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
                    if (state.Busy || XamlRoot is null || _pluginHost is not { } host || _text is null ||
                        !await PluginsPane.ConfirmRemoveAsync(host, item.LocalizedTitle(_language), XamlRoot,
                            DialogTheme, _text.Get, () => SoundRequested?.Invoke(this, "back")) ||
                        _lifetime.IsCancellationRequested)
                        return;
                    using var operation = _deployment.TryEnter();
                    var current = LauncherWorkshopRegistry.Default().Find("plugin", item.Id);
                    if (selected is null || current is null || selected.InstalledAt != current.InstalledAt ||
                        selected.Sha256 != current.Sha256 ||
                        !LauncherWorkshopRegistry.SameNormalizedPath(selected.InstalledPath, current.InstalledPath))
                    {
                        RefreshLocalStateIfLoaded();
                        StatusText.Text = T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
                        return;
                    }
                    var (ok, msg) = operation is null
                        ? (false, T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"))
                        : RemoveWorkshopPlugin(item.Id, _language);
                    state.IsError = !ok;
                    state.Message = msg;
                    _installNotifications.PluginsChanged();
                    await RecountModUpdatesAsync();
                }
                else
                {
                    var res = LauncherWorkshopStore.UninstallExtension(item.Kind, item.Id, language: _language);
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
        public bool CheckingConflicts { get; set; }
        public double Progress
        {
            get => Volatile.Read(ref _progress);
            set => Volatile.Write(ref _progress, value);
        }
        public string Message { get; set; } = string.Empty;
        public bool IsError { get; set; }
        public bool RollbackUnavailable { get; set; }
        public ProgressBar? ProgressBar { get; set; }
        public Transfer? Activity { get; set; }
        public long LastProgressUiTick;
        public int ProgressDispatchPending;
    }
}
