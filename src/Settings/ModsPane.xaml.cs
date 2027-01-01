using System.Globalization;
using System.Numerics;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置「游戏」分组下的「Mod」管理页：按已部署仓库分组展示工坊与本地导入的 Mod
///（支持分仓库启用/禁用 .dll ↔ .dll.disabled、打开配置目录、精确台账卸载与本地 .zip/.dll 导入），
/// 以及各已部署端口/游戏目录下 <c>mods/</c> 文件夹中的本地文件
///（<c>.dll</c> 可逐个启用/禁用，任意文件或文件夹可确认后删除）。
/// </summary>
public sealed partial class ModsPane : UserControl
{
    private Engine.LauncherPortOperation _deployment = null!;
    private readonly GameSettingsSession.Subscription _gameSubscription = new();
    private CancellationTokenSource? _rollback;
    private WindowSettings _access = null!;
    private Engine.LauncherUpdateCoordinator _updateTracker = null!;
    internal void AttachServices(Engine.LauncherUpdateCoordinator updates, Engine.LauncherPortOperation deployment, WindowSettings access)
    {
        _configLifetime++;
        _rollback?.Cancel();
        _deployment = deployment;
        _updateTracker = updates;
        _access = access;
        if (IsLoaded) _gameSubscription.Bind(access.Game, ShowSessionMode);
    }

    private readonly List<Button> _dynamicButtons = [];
    private readonly List<Button> _localModButtons = [];
    private readonly List<ToggleSwitch> _localModToggles = [];
    // 「全部禁用 / 全部启用」当前该做哪个动作：null = 当前文件夹没有可切换的 .dll。
    private bool? _localBatchEnable;
    private readonly List<Control> _dynamicToggles = [];
    private readonly List<ModFolderOption> _folders = [];
    private bool _syncingCombo;
    private bool _hasOpenedOnce;
    // Disk metadata is for presentation only. Never use it for updates or repairs.
    private IReadOnlyDictionary<string, WorkshopItem>? _displayCatalog;
    private bool _userSelectedScope;
    private bool _userToggledLocalExpander;
    internal LauncherDialogTheme DialogTheme { get; set; }
    private bool _rounded = true;
    private LauncherText? _text;
    private string _language = "zh-CN";

    private readonly Brush _cardBrush;
    private readonly Brush _lineBrush;
    private readonly Brush _textBrush;
    private readonly Brush _mutedBrush;
    private readonly Brush _accentBrush;
    private readonly Brush _accentSoftBrush;
    private readonly Brush _onAccentSoftBrush;

    public ModsPane()
    {
        InitializeComponent();
        Loaded += (_, _) => { _gameSubscription.Bind(_access?.Game, ShowSessionMode); if (_access != null) ShowSessionMode(); };
        Unloaded += (_, _) =>
        {
            _configLifetime++;
            _rollback?.Cancel();
            _gameSubscription.Clear();
            _refreshGeneration++;
            InventoryProgress.Visibility = Visibility.Collapsed;
            _filesGeneration++;
        };
        LocalFilesExpander.Expanding += (_, _) => { if (!_syncingCombo) _userToggledLocalExpander = true; };
        LocalFilesExpander.Collapsed += (_, _) => { if (!_syncingCombo) _userToggledLocalExpander = true; };
        if (ModMotionEnabled)
        {
            LauncherButtonMotion.AttachFade(SafeModeNote);
            LauncherButtonMotion.AttachFade(SyncHint);
        }
        // Avoid AddDelete/Reposition/Entrance transitions on the dynamic mod row list:
        // rapid refreshes or tab switches otherwise leave overlapping toggle ghost rows.
        WorkshopModsHost.ChildrenTransitions = null;
        _cardBrush = (Brush)Resources["ModsCardBrush"];
        _lineBrush = (Brush)Resources["ModsLineBrush"];
        _textBrush = (Brush)Resources["ModsTextBrush"];
        _mutedBrush = (Brush)Resources["ModsMutedBrush"];
        _accentBrush = (Brush)Resources["ModsAccentBrush"];
        _accentSoftBrush = (Brush)Resources["ModsAccentSoftBrush"];
        _onAccentSoftBrush = (Brush)Resources["ModsOnAccentSoftBrush"];
    }

    internal event EventHandler? OpenWorkshopRequested;
    internal event EventHandler? ModsChanged;
    internal event Action<string?>? OpenRepositoryPickerRequested;
    internal event EventHandler<string>? SoundRequested;
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    private void ShowSessionMode()
    {
        SafeModeNote.Visibility = _access.Game.SafeMode ? Visibility.Visible : Visibility.Collapsed;
        SafeModeNote.Text = _access.Game.SafeMode
            ? _access.Game.Repo + " · " + T("gamePinSafe", "") : "";
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _language = text.Language;
        ShowSessionMode();
        ToolTipService.SetToolTip(ModSearch, T("modsSubtitle", ""));
        ImportLocalButtonText.Text = T("modsImportLocal", "导入本地 Mod");
        UpdateWorkshopLink();
        SyncHint.Text = string.Format(PackText(
            "要迁移 Mod，请先切换到旧版本，勾选 Mod，点击「{0}」，再选择新版本。",
            "要移轉 Mod，請先切換到舊版本，勾選 Mod，按一下「{0}」，再選擇新版本。",
            "To transfer mods, switch to the old version, select the mods, choose “{0}”, then select the new version.",
            "Mod を移行するには、旧バージョンに切り替え、Mod を選択して「{0}」を押し、新バージョンを選択します。"),
            T("modsSyncToBuilds", "同步到其他仓库"));
        AutomationProperties.SetName(FolderComboBox, T("modsScope", "管理范围"));
        OpenFolderButtonText.Text = T("modsOpenFolder", "打开 mods 文件夹");
        ToolTipService.SetToolTip(OpenFolderButton, OpenFolderButtonText.Text);
        ToolTipService.SetToolTip(RefreshButton, T("workshopRefresh", "刷新"));
        AutomationProperties.SetName(ModSearch, T("modsSearchShort", "搜索名称或 ID"));
        NoMatches.Text = T("modsNoMatches", "没有符合筛选条件的 Mod。");
        var empty = T("modsWorkshopEmpty", "未发现已安装的 Mod。可导入本地 Mod 或前往创意工坊获取。");
        int split = empty.IndexOfAny(['。', '.']);
        EmptyHeading.Text = split > 0 ? empty[..split] : empty;
        EmptyHint.Text = split > 0 ? empty[(split + 1)..].Trim() : string.Empty;
        EmptyHint.Visibility = EmptyHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LayoutScope();
        CheckScope.Content = T("aiCheckUpdate", "检查更新");
        RepairMissing.Content = T("modsBulkRepair", "修复");
        ExtrasSectionTitle.Text = T("modsExtrasTitle", "扩展组件");
        ExtrasHintText.Text = T("modsExtrasHint",
            "启动时勾过「记住我的选择」的仓库会列在这里。点「恢复询问」清掉记忆，下次启动重新弹窗。");
        AutomationProperties.SetName(ImportLocalButton, ImportLocalButtonText.Text);
        AutomationProperties.SetName(OpenFolderButton, OpenFolderButtonText.Text);
        AutomationProperties.SetName(RefreshButton, T("workshopRefresh", "刷新"));
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        PaneAdaptivePalette.ApplyBase(Resources, "Mods", card, line, text, muted, accent, accentSoft);
    }

    internal void ApplyExtendedPalette(Brush surface, Brush onAccentSoft, bool highContrast = false)
    {
        PaneAdaptivePalette.ApplyExtended(Resources, "Mods", surface, onAccentSoft, highContrast);
        if (!highContrast)
        {
            UpdateScope.Background = new SolidColorBrush(DialogTheme.ControlAccent);
            UpdateScope.Foreground = new SolidColorBrush(DialogTheme.OnAccent);
        }
        else
        {
            UpdateScope.ClearValue(BackgroundProperty);
            UpdateScope.ClearValue(ForegroundProperty);
        }
        // The owner applies localization, base colors and extended colors together.
        // Refresh the localized inventory once, after all three have arrived.
        Refresh();
    }

    private void ApplyControlCorners(Control control) =>
        LauncherCornerStyle.Apply(control, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);

    internal void ApplyCornerRadius(CornerRadius radius)
    {
        _rounded = radius.TopLeft > 0;
        var cardDesign = new CornerRadius(8);

        LauncherCornerStyle.Apply(HeaderCard, Border.CornerRadiusProperty, default, _rounded);
        LauncherCornerStyle.Apply(LocalFilesCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        LauncherCornerStyle.Apply(ExtrasCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        ApplyControlCorners(FolderComboBox);
        foreach (var button in new[] { ImportLocalButton, OpenWorkshopButton, RefreshButton, OpenFolderButton, LocalFilesBatchButton, UpdateScope })
            ApplyControlCorners(button);
        foreach (var button in _dynamicButtons)
            ApplyControlCorners(button);
        foreach (var button in _localModButtons)
            ApplyControlCorners(button);
        LauncherCornerStyle.Sweep(HeaderCard, _rounded);
        LauncherCornerStyle.Sweep(IssueSummary, _rounded);
        LauncherCornerStyle.Sweep(WorkshopModsHost, _rounded);
    }

    internal Control[] FocusStops()
    {
        var stops = new List<Control>
        {
            FolderComboBox, OpenFolderButton, RefreshButton, ImportLocalButton, OpenWorkshopButton,
            ModSearch, CheckScope, UpdateScope, FilterAll, FilterEnabled, FilterUpdates, FilterIssues, FilterDependencies, RepairMissing,
            LocalFilesExpander, LocalFilesBatchButton,
        };
        stops.AddRange(_dynamicToggles.Where(c => c.IsEnabled && c.Visibility == Visibility.Visible));
        stops.AddRange(_dynamicButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
        stops.AddRange(_localModButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
        stops.AddRange(_localModToggles.Where(t => t.IsEnabled && t.Visibility == Visibility.Visible));
        return stops.Where(IsAvailable).ToArray();

        static bool IsAvailable(Control control)
        {
            if (!control.IsEnabled) return false;
            for (DependencyObject? node = control; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
                if (node is Expander { IsExpanded: false } && node != control) return false;
            }
            return true;
        }
    }

    internal void OnOpened()
    {
        if (!_hasOpenedOnce)
        {
            _hasOpenedOnce = true;
            _filter = FilterAll;
            _syncingCombo = true;
            ModSearch.Text = "";
            if (!_userToggledLocalExpander)
                LocalFilesExpander.IsExpanded = false;
            _syncingCombo = false;
        }
        // Keep the current view while the low-priority refresh checks external changes.
        QueueRefresh(resetScope: !_userSelectedScope);
    }

    private bool IsModsPageActive => Visibility == Visibility.Visible && CanShowSync?.Invoke() != false;
    private int _refreshGeneration, _filesGeneration;
    private bool _refreshQueued, _resetScope;
    private (string Id, string Title, ModMenu Menu)[] _extras = [];

    internal void Refresh() => QueueRefresh(resetScope: false);

    private void QueueRefresh(bool resetScope)
    {
        if (!IsModsPageActive) return;
        _refreshGeneration++;
        _resetScope |= resetScope;
        if (_refreshQueued) return;
        _refreshQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _refreshQueued = false;
            bool reset = _resetScope;
            _resetScope = false;
            if (Visibility == Visibility.Visible && IsLoaded) _ = ReadInventoryAsync(_refreshGeneration, reset);
        });
    }

    // Never touch XAML, the live plugin host or user settings on a worker.
    // Keep the previous view until the latest request owns a complete snapshot.
    private async Task ReadInventoryAsync(int generation, bool reset)
    {
        bool Current() => generation == _refreshGeneration && IsLoaded && Visibility == Visibility.Visible;
        // Avoid flashing a progress strip on fast reads or when cached rows are already visible.
        if (WorkshopModsHost.Children.Count == 0) _ = ShowPendingInventoryAsync(generation);
        try
        {
            string? gameDir = _access.Current.GameDir;
            string customPath = _access.Current.Ui.CustomRepositoryExecutable;
            bool needPreview = _catalog.Count == 0 && _displayCatalog is null;
            var data = await Task.Run(() =>
            {
                var builds = LauncherInstalledBuilds.Load();
                var available = builds.Where(b => !string.IsNullOrWhiteSpace(b.Directory) && Directory.Exists(b.Directory)).ToList();
                if (LauncherWorkshopStore.CustomModBuild() is { } custom) available.Add(custom);
                var records = LauncherWorkshopRegistry.Default().Load();
                var mods = LauncherWorkshopStore.VisibleModRecords(records)
                    .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase)).ToList();
                var configurable = ModConfigSession.ConfigurableRows(mods);
                var extras = ModMenu.ExtraMenus(builds).ToArray();
                var health = new Dictionary<WorkshopInstalledRecord, ModHealth>();
                foreach (var mod in mods) health[mod] = LauncherWorkshopStore.GetModHealth(mod);
                var preview = needPreview && mods.Any(m => m.SourceType == "workshop")
                    ? LauncherWorkshopClient.ReadCachedCatalogPreview()?.Where(i => i.Kind == "mod")
                        .DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase)
                    : null;
                return (available, records, mods, configurable, extras, health, preview, game: Directory.Exists(gameDir) ? gameDir : null);
            });
            if (!Current()) return;
            if (customPath != _access.Current.Ui.CustomRepositoryExecutable) { QueueRefresh(reset); return; }
            _displayCatalog ??= data.preview;
            RebuildFolderOptions(reset, data.available, data.game);
            _inventory = data.mods;
            _trackedFilesInventory = data.records;
            ReadInstalledPlugins(data.records);
            ResolveCompanionHints();
            _configurableRows = data.configurable;
            _extras = data.extras;
            _health.Clear();
            foreach (var pair in data.health) _health[pair.Key] = pair.Value;
            RenderScope();
        }
        catch (Exception error)
        {
            if (!Current()) return;
            StatusText.Text = T("modsCheckFailed", "无法核对模组状态，请稍后重试。");
            LauncherLog.Write("mods", $"Inventory unavailable: {error.GetType().Name}");
        }
        finally
        {
            if (generation == _refreshGeneration)
            {
                _refreshGeneration++;
                InventoryProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task ShowPendingInventoryAsync(int generation)
    {
        await Task.Delay(180);
        if (IsLoaded && generation == _refreshGeneration && IsModsPageActive && WorkshopModsHost.Children.Count == 0)
            InventoryProgress.Visibility = Visibility.Visible;
    }

    private void RenderScope()
    {
        _showAllBuilds = SelectedFolder()?.Path == "";
        OpenFolderButton.IsEnabled = !_showAllBuilds;
        RenderWorkshopMods();
        RenderRememberedExtras();
        RenderLocalFiles();
    }

    /// <summary>
    /// 「扩展组件」卡片：列出勾过「记住我的选择」的仓库，每个仓库一个「恢复询问」。
    /// 点一下就清掉 remember / chosen / unchosen 三个标记，下次启动重新弹清单。
    /// </summary>
    private void RenderRememberedExtras()
    {
        ExtrasHost.Children.Clear();
        var settings = _access.Current;

        var remembered = settings.Ui.LaunchProfiles
            .Where(entry => RepositoryExtras.HasChoices(entry.Value))
            .Select(entry => entry.Key)
            .OrderBy(repo => repo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var (id, legacyTitle, menu) in _extras)
        {
            string title = WorkshopTitle(id, legacyTitle);
            var button = CreateActionButton($"{title} · {T("modsMenu", "菜单")}",
                "ModsExtraMenu_" + id);
            button.Click += async (_, _) => await RunModActionAsync("Menu", () => ShowExtraMenuAsync(menu, title));
            ExtrasHost.Children.Add(button);
        }
        ExtrasSectionTitle.Visibility = ExtrasCard.Visibility = remembered.Count == 0 && ExtrasHost.Children.Count == 0
            ? Visibility.Collapsed : Visibility.Visible;
        ExtrasHintText.Visibility = remembered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (string repo in remembered)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = repo,
                FontSize = 12,
                Foreground = _textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(name, 0);
            row.Children.Add(name);

            var restore = CreateActionButton(T("modsExtrasRestore", "恢复询问"), "ModsExtrasRestore_" + repo);
            var reset = _access.CaptureExtraReset(settings, repo);
            int page = _configLifetime;
            restore.Click += (_, _) =>
            {
                if (page != _configLifetime || !IsLoaded) return;
                if (reset()) SoundRequested?.Invoke(this, "click");
                else StatusText.Text = T("updatePreferenceSaveFailed", "无法保存设置，请重试。");
                RenderResults();
            };
            Grid.SetColumn(restore, 1);
            row.Children.Add(restore);

            ExtrasHost.Children.Add(row);
        }
    }

    private string T(string key, string fallback)
    {
        if (_text is null)
            return fallback;
        string val = _text.Get(key);
        return string.IsNullOrWhiteSpace(val) || string.Equals(val, key, StringComparison.Ordinal) ? fallback : val;
    }

    private void RebuildFolderOptions(bool resetScope, IReadOnlyList<InstalledBuild> builds, string? gameDir)
    {
        string? previousPath = resetScope ? null : SelectedFolder()?.Path;
        _folders.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Deployed ports' mods/ directories
        foreach (var build in builds)
        {
            string modsDir = Path.Combine(build.Directory, "mods");
            if (seen.Add(modsDir))
                _folders.Add(new ModFolderOption(build.Source == "custom"
                    ? $"{T("customRepository", "自定义仓库")} · {build.FileName}" : $"{build.Repo} ({build.Version})", modsDir, build));
        }

        // 2. Game directory mods/ folder if configured
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            string gameModsDir = Path.Combine(gameDir, "mods");
            if (seen.Add(gameModsDir))
                _folders.Add(new ModFolderOption(T("modsGameDirFolder", "游戏目录 mods"), gameModsDir));
        }

        // 3. Fallback workshop-mods staging folder
        string fallbackDir = Path.Combine(LauncherPaths.DownloadDir, "workshop-mods");
        if (seen.Add(fallbackDir))
            _folders.Add(new ModFolderOption(T("modsFallbackFolder", "通用工坊 Mod 目录"), fallbackDir));

        _folders.Add(new ModFolderOption(T("modsAllBuilds", "全部仓库"), ""));
        var ui = _access.Current.Ui;
        _syncingCombo = true;
        try
        {
            FolderComboBox.Items.Clear();
            int selectIdx = _folders.FindIndex(f => f.Build is { } build &&
                build.Repo.Equals(ui.SelectedRepo, StringComparison.OrdinalIgnoreCase) &&
                build.Version.Equals(ui.SelectedVersion, StringComparison.OrdinalIgnoreCase));
            if (selectIdx < 0)
                selectIdx = Math.Max(0, _folders.FindIndex(f => f.Build?.Repo.Equals(ui.SelectedRepo, StringComparison.OrdinalIgnoreCase) == true));
            for (int i = 0; i < _folders.Count; i++)
            {
                FolderComboBox.Items.Add(_folders[i].Label);
                if (string.Equals(_folders[i].Path, previousPath, StringComparison.OrdinalIgnoreCase))
                    selectIdx = i;
            }
            if (_folders.Count > 0)
                FolderComboBox.SelectedIndex = selectIdx;
        }
        finally
        {
            _syncingCombo = false;
        }

        ToolTipService.SetToolTip(FolderComboBox, SelectedFolder()?.Path);
    }

    private ModFolderOption? SelectedFolder() =>
        FolderComboBox.SelectedIndex >= 0 && FolderComboBox.SelectedIndex < _folders.Count
            ? _folders[FolderComboBox.SelectedIndex]
            : _folders.FirstOrDefault();

    private void ClearDynamicControls()
    {
        foreach (var btn in _dynamicButtons)
            FocusButtonRemoved?.Invoke(btn);
        _dynamicButtons.Clear();
        _dynamicToggles.Clear();
    }

    private void RenderWorkshopMods()
    {
        _refreshModTitles = null;
        _updateRowRefresh.Clear();
        ClearDynamicControls();
        WorkshopModsHost.Children.Clear();
        var allMods = _inventory;
        var mods = FilterInventory(allMods);
        if (mods.Count == 0)
        {
            if (!HasOtherBuilds) return;
            int otherBuildsCount = allMods.Count;
            var emptyStack = new StackPanel { Spacing = 8 };
            emptyStack.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture,
                    T("modsOtherBuildsEmptyFormat", "当前所选仓库暂无已装 Mod；其他仓库/版本另有 {0} 个已装 Mod。"),
                    otherBuildsCount),
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            var switchAll = CreateActionButton(T("modsSwitchToAllBuilds", "切换到全部仓库"),
                "ModsSwitchToAllBuildsButton", accent: true);
            switchAll.HorizontalAlignment = HorizontalAlignment.Left;
            switchAll.Click += (_, _) =>
            {
                int allIdx = _folders.FindIndex(f => f.Path.Length == 0);
                if (allIdx < 0) return;
                _userSelectedScope = true;
                FolderComboBox.SelectedIndex = allIdx;
            };
            emptyStack.Children.Add(switchAll);
            var emptyCard = new Border
            {
                Background = _cardBrush,
                BorderBrush = _lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Child = emptyStack,
            };
            LauncherCornerStyle.Sweep(emptyCard, _rounded);
            WorkshopModsHost.Children.Add(emptyCard);
            return;
        }

        var groups = mods.OrderBy(m => m.TargetRepo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.TargetVersion).ThenBy(m => m.TargetBuildId)
            .ThenBy(ModTitle, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(m => (m.TargetRepo, m.TargetVersion, m.TargetBuildId));

        int groupId = 0;
        foreach (var group in groups)
        {
            if (_showAllBuilds)
            {
                var (repo, version, id) = group.Key;
                string label = repo == LauncherLocalRepository.Id
                    ? $"{T("customRepository", "自定义仓库")} · {group.First().InstalledPath}"
                    : string.Join(" · ", new[] { repo, version, id }.Where(v => !string.IsNullOrWhiteSpace(v)));
                WorkshopModsHost.Children.Add(new TextBlock
                {
                    Text = string.Format(CultureInfo.CurrentCulture, T("modsRepoGroupHeader", "{0} · {1} 个 Mod"),
                        label.Length > 0 ? label : T("modsUngroupedRepo", "通用 / 未关联仓库"), group.Count()),
                    FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, Foreground = _mutedBrush, Margin = new Thickness(4, 4, 4, 0),
                });
            }
            string prefix = $"ModsGroup{groupId++}";
            var split = group.ToLookup(m => IsSharedDependency(m, allMods));
            void AddRows(Panel host, bool dependencies)
            {
                var batch = new PackageSelection<WorkshopInstalledRecord>(prefix + (dependencies ? "Deps" : ""), T,
                    _dynamicToggles, () => SoundRequested?.Invoke(this, "toggle"), hideInactive: true, animate: ModMotionEnabled,
                    selectionFormat: !dependencies && split.Contains(true)
                        ? T("modsSelectRegular", "全选普通 Mod ({0}/{1})") : null);
                host.Children.Add(batch.Tools);
                foreach (var mod in split[dependencies])
                    host.Children.Add(BuildModCard(batch, mod,
                        dependencies ? DependentCount(mod, allMods) : null));
                AddBatchTools(batch);
            }
            if (split.Contains(false)) AddRows(WorkshopModsHost, false);
            if (!split.Contains(true)) continue;
            var items = new StackPanel { Spacing = 5 };
            var expander = new Expander
            {
                Header = string.Format(CultureInfo.CurrentCulture, T("modsSharedPrerequisitesFormat", "公共前置组件（{0}）"), split[true].Count()),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = ShowDependencies || !split.Contains(false) || split[true].Any(m => HealthOf(m) != ModHealth.Ready),
                Content = items,
            };
            AutomationProperties.SetAutomationId(expander, prefix + "Dependencies");
            _dynamicToggles.Add(expander);
            AddRows(items, true);
            expander.Expanding += (_, _) => SoundRequested?.Invoke(this, "toggle");
            expander.Collapsed += (_, _) => SoundRequested?.Invoke(this, "toggle");
            LauncherCornerStyle.Sweep(expander, _rounded);
            WorkshopModsHost.Children.Add(expander);
        }
    }

    private static int DependentCount(WorkshopInstalledRecord mod, IReadOnlyList<WorkshopInstalledRecord> allMods) =>
        allMods.Count(child => child != mod && LauncherWorkshopStore.DependsOn(child, mod));

    private static bool IsSharedDependency(WorkshopInstalledRecord mod, IReadOnlyList<WorkshopInstalledRecord> allMods) =>
        mod.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase) ||
        mod.Id.Equals("community.vise-luau", StringComparison.OrdinalIgnoreCase) || DependentCount(mod, allMods) > 0;

    private Border BuildModCard(PackageSelection<WorkshopInstalledRecord> batch, WorkshopInstalledRecord mod, int? dependentCount)
    {
        string safeKey = LauncherPaths.SafeSegment($"{mod.Id}_{mod.TargetRepo}_{mod.TargetVersion}_{mod.TargetBuildId}");
        bool isLocal = string.Equals(mod.SourceType, "local", StringComparison.OrdinalIgnoreCase);
        bool isPack = IsPack(mod);
        var health = HealthOf(mod);
        var nameText = new TextBlock
        {
            FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = mod.Enabled ? _textBrush : _mutedBrush, TextWrapping = TextWrapping.Wrap,
        };
        var meta = new TextBlock { FontSize = isPack ? 12 : 11.5, TextWrapping = TextWrapping.Wrap, Foreground = _mutedBrush };
        void RefreshMetadata()
        {
            meta.Inlines.Clear();
            meta.Inlines.Add(new Run { Text = isLocal ? T("modsVersionLocal", "本地文件") : "v" + mod.Version.TrimStart('v', 'V') });
            if (isPack)
                AppendPackMetadata(mod, meta);
            else if (UpdateFor(mod) is { } update)
            {
                meta.Inlines.Add(new Run { Text = " → " });
                meta.Inlines.Add(new Run { Text = "v" + update.Item.Version.TrimStart('v', 'V'),
                    Foreground = _accentBrush, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            }
            var fields = new List<string>();
            if (health != ModHealth.Ready)
                fields.Add(health == ModHealth.Missing ? T("modsFileMissing", "文件缺失") : T("modsFileChanged", "文件冲突"));
            if (isPack && PackBlock(mod, health) is { } blocker)
                fields.Add(blocker);
            else if (health == ModHealth.Ready && !mod.Enabled)
                fields.Add(T("modsStateDisabled", "已禁用"));
            if (dependentCount is int count)
                fields.Add(string.Format(CultureInfo.CurrentCulture, T("modsUsedByCountFormat", "{0} 个 Mod 依赖"), count));
            if (!isPack && mod.Files.Any(f => !f.Contains('/') && mod.ProxyFiles.Contains(f, StringComparer.OrdinalIgnoreCase)))
                fields.Add(T("modsProxyTag", "代理模式"));
            if (fields.Count > 0)
                meta.Inlines.Add(new Run { Text = " · " + string.Join(" · ", fields),
                    Foreground = health == ModHealth.Ready ? _mutedBrush : _accentBrush });
        }
        var description = new TextBlock
        {
            FontSize = 12.5, Foreground = _mutedBrush, MaxLines = 2,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var artwork = new Border { VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Spacing = 2, Children = { isPack ? PackHeading(nameText) : nameText, meta, description } };
        WorkshopItem? displayed = null;
        void RefreshPreview()
        {
            var item = mod.SourceType == "workshop"
                ? _catalog.GetValueOrDefault(mod.Id) ?? _displayCatalog?.GetValueOrDefault(mod.Id)
                : null;
            description.Text = item?.LocalizedDescription(_language) ?? "";
            description.Visibility = string.IsNullOrWhiteSpace(description.Text) ? Visibility.Collapsed : Visibility.Visible;
            if (displayed?.PreviewImage == item?.PreviewImage && displayed?.Version == item?.Version) return;
            displayed = item;
            artwork.Child = null;
            if (item?.PreviewImage is null || CompanionWorkshop is not { } workshop) return;
            var cover = workshop.CreatePreview(item, ModsScrollViewer);
            cover.Width = 144;
            cover.Height = 81;
            cover.Margin = new Thickness(0, 0, 12, 0);
            LauncherCornerStyle.Sweep(cover, _rounded);
            artwork.Child = cover;
        }
        string source = isLocal ? T("modsSourceLocal", "本地导入") : T("modsSourceWorkshop", "创意工坊");
        string files = string.Format(CultureInfo.CurrentCulture, T("modsFileCountFormat", "{0} 个文件"), mod.Files.Count);
        ToolTipService.SetToolTip(head, $"{source} · {files}\n{mod.InstalledPath}");

        var actions = BuildModActions(safeKey, mod, health, out var updateButton, out var more);
        Action refreshAction = isPack
            ? () => RefreshPackButton(mod, updateButton)
            : BindUpdateProgress(mod, safeKey, head, updateButton);
        var toggle = new ToggleSwitch
        {
            IsEnabled = health == ModHealth.Ready && (!isPack || PackFolder(mod) is not null),
            IsOn = mod.Enabled && health == ModHealth.Ready,
            MinWidth = 0, OnContent = string.Empty, OffContent = string.Empty, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(toggle, $"ModToggle_{safeKey}");
        toggle.Toggled += async (_, _) =>
        {
            if (!toggle.IsEnabled) return;
            bool desired = toggle.IsOn;
            toggle.IsEnabled = false;
            try
            {
                bool changed = false;
                await RunModActionAsync("toggle", async () => changed = await ChangeTrackedModAsync(mod, desired));
                if (!changed)
                {
                    toggle.IsOn = !desired;
                    SoundRequested?.Invoke(this, "back");
                    return;
                }
                SoundRequested?.Invoke(this, "toggle");
                nameText.Foreground = desired ? _textBrush : _mutedBrush;
                RefreshMetadata();
                if (isPack) refreshAction();
                OnModToggled();
                ModsChanged?.Invoke(this, EventArgs.Empty);
            }
            finally { toggle.IsEnabled = true; }
        };
        _dynamicToggles.Add(toggle);
        var refreshCompanions = BindCompanionHints(mod, safeKey, head);
        var pick = batch.Add(mod, ModTitle(mod), "ModSelect_" + safeKey);
        void RefreshTitle()
        {
            string title = ModTitle(mod);
            nameText.Text = title;
            RefreshMetadata();
            RefreshPreview();
            AutomationProperties.SetName(pick, title);
            AutomationProperties.SetName(toggle, $"{title} ({mod.TargetRepo} {mod.TargetVersion})");
            AutomationProperties.SetName(more, $"{title} · {T("more", "更多")}");
            refreshCompanions();
            refreshAction();
        }
        RefreshTitle();
        _refreshModTitles += RefreshTitle;
        var card = new Border
        {
            Background = _cardBrush, BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 7, 9, 7),
            Child = CompactRow(head, actions, pick, toggle, artwork),
        };
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }

    private void RenderLocalFiles() => _ = RenderLocalFilesAsync(++_filesGeneration);

    private async Task RenderLocalFilesAsync(int generation)
    {
        bool Current() => generation == _filesGeneration && IsLoaded && Visibility == Visibility.Visible;
        // 本地条目的按钮每重建一次就换一批：先把旧按钮从焦点链里摘掉，再清列表，
        // 否则切换目标文件夹后 _localModButtons 会一直涨，Tab 顺序也会指到已移除的控件。
        foreach (var button in _localModButtons)
            FocusButtonRemoved?.Invoke(button);
        _localModButtons.Clear();
        _localModToggles.Clear();
        LocalFilesExpander.Visibility = Visibility.Collapsed;
        LocalFilesHost.Children.Clear();
        // 先藏起整组开关：没有可切换的 .dll 时它不该占位，等拿到条目再决定显示哪种动作。
        _localBatchEnable = null;
        LocalFilesBatchButton.Visibility = Visibility.Collapsed;
        var folder = SelectedFolder();
        if (folder is null)
        {
            ShowInventoryState();
            return;
        }

        ToolTipService.SetToolTip(FolderComboBox, folder.Path);
        try
        {
            var roots = _folders.Where(f => f.Path.Length != 0 && (_showAllBuilds || f == folder))
                .Select(f => (f.Path, f.Build)).ToArray();
            var inventory = _trackedFilesInventory;
            var entries = await Task.Run(() => LauncherLocalMods.DiscoverInstalled(roots, inventory, includeArchives: true)
                .Select(f => (Root: Path.GetDirectoryName(f.Path)!, f.Path)).ToList());
            if (!Current()) return;
            if (entries.Count == 0) return;
            LocalFilesSectionTitle.Text = string.Format(T("modsLooseCount", "本地文件（{0}）"), entries.Count);
            LocalFilesExpander.Visibility = Visibility.Visible;
            UpdateLocalBatchButton(entries.Select(entry => entry.Path).ToList());

            foreach (var entry in entries)
                LocalFilesHost.Children.Add(BuildLocalFileRow(entry.Root, entry.Path));

            LocalFilesHost.Children.Add(new TextBlock
            {
                Text = T("modsLocalHiddenHint", "仅显示 .dll / .asi（含 .disabled）与 .zip；.ini、日志与文件夹等已隐藏。"),
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            LocalFilesExpander.Visibility = Visibility.Visible;
            LocalFilesHost.Children.Add(new TextBlock
            {
                Text = ex.Message,
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        finally
        {
            if (Current()) ShowInventoryState();
        }
    }

    private static string NormalizeTogglePath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
        }
        return full.EndsWith(LauncherLocalMods.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? full[..^LauncherLocalMods.DisabledSuffix.Length]
            : full;
    }


    private List<(string Root, string Path)> LocalEntries() =>
        LauncherLocalMods.DiscoverInstalled(_folders.Where(f => f.Path.Length != 0 && (_showAllBuilds || f == SelectedFolder()))
            .Select(f => (f.Path, f.Build)), _trackedFilesInventory, includeArchives: true)
            .Select(f => (Path.GetDirectoryName(f.Path)!, f.Path)).ToList();

    /// <summary>
    /// 整组开关的文案：还有启用的 .dll 就是「全部禁用」，只剩禁用项时变成「全部启用」，
    /// 没有可切换的 .dll 时整个按钮藏起来。
    /// </summary>
    private void UpdateLocalBatchButton(IReadOnlyList<string> entries)
    {
        string? selected = SelectedFolder()?.Path;
        if (string.IsNullOrEmpty(selected))
        {
            LocalFilesBatchButton.Visibility = Visibility.Collapsed;
            _localBatchEnable = null;
            return;
        }
        int enabledDlls = 0, disabledDlls = 0;
        foreach (string entry in entries)
        {
            if (Directory.Exists(entry) || !LauncherWorkshopRegistry.SameNormalizedPath(Path.GetDirectoryName(entry), selected))
                continue;
            string name = Path.GetFileName(entry);
            if (LauncherLocalMods.IsDisabledName(name))
            {
                string baseName = name[..^LauncherLocalMods.DisabledSuffix.Length];
                if (baseName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || baseName.EndsWith(".asi", StringComparison.OrdinalIgnoreCase))
                    disabledDlls++;
            }
            else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                     || name.EndsWith(".asi", StringComparison.OrdinalIgnoreCase))
            {
                enabledDlls++;
            }
        }

        _localBatchEnable = enabledDlls > 0 ? false : disabledDlls > 0 ? true : null;
        if (_localBatchEnable is not { } enable)
        {
            LocalFilesBatchButton.Visibility = Visibility.Collapsed;
            return;
        }

        string label = enable ? T("modsLocalEnableAll", "全部启用") : T("modsLocalDisableAll", "全部禁用");
        LocalFilesBatchButton.Content = label;
        LocalFilesBatchButton.Visibility = Visibility.Visible;
        AutomationProperties.SetName(LocalFilesBatchButton, label);
    }

    private async void LocalFilesBatchButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectedFolder();
        if (folder is null || _localBatchEnable is not { } enable)
            return;
        SoundRequested?.Invoke(this, "selected");
        LocalFilesBatchButton.IsEnabled = false;
        try
        {
            // The file operation excludes every ledger-owned file, including disabled files.
            var folderResult = await Task.Run(() =>
                LauncherLocalMods.SetAllEnabled(folder.Path, enable, _language)).ConfigureAwait(true);
            bool ok = folderResult.Ok;
            StatusText.Text = folderResult.Message;
            SoundRequested?.Invoke(this, ok ? "toggle" : "back");
            ModsChanged?.Invoke(this, EventArgs.Empty);
            RenderLocalFiles();
        }
        finally
        {
            LocalFilesBatchButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 一行本地 Mod 条目：图标 + 文件名（禁用态灰显并带「已禁用」标签，<c>.zip</c> 带「压缩包」标签）
    /// + 操作按钮。<c>.dll</c> 给「启用/禁用」，所有条目都给「卸载」（删除前会再确认一次）。
    /// </summary>
    private StackPanel BuildLocalFileRow(string modsRoot, string entry)
    {
        string name = Path.GetFileName(entry);
        bool disabled = LauncherLocalMods.IsDisabledName(name);
        bool archive = LauncherLocalMods.IsArchiveFileName(name);
        string safeKey = LauncherPaths.SafeSegment(name);
        string currentPath = entry;

        // 每条记录是一张两段卡片：主行（名称 + 开关 + 展开箭头），展开后才出现红字卸载。
        var row = new StackPanel { Spacing = 5 };
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 收起状态也要能看出动的是哪个文件：上排名称/标签，下排完整路径（过长省略，悬停看全文）。
        var nameLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameLine.Children.Add(new FontIcon
        {
            Glyph = "\uE8A5",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
            Foreground = _mutedBrush,
        });
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 12,
            Foreground = disabled ? _mutedBrush : _textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameLine.Children.Add(nameText);

        // 「已禁用」标签常驻在行里，只切可见性：开关拨动时标签跟着淡入淡出，不必重建整行。
        var disabledTag = new Border
        {
            Background = _accentSoftBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = disabled ? Visibility.Visible : Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = T("modsLocalDisabledTag", "已禁用"),
                FontSize = 10.5,
                Foreground = _onAccentSoftBrush,
            },
        };
        if (archive)
        {
            nameLine.Children.Add(new Border
            {
                Background = _accentSoftBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = T("modsLocalArchiveTag", "压缩包"),
                    FontSize = 10.5,
                    Foreground = _onAccentSoftBrush,
                },
            });
        }
        else
        {
            nameLine.Children.Add(disabledTag);
        }
        var label = new StackPanel { Spacing = 2 };
        label.Children.Add(nameLine);
        var pathText = new TextBlock
        {
            Text = entry,
            FontSize = 11,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(20, 0, 0, 0),
        };
        ToolTipService.SetToolTip(pathText, entry);
        label.Children.Add(pathText);
        header.Children.Add(label);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (LauncherLocalMods.CanToggle(entry))
        {
            string basePath = NormalizeTogglePath(entry);
            actions.Children.Add(CreateFileToggle(entry, $"ModsLocalToggle_{safeKey}", enabled =>
            {
                currentPath = enabled ? basePath : basePath + LauncherLocalMods.DisabledSuffix;
                nameText.Text = Path.GetFileName(currentPath);
                pathText.Text = currentPath;
                ToolTipService.SetToolTip(pathText, currentPath);
                nameText.Foreground = enabled ? _textBrush : _mutedBrush;
                disabledTag.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            }));
        }

        // 展开后先显示一个红字「垃圾桶 + 卸载」；第一次点它先抖一下，再换成带文案与
        // 「取消」的小信息框，框里的垃圾桶才是真正的执行按钮。
        var expandedActions = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
            Opacity = 1,
        };
        var expandedMotion = new TranslateTransform();
        expandedActions.RenderTransform = expandedMotion;
        Storyboard? expansionStoryboard = null;

        var dangerBrush = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out object? danger)
                          && danger is Brush dangerColor
            ? dangerColor
            : new SolidColorBrush(Color.FromArgb(255, 235, 75, 96));

        var trashButton = CreateTrashButton(dangerBrush, T("workshopUninstall", "卸载"), $"ModsLocalUninstall_{safeKey}");
        var confirmTrash = CreateTrashButton(dangerBrush, T("workshopUninstall", "卸载"), $"ModsLocalConfirmUninstall_{safeKey}");

        var trashTransform = new CompositeTransform();
        trashButton.RenderTransformOrigin = new Point(0.5, 0.5);
        trashButton.RenderTransform = trashTransform;
        trashButton.PointerEntered += (_, _) => ScaleIcon(trashTransform, 1.12);
        trashButton.PointerExited += (_, _) => ScaleIcon(trashTransform, 1.0);

        var confirmTransform = new CompositeTransform();
        confirmTrash.RenderTransformOrigin = new Point(0.5, 0.5);
        confirmTrash.RenderTransform = confirmTransform;
        confirmTrash.PointerEntered += (_, _) => ScaleIcon(confirmTransform, 1.12);
        confirmTrash.PointerExited += (_, _) => ScaleIcon(confirmTransform, 1.0);

        var cancelButton = CreateActionButton(T("cancel", "取消"), $"ModsLocalCancel_{safeKey}", local: true);
        cancelButton.MinHeight = 26;
        LauncherFocusFrost.SetContentPadding(cancelButton, new Thickness(8, 2, 8, 2));

        var confirmBox = new Border
        {
            Background = _cardBrush,
            BorderBrush = dangerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
        };
        var confirmBody = new StackPanel { Spacing = 7 };
        confirmBody.Children.Add(new TextBlock
        {
            Text = T("modsLocalConfirmUninstall", "真的要卸载这个 mod 吗？"),
            FontSize = 11.5,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        var confirmActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        confirmActions.Children.Add(confirmTrash);
        confirmActions.Children.Add(cancelButton);
        confirmBody.Children.Add(confirmActions);
        confirmBox.Child = confirmBody;

        expandedActions.Children.Add(trashButton);
        expandedActions.Children.Add(confirmBox);

        bool armed = false;
        bool busy = false;
        void SetConfirmVisible(bool visible)
        {
            armed = visible;
            trashButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            confirmBox.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        cancelButton.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "back");
            SetConfirmVisible(false);
        };
        trashButton.Click += (_, _) =>
        {
            if (busy)
                return;
            busy = true;
            trashButton.IsEnabled = false;
            SoundRequested?.Invoke(this, "selected");
            ShakeTrash(trashTransform, () =>
            {
                busy = false;
                trashButton.IsEnabled = true;
                SetConfirmVisible(true);
            });
        };
        confirmTrash.Click += (_, _) =>
        {
            if (busy)
                return;
            busy = true;
            confirmTrash.IsEnabled = false;
            SoundRequested?.Invoke(this, "selected");
            ShakeTrash(confirmTransform, () =>
            {
                busy = false;
                confirmTrash.IsEnabled = true;
                SetConfirmVisible(false);
                _ = UninstallLocalModAsync(modsRoot, currentPath, Path.GetFileName(currentPath), confirm: false);
            });
        };

        bool expanded = false;
        var expandIcon = new FontIcon
        {
            Glyph = "\uE70D", // ChevronDown
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11,
            Foreground = _textBrush,
        };
        var expandButton = new Button
        {
            Content = expandIcon,
            Style = Resources["ModsIconButtonStyle"] as Style,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(expandButton, $"ModsLocalExpand_{safeKey}");
        AutomationProperties.SetName(expandButton, T("modsLocalExpandActions", "展开 Mod 操作"));
        // 悬停：放大一点 + 变成主题色，让这个箭头看起来「可以点」。
        expandButton.PointerEntered += (_, _) =>
        {
            AnimateIconScale(expandIcon, 1.25f);
            expandIcon.Foreground = _accentBrush;
        };
        expandButton.PointerExited += (_, _) =>
        {
            AnimateIconScale(expandIcon, 1.0f);
            expandIcon.Foreground = _textBrush;
        };
        expandButton.Click += (_, _) =>
        {
            expanded = !expanded;
            expansionStoryboard?.Stop();
            expansionStoryboard = AnimateExpandedContent(expandedActions, expandedMotion, expanded);
            // 用旋转代替换字形：展开转 180°，收起转回 0°，箭头本身就有动画。
            AnimateIconRotation(expandIcon, expanded ? 180f : 0f);
            AutomationProperties.SetName(expandButton,
                T(expanded ? "modsLocalCollapseActions" : "modsLocalExpandActions",
                    expanded ? "收起 Mod 操作" : "展开 Mod 操作"));
            if (!expanded)
                SetConfirmVisible(false);
            SoundRequested?.Invoke(this, "select");
        };
        ApplyControlCorners(expandButton);
        _localModButtons.Add(expandButton);
        FocusButtonCreated?.Invoke(expandButton);
        actions.Children.Add(expandButton);



        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        row.Children.Add(header);
        row.Children.Add(expandedActions);
        return row;
    }

    private ToggleSwitch CreateFileToggle(string entry, string id, Action<bool> render)
    {
        string path = NormalizeTogglePath(entry);
        string root = Path.GetDirectoryName(path)!;
        var toggle = new ToggleSwitch
        {
            IsOn = !LauncherLocalMods.IsDisabledName(entry), MinWidth = 0, OnContent = "", OffContent = "",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, Path.GetFileName(path));
        bool syncing = false;
        void Apply(bool enabled)
        {
            syncing = true;
            try { toggle.IsOn = enabled; render(enabled); }
            finally { syncing = false; }
        }
        _localModToggles.Add(toggle);
        toggle.Toggled += async (_, _) =>
        {
            if (syncing || !toggle.IsEnabled) return;
            bool desired = toggle.IsOn;
            string current = desired ? path + LauncherLocalMods.DisabledSuffix : path;
            toggle.IsEnabled = false;
            try
            {
                var result = await Task.Run(() => LauncherLocalMods.SetEnabled(root, current, desired, _language));
                StatusText.Text = result.Message;
                SoundRequested?.Invoke(this, result.Ok ? "toggle" : "back");
                if (!result.Ok) { Apply(!desired); return; }
                Apply(desired);
                UpdateLocalBatchButton(LocalEntries().Select(e => e.Path).ToArray());
            }
            finally { toggle.IsEnabled = true; }
        };
        return toggle;
    }

    private async Task UninstallLocalModAsync(string modsRoot, string entry, string name, bool confirm = true)
    {
        if (confirm && !await ConfirmLocalModUninstallAsync(entry, name).ConfigureAwait(true))
            return;
        var res = await Task.Run(() => LauncherLocalMods.Remove(modsRoot, entry, _language)).ConfigureAwait(true);
        StatusText.Text = res.Message;
        if (!res.Ok)
        {
            SoundRequested?.Invoke(this, "back");
            return;
        }
        SoundRequested?.Invoke(this, "selected");
        RenderLocalFiles();
    }

    /// <summary>删除是不可撤销的：确认框默认落在「取消」上，避免回车误删。</summary>
    private async Task<bool> ConfirmLocalModUninstallAsync(string entry, string name)
    {
        if (XamlRoot is not { } root)
            return false;
        var theme = DialogTheme;
        string body = string.Format(CultureInfo.CurrentCulture,
            T("modsLocalUninstallBody", "将从 mods 文件夹删除「{0}」：\n{1}\n\n删除后无法恢复。"), name, entry);
        var dialog = LauncherDialog.Create(root, theme, T("modsLocalUninstallTitle", "卸载本地 Mod"),
            LauncherDialog.Text(body, theme),
            primaryButtonText: T("modsLocalUninstallConfirm", "删除"),
            closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModsLocalUninstallDialog");
        ContentDialogResult result;
        try
        {
            result = await LauncherDialog.ShowSerializedAsync(dialog, "mods").ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
        bool confirmed = result == ContentDialogResult.Primary;
        SoundRequested?.Invoke(this, confirmed ? "selected" : "back");
        return confirmed;
    }

    private Button CreateActionButton(string label, string automationId, bool local = false, Thickness? padding = null, bool accent = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = Resources[accent ? "ModsAccentButtonStyle" : "ModsSecondaryButtonStyle"] as Style,
            MinHeight = 28,
            // FocusButtonCreated moves the padding inside the focus overlay. Set it before registration.
            Padding = padding ?? new Thickness(10, 3, 10, 3),
            FontSize = 12,
        };
        ApplyControlCorners(btn);
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, label);
        if (local)
            _localModButtons.Add(btn);
        else
            _dynamicButtons.Add(btn);
        FocusButtonCreated?.Invoke(btn);
        return btn;
    }

    /// <summary>红字「垃圾桶 + 卸载」按钮：展开区与确认框共用。</summary>
    private Button CreateTrashButton(Brush dangerBrush, string label, string automationId)
    {
        var button = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = "\uE74D", // Delete
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 13,
                        Foreground = dangerBrush,
                    },
                    new TextBlock
                    {
                        Text = label,
                        FontSize = 11.5,
                        Foreground = dangerBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            Foreground = dangerBrush,
            BorderBrush = dangerBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, label);
        ApplyControlCorners(button);
        _localModButtons.Add(button);
        FocusButtonCreated?.Invoke(button);
        return button;
    }

    /// <summary>垃圾桶悬停/离开时的小幅缩放：提示这一下是「删除」。</summary>
    private static void ScaleIcon(CompositeTransform transform, double scale)
    {
        var storyboard = new Storyboard();
        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            var animation = new DoubleAnimation
            {
                To = scale,
                Duration = TimeSpan.FromMilliseconds(120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        storyboard.Begin();
    }

    /// <summary>
    /// 箭头旋转走合成器（Composition）而不是 UI 线程 Storyboard。
    /// 注意属性名是 <c>RotationAngleInDegrees</c>；写成 <c>RotationInDegrees</c> 会抛
    /// ArgumentException（The specified property was not found or cannot be animated），
    /// 事件处理器里没人接就直接崩进程，所以这里再兜一层。
    /// </summary>
    private static void AnimateIconRotation(FrameworkElement element, float degrees)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2f, (float)element.ActualHeight / 2f, 0f);
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(300);
            animation.InsertKeyFrame(1f, degrees,
                compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f)));
            visual.StartAnimation("RotationAngleInDegrees", animation);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            try
            {
                ElementCompositionPreview.GetElementVisual(element).RotationAngleInDegrees = degrees;
            }
            catch
            {
                // 兜底也失败就保持原状，至少不能让一个装饰动画带崩启动器。
            }
        }
    }

    /// <summary>悬停缩放同样走合成器，跟旋转共用 CenterPoint。</summary>
    private static void AnimateIconScale(FrameworkElement element, float scale)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2f, (float)element.ActualHeight / 2f, 0f);
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(140);
            animation.InsertKeyFrame(1f, new Vector3(scale, scale, 1f),
                compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f)));
            visual.StartAnimation("Scale", animation);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            // 合成器不可用时忽略悬停缩放，功能不受影响。
        }
    }

    /// <summary>
    /// 展开内容淡入 + 轻微下滑；收起时先淡出再隐藏，避免布局突然跳变。
    /// 返回的 Storyboard 交给调用方保存，快速连点时先 Stop 掉上一段。
    /// </summary>
    private static Storyboard AnimateExpandedContent(UIElement element, TranslateTransform motion, bool show)
    {
        var storyboard = new Storyboard();
        if (show)
        {
            element.Visibility = Visibility.Visible;
            element.Opacity = 0;
            motion.Y = -6;
        }

        var opacity = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 200 : 140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, element);
        Storyboard.SetTargetProperty(opacity, "Opacity");

        var slide = new DoubleAnimation
        {
            From = show ? -6 : 0,
            To = show ? 0 : -6,
            Duration = TimeSpan.FromMilliseconds(show ? 220 : 140),
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, motion);
        Storyboard.SetTargetProperty(slide, "Y");

        storyboard.Children.Add(opacity);
        storyboard.Children.Add(slide);
        if (!show)
            storyboard.Completed += (_, _) => element.Visibility = Visibility.Collapsed;
        storyboard.Begin();
        return storyboard;
    }

    /// <summary>点击垃圾桶先进这段摇晃，动画结束再弹确认条 / 执行卸载。</summary>
    private static void ShakeTrash(CompositeTransform transform, Action completed)
    {
        var storyboard = new Storyboard();
        var shake = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(360),
        };
        (double Angle, int Milliseconds)[] frames = [(-9, 0), (9, 70), (-6, 140), (4, 210), (0, 300)];
        foreach (var (angle, milliseconds) in frames)
        {
            shake.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
                Value = angle,
            });
        }
        Storyboard.SetTarget(shake, transform);
        Storyboard.SetTargetProperty(shake, "Rotation");
        storyboard.Children.Add(shake);
        storyboard.Completed += (_, _) => completed();
        storyboard.Begin();
    }

    private bool _importingLocal;

    private async void ImportLocalButton_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocal) return;
        _importingLocal = true;
        SoundRequested?.Invoke(this, "selected");
        try
        {
            await ImportLocalModAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally { _importingLocal = false; }
    }

    private async Task ImportLocalModAsync()
    {
        if (XamlRoot is not { } root) return;
        int lifetime = _configLifetime;
        string customPath = _access.Current.Ui.CustomRepositoryExecutable;
        bool Current() => lifetime == _configLifetime && IsLoaded && XamlRoot == root && IsModsPageActive &&
            customPath == _access.Current.Ui.CustomRepositoryExecutable;

        IntPtr hwnd = App.MainWindowHandle();
        string? filePath = LauncherPluginFileDialog.Show(
            hwnd,
            PluginPathKind.File,
            T("modsImportDialogTitle", "选择本地 Mod 文件（.zip / .dll）"),
            string.Empty,
            ["*.zip;*.dll", "*.zip", "*.dll"]);
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var (deployedBuilds, layout) = await Task.Run(() => (LauncherWorkshopStore.LoadManualModTargets(),
            LauncherWorkshopStore.LocalImportLayout(filePath)));
        if (!Current()) return;
        var theme = DialogTheme;
        string fileName = Path.GetFileName(filePath);

        var picker = await WorkshopModDialogs.ShowRepoPickerDialogAsync(_updateTracker,
            root,
            theme,
            string.Format(CultureInfo.CurrentCulture, T("modsImportTargetTitle", "导入本地 Mod · {0}"), fileName),
            deployedBuilds.Any(b => b.IsCustom)
                ? WorkshopModDialogs.CustomPickerIntro(_language)
                : T("modsImportTargetIntro", "选择要导入到的已部署仓库（导入后支持分仓库开关、卸载与仓库升级自动迁移）："),
            deployedBuilds,
            recommendedRepos: [],
            existingRecords: [],
            targetVersion: null,
            installLayout: layout,
            backupNoticeText: null,
            T,
            _language,
            s => SoundRequested?.Invoke(this, s), canShow: Current,
            customSelected: _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id).ConfigureAwait(true);

        if (!Current()) return;
        if (picker.GoToRepoPicker)
        {
            OpenRepositoryPickerRequested?.Invoke(null);
            return;
        }
        if (!picker.Confirmed || picker.InstallTargets.Count == 0)
            return;

        ImportLocalButton.IsEnabled = false;
        StatusText.Text = string.Format(CultureInfo.CurrentCulture,
            T("modsImportingLocal", "正在导入「{0}」…"), fileName);
        try
        {
            var targets = picker.InstallTargets;
            string language = _language;
            var result = await Task.Run(() => LauncherWorkshopStore.ImportLocalModToReposAsync(
                filePath,
                targets,
                language: language)).ConfigureAwait(true);
            StatusText.Text = result.Summary;
            if (result.InstalledCount > 0)
            {
                ModsChanged?.Invoke(this, EventArgs.Empty);
                Refresh();
            }
        }
        finally
        {
            ImportLocalButton.IsEnabled = true;
        }
    }

    internal int ScopeGeneration { get; private set; }

    private void FolderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombo)
            return;
        ScopeGeneration++;
        _userSelectedScope = true;
        SoundRequested?.Invoke(this, "select");
        StatusText.Text = "";
        RenderScope();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        var folder = SelectedFolder();
        if (folder is null || folder.Path.Length == 0)
            return;
        try
        {
            LauncherPaths.EnsureDir(folder.Path);
            LauncherPaths.RevealInExplorer(folder.Path);
            RenderLocalFiles();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        Refresh();
    }

    private void OpenWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        OpenWorkshopRequested?.Invoke(this, EventArgs.Empty);
    }

    private sealed record ModFolderOption(string Label, string Path, InstalledBuild? Build = null);
}
