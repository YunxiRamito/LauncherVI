using System.Globalization;
using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LauncherVI;

public sealed partial class RepositoryManagePane : UserControl
{
    private Engine.LauncherPortOperation _deployment = null!;
    private Engine.LauncherUpdateCoordinator _transfers = null!;
    private RepositoryAccess _repos = null!;
    private WindowSettings _access = null!;
    internal void AttachServices(Engine.LauncherPortOperation deployment, Engine.LauncherUpdateCoordinator transfers, RepositoryAccess repos, WindowSettings access,
        LauncherJobManager jobs, LaunchExtraChoices choices)
    {
        _deployment = deployment;
        _transfers = transfers;
        _repos = repos;
        _access = access;
        _jobs = jobs;
        _choices = choices;
    }

    /// <summary>一个已装小版本（同一版本名下的多个构建合在一起）。</summary>
    private sealed class LocalVersion
    {
        internal string Repo { get; init; } = string.Empty;
        internal string Version { get; init; } = string.Empty;
        internal string DisplayLabel { get; set; } = string.Empty;
        internal string BuiltAt { get; set; } = string.Empty;
        internal string Title { get; set; } = string.Empty;
        internal string Directory { get; set; } = string.Empty;
        internal string InstalledAt { get; set; } = string.Empty;
        internal long SizeBytes { get; set; }
        internal long ShaderBytes { get; set; }
        internal List<string> Builds { get; } = [];

        /// <summary>这个版本在磁盘上的所有目录（多构建时 NVIDIA / AMD 各一个子目录）。</summary>
        internal List<string> Directories { get; } = [];

        /// <summary>按版本隔离（perPort）模式下，属于这个版本专属的着色器缓存目录。</summary>
        internal List<string> ShaderDirectories { get; } = [];

        internal bool Current { get; set; }
        internal bool FolderExists { get; set; } = true;
        internal bool FolderMissing => Directory.Length == 0 || !FolderExists;
    }

    /// <summary>一个本地仓库：登记过的端口 + 磁盘上还留着的构建。</summary>
    private sealed class LocalRepository
    {
        internal string Repo { get; init; } = string.Empty;
        internal string Title { get; set; } = string.Empty;
        internal string Description { get; set; } = string.Empty;
        internal string IconPath { get; set; } = string.Empty;
        internal string Brands { get; set; } = string.Empty;
        internal string CurrentVersion { get; set; } = string.Empty;
        internal string LatestVersion { get; set; } = string.Empty;
        internal string InstalledAt { get; set; } = string.Empty;
        internal string PrimaryDirectory { get; set; } = string.Empty;
        internal long InstallBytes { get; set; }
        internal long ShaderBytes { get; set; }
        internal bool UsingSharedShaderFallback { get; set; }
        internal List<InstalledBuild> Targets { get; } = [];
        internal List<LocalVersion> Versions { get; } = [];

        /// <summary>整仓卸载时可删除的仓库级 + 各版本专属着色器缓存目录（不含跨仓库共享根）。</summary>
        internal List<string> ShaderDirectories { get; } = [];

        /// <summary>仅仓库级着色器目录（不含单版本子目录），供整仓清理规划使用。</summary>
        internal List<string> RepoLevelShaderDirectories { get; } = [];

        internal bool PrimaryFolderExists { get; set; } = true;
        internal bool FolderMissing => PrimaryDirectory.Length == 0 || !PrimaryFolderExists;
        internal bool HasUpdate => LauncherUpdates.IsCatalogVersionNewer(CurrentVersion, LatestVersion);
    }

    private sealed class DiskScanInput
    {
        internal string Repo { get; init; } = string.Empty;
        internal string PrimaryDirectory { get; init; } = string.Empty;
        internal string SharedShaderDirectory { get; init; } = string.Empty;
        internal List<string> RepoLevelCandidateShaders { get; } = [];
        internal List<(string Version, List<string> Directories, List<string> CandidateShaders)> Versions { get; } = [];
    }

    private sealed class DiskScanResult
    {
        internal string Repo { get; init; } = string.Empty;
        internal bool PrimaryFolderExists { get; init; }
        internal long InstallBytes { get; init; }
        internal long ShaderBytes { get; init; }
        internal bool UsingSharedShaderFallback { get; init; }
        internal List<string> ShaderDirectories { get; } = [];
        internal List<string> RepoLevelShaderDirectories { get; } = [];
        internal Dictionary<string, (long SizeBytes, long ShaderBytes, bool FolderExists, List<string> ShaderDirectories)> Versions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly List<RepoManageListItem> _items = [];
    private readonly List<LocalRepository> _repositories = [];
    private readonly List<Button> _versionActionButtons = [];
    private Func<string, string> _loc = key => key;
    private LauncherText? _launcherText;
    private RepositoryCatalog? _catalog;
    private Storyboard? _entranceStoryboard;
    private Brush _cardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _lineBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _textBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private Brush _accentBrush = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
    private Brush _accentSoftBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _rowNormalBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _rowHoverBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _rowSelectedBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _rowNormalBorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _rowSelectedBorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private string _focusRepo = string.Empty;
    private bool _rounded = true;
    private bool _building;
    private bool _ready;
    private bool _active;
    private CancellationTokenSource? _catalogFetch;
    private bool _busy;
    private CancellationTokenSource? _measurement;
    private CancellationTokenSource? _launchCheck;

    /// <summary>卸载 / 切换版本之后通知设置页：首页按钮与仓库选择要跟着重算。</summary>
    internal event EventHandler? RepositoryStateChanged;

    /// <summary>空状态里的「前往选择仓库」：请外壳收起设置页并打开首页仓库面板。</summary>
    internal event EventHandler? RepositoryPickerRequested;

    /// <summary>健康检查项请求跳转到「目录与存储」页。</summary>
    internal event EventHandler? GameDirectorySettingsRequested;
    internal event EventHandler? LauncherUpdateRequested;

    /// <summary>焦点从右侧详情回到左侧列表（Esc / ←）。播放归设置页，这里只报告手势。</summary>
    internal event EventHandler? BackRequested;

    /// <summary>焦点从左侧仓库列表进入右侧详情操作区（→ / Enter）。播放走设置页的「按下」（selected）。</summary>
    internal event EventHandler? ForwardRequested;

    public RepositoryManagePane()
    {
        InitializeComponent();
        Unloaded += (_, _) => Deactivate();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) Deactivate();
        });
        AddHandler(KeyDownEvent, new KeyEventHandler(Pane_KeyDown), true);
        SizeChanged += (_, _) => UpdateSplitLayout();
        DetailCard.SizeChanged += (_, _) => UpdateDetailResponsiveLayout();
        ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources());
    }

    // ---------------------------------------------------------------- 外壳契约

    internal void ApplyLocalization(LauncherText text)
    {
        bool revisit = _ready;
        _launcherText = text;
        _loc = text.Get;
        _ready = true;

        HeadingText.Text = _loc("repoManageHeading");
        DescriptionText.Text = _loc("repoManageDescription");
        SearchBox.PlaceholderText = _loc("repoManageSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        ImportLocalButtonText.Text = _loc("repoAdoptButtonShort");
        AutomationProperties.SetName(ImportLocalButton, _loc("repoAdoptButton"));
        ToolTipService.SetToolTip(ImportLocalButton, _loc("repoAdoptButton"));
        RefreshButtonText.Text = _loc("repoManageRefreshShort");
        AutomationProperties.SetName(RefreshButton, _loc("repoManageRefresh"));
        ToolTipService.SetToolTip(RefreshButton, _loc("repoManageRefresh"));
        ListHeadingText.Text = _loc("repoManageListHeading");
        ChooseRepositoryButton.Content = _loc("repoManageChooseRepository");
        AutomationProperties.SetName(ChooseRepositoryButton, _loc("repoManageChooseRepository"));
        EmptyImportLocalButton.Content = _loc("repoAdoptButton");
        AutomationProperties.SetName(EmptyImportLocalButton, _loc("repoAdoptButton"));
        EmptyTitle.Text = _loc("repoManageEmptyTitle");
        EmptyBody.Text = _loc("repoManageEmptyBody");
        InstallSizeLabel.Text = _loc("repoManageInstallSize");
        ShaderSizeLabel.Text = _loc("repoManageShaderSize");
        OpenFolderButtonText.Text = _loc("repoManageOpenFolderShort");
        UninstallButtonText.Text = _loc("repoManageUninstallRepo");
        VersionsSectionHeading.Text = _loc("repoManageVersionsHeading");
        AutomationProperties.SetName(OpenFolderButton, _loc("repoManageOpenFolder"));
        ToolTipService.SetToolTip(OpenFolderButton, _loc("repoManageOpenFolder"));
        AutomationProperties.SetName(UninstallButton, _loc("repoManageUninstallRepo"));
        ToolTipService.SetToolTip(UninstallButton, _loc("repoManageUninstallRepo"));
        ApplyHealthLocalization();
        LocalizeConfig();

        // A language change needs fresh titles but not a new disk usage scan.
        if (!_active) return;
        if (revisit)
            Reload(scanDisk: false);
        else
            RebuildRows();
    }

    /// <summary>与「目录」「预编译」页同一套入参：卡片 / 描边 / 正文 / 次要文字 / 强调 / 强调淡底。</summary>
    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;

        PaneAdaptivePalette.ApplyBase(Resources, "Repo", card, line, text, muted, accent, accentSoft);

        Color cardColor = LauncherDialogTheme.ColorOf(card, Color.FromArgb(0xFF, 0x21, 0x1B, 0x27));
        Color lineColor = LauncherDialogTheme.ColorOf(line, Color.FromArgb(0xFF, 0x3E, 0x31, 0x47));
        Color textColor = LauncherDialogTheme.ColorOf(text, Color.FromArgb(0xFF, 0xFB, 0xF2, 0xF7));
        Color mutedColor = LauncherDialogTheme.ColorOf(muted, Color.FromArgb(0xFF, 0xBC, 0xA6, 0xB6));
        Color accentColor = LauncherDialogTheme.ColorOf(accent, Color.FromArgb(0xFF, 0xFF, 0x5C, 0x9D));
        Color surfaceColor = ColorOfResource("RepoSurfaceBrush", cardColor);
        bool isDark = LauncherDialogTheme.Luminance(cardColor) < 0.45;
        bool highContrast = IsHighContrast();

        if (highContrast)
        {
            PaneAdaptivePalette.ApplyExtended(Resources, "Repo",
                (Brush)Resources["RepoSurfaceBrush"],
                (Brush)Resources["RepoOnAccentSoftBrush"],
                highContrast: true);
        }

        Color dangerColor = ResolveDangerColor(isDark, highContrast);
        Color dangerSoft = highContrast ? surfaceColor : LauncherPalette.Mix(surfaceColor, dangerColor, isDark ? 0.16 : 0.10);
        Color dangerHover = highContrast ? LauncherDialogTheme.ColorOf(accentSoft, surfaceColor) : LauncherPalette.Mix(surfaceColor, dangerColor, isDark ? 0.22 : 0.14);
        Color dangerPressed = highContrast ? LauncherDialogTheme.ColorOf(accentSoft, surfaceColor) : LauncherPalette.Mix(surfaceColor, dangerColor, isDark ? 0.32 : 0.22);
        Color dangerBorder = highContrast ? dangerColor : LauncherPalette.Mix(lineColor, dangerColor, isDark ? 0.45 : 0.42);
        Color focusColor = highContrast ? textColor : LauncherPalette.Mix(mutedColor, textColor, 0.35);

        SetResourceColor("RepoDangerBrush", dangerColor);
        SetResourceColor("RepoDangerSoftBrush", dangerSoft);
        SetResourceColor("RepoDangerHoverBrush", dangerHover);
        SetResourceColor("RepoDangerPressedBrush", dangerPressed);
        SetResourceColor("RepoDangerBorderBrush", dangerBorder);
        SetResourceColor("RepoFocusBrush", focusColor);

        _rowNormalBrush = new SolidColorBrush(surfaceColor);
        _rowHoverBrush = new SolidColorBrush(highContrast
            ? LauncherDialogTheme.ColorOf(accentSoft, surfaceColor)
            : LauncherPalette.Mix(surfaceColor, accentColor, isDark ? 0.11 : 0.06));
        _rowSelectedBrush = new SolidColorBrush(highContrast
            ? LauncherDialogTheme.ColorOf(accentSoft, surfaceColor)
            : LauncherPalette.Mix(surfaceColor, accentColor, isDark ? 0.18 : 0.11));
        _rowNormalBorderBrush = new SolidColorBrush(lineColor);
        _rowSelectedBorderBrush = new SolidColorBrush(highContrast
            ? accentColor
            : LauncherPalette.Mix(lineColor, accentColor, 0.55));

        ApplyHealthPalette(isDark, highContrast, surfaceColor);
        RebuildRows();
    }

    /// <summary>跟随启动器的圆角 / 直角设置：卡片、搜索框、按钮、列表行与版本卡一起换。</summary>
    internal void ApplyCornerStyle(bool rounded) => ApplyCornerStyle(rounded, rebuild: true);

    private void ApplyCornerStyle(bool rounded, bool rebuild)
    {
        _rounded = rounded;
        LauncherCornerStyle.Sweep(PaneBody, _rounded);
        SearchBox.CornerRadius = FieldCorner;
        if (rebuild)
            RebuildRows();
    }

    internal void Deactivate()
    {
        if (!_active) return;
        _active = false;
        ResetConfig();
        _measurement?.Cancel();
        _catalogFetch?.Cancel();
        _catalogFetch = null;
        _launchCheck?.Cancel();
        DeactivateHealthCheck();
    }

    /// <summary>页面被切到前台：重新扫一遍本地状态并播进场动画。</summary>

    internal void Activate(bool reduceMotion)
    {
        _catalog = _repos.Current ?? _catalog;
        _active = true;
        _reduceMotion = reduceMotion;
        ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources(), rebuild: false);
        if (_activeTarget != null) return;
        Reload();
        AnimateEntrance(reduceMotion);
        // 站点目录只用来补标题 / 图标 / "有更新"，拿不到照常显示仓库 id；失败下次进页再试一次。
        _ = FetchCatalogAsync();
    }

    /// <summary>后台补完图标之后重建行（设置页的图标回调会调它）。</summary>
    internal void ReloadRows()
    {
        if (_active) Reload(scanDisk: false);
    }

    /// <summary>设置页 Tab 导航用的焦点站顺序（与视觉顺序一致）。</summary>
    internal Control[] FocusStops()
    {
        var stops = new List<Control>();
        void Add(Control control)
        {
            if (control.Visibility == Visibility.Visible && control.IsEnabled)
                stops.Add(control);
        }

        Add(SearchBox);
        Add(ImportLocalButton);
        Add(RefreshButton);
        if (_items.Count > 0 && ListCard.Visibility == Visibility.Visible)
            Add(List);
        Add(ChooseRepositoryButton);
        Add(EmptyImportLocalButton);
        Add(EmptyHealthCheckButton);
        Add(EmptyHealthCheckCancelButton);
        if (DetailCard.Visibility == Visibility.Visible)
        {
            Add(Sections);
            stops.AddRange(DetailFocusStops());
        }
        return stops.ToArray();
    }

    /// <summary>
    /// 设置页先看这里再决定要不要把按键让给分类导航：
    /// 方向键、翻页与 Enter/Space 归本页内部主从区域协调；
    /// Esc / Backspace 仅在焦点位于右侧详情卡且左侧列表可见时由本页吃掉（退回左侧仓库列表），
    /// 回到左侧仓库列表或单仓隐藏列表后再按 Esc / Backspace 交还设置页返回分类导航。
    /// </summary>
    internal bool WantsKey(VirtualKey key) => key switch
    {
        VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right
            or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown
            or VirtualKey.Enter or VirtualKey.Space => true,
        VirtualKey.Back or VirtualKey.Escape => IsFocusInDetail() && ListCard.Visibility == Visibility.Visible,
        _ => false,
    };

    // ---------------------------------------------------------------- 数据

    /// <summary>
    /// 重新读设置与磁盘：先用内存/记录里的体积秒开列表，再把耗时的目录遍历（DirSize）
    /// 放到后台线程异步回填，避免已装项目或着色器缓存很大时把设置页主线程卡死。
    /// </summary>
    private void Reload(bool scanDisk = true)
    {
        if (!_ready)
            return;

        _catalog ??= _repos.Current;
        var previousRepos = _repositories.ToDictionary(entry => entry.Repo, StringComparer.OrdinalIgnoreCase);

        var settings = _access.Current;
        bool perPort = settings.Precompile.CacheMode == "perPort";
        var builds = LauncherInstalledBuilds.Load();
        _repositories.Clear();

        // 本地仓库 = 登记过的端口 ∪ 只下过构建的仓库。后一种是"下载成功但端口没登记"的
        // 真实状态，藏起来只会让用户在磁盘上看到一堆删不掉的东西。
        var keys = new List<string>();
        void Remember(string repo)
        {
            if (repo.Length == 0)
                return;
            if (keys.Any(existing => Same(existing, repo)))
                return;
            keys.Add(repo);
        }

        foreach (string repo in settings.Installed.Keys)
            Remember(repo);
        foreach (var build in builds)
            Remember(build.Repo);

        var scanInputs = new List<DiskScanInput>(keys.Count);
        foreach (string repo in keys)
        {
            previousRepos.TryGetValue(repo, out var previousRepo);
            var record = _catalog?.Find(repo);
            var port = settings.FindInstalled(repo);
            var repository = new LocalRepository
            {
                Repo = repo,
                Title = record?.Title(_launcherText?.Language ?? "zh-CN") ?? repo,
                Description = record?.Description(_launcherText?.Language ?? "zh-CN") ?? string.Empty,
                Brands = record is null
                    ? string.Empty
                    : string.Join(" · ", LauncherRepositoryBrands.FromTags(BrandTagsOf(record))
                        .Select(LauncherRepositoryBrands.LabelOf)),
                CurrentVersion = port?.Version ?? string.Empty,
                LatestVersion = NewestCatalogVersion(record),
                InstalledAt = port?.DeployedAt ?? string.Empty,
            };
            repository.IconPath = LauncherIcons.Resolve(repo, record?.Icon ?? string.Empty);

            foreach (var build in builds.Where(entry => Same(entry.Repo, repo)))
            {
                repository.Targets.Add(build);
                var version = repository.Versions.FirstOrDefault(entry => Same(entry.Version, build.Version));
                if (version is null)
                {
                    string displayLabel = LabelOf(record, build.Version);
                    string builtAt = BuiltAtOf(record, build.Version);
                    version = new LocalVersion
                    {
                        Repo = repo,
                        Version = build.Version,
                        DisplayLabel = displayLabel,
                        BuiltAt = builtAt,
                        Title = DescribeVersion(displayLabel, builtAt),
                    };
                    repository.Versions.Add(version);
                }
                if (!version.Builds.Any(existing => Same(existing, build.BuildId)))
                    version.Builds.Add(build.BuildId);
                version.SizeBytes += build.SizeBytes;
                if (version.Directory.Length == 0)
                    version.Directory = build.Directory;
                if (build.Directory.Length > 0 &&
                    !version.Directories.Any(existing => Same(existing, build.Directory)))
                    version.Directories.Add(build.Directory);
                if (version.InstalledAt.Length == 0)
                    version.InstalledAt = build.InstalledAt;
            }

            // 端口登记了但构建记录已丢（老版本升级、手改过 json）时，也要能看见并卸载。
            if (port is not null && repository.Versions.All(entry => !Same(entry.Version, port.Version)))
            {
                string displayLabel = LabelOf(record, port.Version);
                string builtAt = BuiltAtOf(record, port.Version);
                var orphan = new LocalVersion
                {
                    Repo = repo,
                    Version = port.Version,
                    DisplayLabel = displayLabel,
                    BuiltAt = builtAt,
                    Directory = port.PortDir,
                    SizeBytes = port.SizeBytes,
                    InstalledAt = port.DeployedAt,
                    Title = DescribeVersion(displayLabel, builtAt),
                };
                if (port.PortDir.Length > 0)
                    orphan.Directories.Add(port.PortDir);
                repository.Versions.Add(orphan);
            }

            repository.PrimaryDirectory = repository.Versions
                .Where(version => version.Directory.Length > 0)
                .OrderByDescending(version => Same(version.Version, repository.CurrentVersion))
                .Select(version => version.Directory)
                .FirstOrDefault() ?? port?.PortDir ?? string.Empty;

            var input = new DiskScanInput
            {
                Repo = repo,
                PrimaryDirectory = repository.PrimaryDirectory,
                // 同仓库共用模式下每个仓库也有自己独立的仓库级缓存目录，不再共用全局跨仓根。
                SharedShaderDirectory = string.Empty,
            };
            input.RepoLevelCandidateShaders.AddRange(
                RepoLevelShaderDirectoriesFor(settings, repo)
                    .Where(path => path.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase));

            foreach (var version in repository.Versions)
            {
                version.Current = Same(version.Version, repository.CurrentVersion);
                var prevVersion = previousRepo?.Versions.FirstOrDefault(v => Same(v.Version, version.Version));
                if (prevVersion is not null)
                {
                    version.SizeBytes = prevVersion.SizeBytes;
                    version.ShaderBytes = prevVersion.ShaderBytes;
                    version.FolderExists = prevVersion.FolderExists;
                    version.ShaderDirectories.AddRange(prevVersion.ShaderDirectories);
                }
                var versionCandidates = VersionShaderDirectoriesFor(settings, repo, version.Version)
                    .Where(path => path.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                input.Versions.Add((version.Version, [.. version.Directories], versionCandidates));
            }

            if (previousRepo is not null)
            {
                repository.PrimaryFolderExists = previousRepo.PrimaryFolderExists;
                repository.InstallBytes = previousRepo.InstallBytes;
                repository.ShaderBytes = previousRepo.ShaderBytes;
                repository.UsingSharedShaderFallback = previousRepo.UsingSharedShaderFallback;
                repository.ShaderDirectories.AddRange(previousRepo.ShaderDirectories);
                repository.RepoLevelShaderDirectories.AddRange(previousRepo.RepoLevelShaderDirectories);
            }
            else
            {
                repository.InstallBytes = repository.Versions.Sum(version => version.SizeBytes);
            }

            if (repository.InstalledAt.Length == 0)
                repository.InstalledAt = repository.Versions
                    .Select(version => version.InstalledAt)
                    .FirstOrDefault(value => value.Length > 0) ?? string.Empty;

            _repositories.Add(repository);
            scanInputs.Add(input);
        }

        if (_focusRepo.Length == 0 || _repositories.All(repo => !Same(repo.Repo, _focusRepo)))
            _focusRepo = _repositories.FirstOrDefault()?.Repo ?? string.Empty;

        RebuildRows();

        if (scanDisk)
        {
            _measurement?.Cancel();
            if (_active && scanInputs.Count > 0) _ = MeasureDiskUsageAsync(scanInputs);
        }
    }

    private async Task MeasureDiskUsageAsync(List<DiskScanInput> inputs)
    {
        using var request = _measurement = new CancellationTokenSource();
        var token = request.Token;
        List<DiskScanResult> results;
        try
        {
            results = await Task.Run(() => MeasureDiskUsage(inputs, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        finally
        {
            if (ReferenceEquals(_measurement, request)) _measurement = null;
        }
        if (token.IsCancellationRequested || !_active || !_ready) return;

        ApplyDiskUsage(results);
    }

    private static List<DiskScanResult> MeasureDiskUsage(List<DiskScanInput> inputs, CancellationToken token)
    {
        var sizes = new LauncherRepositoryRemoval.DirectorySizeScan(token);
        var list = new List<DiskScanResult>(inputs.Count);
        foreach (var input in inputs)
        {
            token.ThrowIfCancellationRequested();
            var allShaders = new List<string>();
            var seenShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingRepoShaders = new List<string>();
            var allInstallDirs = new List<string>();
            var versionResults = new Dictionary<string, (long SizeBytes, long ShaderBytes, bool FolderExists, List<string> ShaderDirectories)>(
                StringComparer.OrdinalIgnoreCase);

            bool primaryExists = input.PrimaryDirectory.Length > 0
                                 && System.IO.Directory.Exists(input.PrimaryDirectory);

            foreach (string shader in input.RepoLevelCandidateShaders)
            {
                if (!System.IO.Directory.Exists(shader))
                    continue;
                existingRepoShaders.Add(shader);
                if (seenShaders.Add(shader))
                    allShaders.Add(shader);
            }

            foreach (var (version, directories, candidateShaders) in input.Versions)
            {
                token.ThrowIfCancellationRequested();
                allInstallDirs.AddRange(directories);
                bool folderExists = directories.Any(System.IO.Directory.Exists);
                long sizeBytes = sizes.Sum(directories);
                var existingShaders = new List<string>();
                foreach (string shader in candidateShaders)
                {
                    if (!System.IO.Directory.Exists(shader))
                        continue;
                    existingShaders.Add(shader);
                    if (seenShaders.Add(shader))
                        allShaders.Add(shader);
                }
                long versionShaderBytes = sizes.Sum(existingShaders);
                versionResults[version] = (sizeBytes, versionShaderBytes, folderExists, existingShaders);
            }

            long installBytes = sizes.Sum(allInstallDirs);
            long shaderBytes = sizes.Sum(allShaders);
            bool usingSharedFallback = false;
            if (shaderBytes == 0 && input.SharedShaderDirectory.Length > 0
                && System.IO.Directory.Exists(input.SharedShaderDirectory))
            {
                shaderBytes = sizes.Sum([input.SharedShaderDirectory]);
                usingSharedFallback = shaderBytes > 0;
            }

            var result = new DiskScanResult
            {
                Repo = input.Repo,
                PrimaryFolderExists = primaryExists,
                InstallBytes = installBytes,
                ShaderBytes = shaderBytes,
                UsingSharedShaderFallback = usingSharedFallback,
            };
            result.ShaderDirectories.AddRange(allShaders);
            result.RepoLevelShaderDirectories.AddRange(existingRepoShaders);
            foreach (var pair in versionResults)
                result.Versions[pair.Key] = pair.Value;
            list.Add(result);
        }
        return list;
    }

    private void ApplyDiskUsage(List<DiskScanResult> results)
    {
        foreach (var result in results)
        {
            var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, result.Repo));
            if (repository is null)
                continue;

            repository.PrimaryFolderExists = result.PrimaryFolderExists;
            repository.InstallBytes = result.InstallBytes;
            repository.ShaderBytes = result.ShaderBytes;
            repository.UsingSharedShaderFallback = result.UsingSharedShaderFallback;
            repository.ShaderDirectories.Clear();
            repository.ShaderDirectories.AddRange(result.ShaderDirectories);
            repository.RepoLevelShaderDirectories.Clear();
            repository.RepoLevelShaderDirectories.AddRange(result.RepoLevelShaderDirectories);

            foreach (var version in repository.Versions)
            {
                if (!result.Versions.TryGetValue(version.Version, out var measured))
                    continue;
                version.SizeBytes = measured.SizeBytes;
                version.ShaderBytes = measured.ShaderBytes;
                version.FolderExists = measured.FolderExists;
                version.ShaderDirectories.Clear();
                version.ShaderDirectories.AddRange(measured.ShaderDirectories);
            }
        }

        RebuildRows();
    }

    private void RebuildRows()
    {
        if (!_ready || !_active)
            return;

        string query = SearchBox.Text?.Trim() ?? string.Empty;
        string? previousRepo = (List.SelectedItem as RepoManageListItem)?.Repo ?? (_focusRepo.Length > 0 ? _focusRepo : null);
        _items.Clear();
        _building = true;

        var orderedRepos = _repositories
            .OrderByDescending(repo => repo.Versions.Select(VersionOrder)
                .DefaultIfEmpty((DateTime.MinValue, 0)).Max())
            .ThenByDescending(repo => repo.CurrentVersion.Length > 0)
            .ThenBy(repo => repo.Title, StringComparer.CurrentCultureIgnoreCase);

        foreach (var repository in orderedRepos)
        {
            var item = CreateRepositoryItem(repository);
            if (query.Length == 0 || MatchesSearch(item, query))
                _items.Add(item);
        }

        List.ItemsSource = _items.ToList();
        _building = false;

        ListCountText.Text = _items.Count.ToString(CultureInfo.CurrentCulture);
        bool empty = _items.Count == 0;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ListHeaderBar.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        if (empty)
        {
            bool searching = query.Length > 0;
            EmptyTitle.Text = searching ? _loc("repositoryPickerEmpty") : _loc("repoManageEmptyTitle");
            EmptyBody.Text = searching ? string.Empty : _loc("repoManageEmptyBody");
            EmptyBody.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            ChooseRepositoryButton.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            EmptyImportLocalButton.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            List.SelectedIndex = -1;
            _focusRepo = string.Empty;
        }
        else
        {
            ChooseRepositoryButton.Visibility = Visibility.Collapsed;
            EmptyImportLocalButton.Visibility = Visibility.Collapsed;
            if (previousRepo is not null && TryRestore(previousRepo))
            {
                // 保持原选中仓库
            }
            else
            {
                List.SelectedIndex = 0;
                _focusRepo = _items[0].Repo;
            }
            SyncListSelectionVisuals();
        }

        UpdateSummary();
        RefreshDetail();
    }

    private bool TryRestore(string repo)
    {
        int index = _items.FindIndex(item => Same(item.Repo, repo));
        if (index < 0)
            return false;
        List.SelectedIndex = index;
        _focusRepo = _items[index].Repo;
        return true;
    }

    private void SyncListSelectionVisuals()
    {
        var selected = List.SelectedItem as RepoManageListItem;
        foreach (var item in _items)
            item.IsSelected = ReferenceEquals(item, selected);
    }

    private RepoManageListItem CreateRepositoryItem(LocalRepository repository)
    {
        string status = repository.CurrentVersion.Length == 0
            ? _loc("repoManageStatusUnregistered")
            : repository.FolderMissing
                ? _loc("repoManageStatusMissing")
                : repository.HasUpdate ? _loc("repoManageStatusUpdate") : _loc("repoManageStatusInstalled");

        bool healthy = repository.CurrentVersion.Length > 0 && !repository.FolderMissing;
        bool warning = repository.FolderMissing || repository.HasUpdate;
        string currentLine = string.Format(CultureInfo.CurrentCulture, _loc("repoManageRowCurrentPrefix"),
            VersionLabelOf(repository));
        long totalBytes = repository.InstallBytes + (repository.UsingSharedShaderFallback ? 0 : repository.ShaderBytes);
        string metaLine = string.Format(CultureInfo.CurrentCulture, _loc("repoManageRowMetaFormat"),
            repository.Versions.Count, LauncherPaths.FormatBytes(totalBytes));

        var haystack = new StringBuilder();
        haystack.Append(repository.Title).Append(' ')
            .Append(repository.Repo).Append(' ')
            .Append(repository.Brands).Append(' ')
            .Append(repository.CurrentVersion).Append(' ');
        foreach (var version in repository.Versions)
        {
            haystack.Append(version.Version).Append(' ')
                .Append(version.Title).Append(' ');
            foreach (string buildId in version.Builds)
                haystack.Append(buildId).Append(' ');
        }

        return new RepoManageListItem
        {
            Repo = repository.Repo,
            Title = repository.Title,
            CurrentLine = currentLine,
            MetaLine = metaLine,
            Status = status,
            Brands = repository.Brands,
            SearchHaystack = haystack.ToString(),
            Icon = LoadIcon(repository.IconPath),
            StatusBrush = StatusBrush(healthy, warning),
            StatusBackground = StatusBackground(healthy, warning),
            NormalCardBrush = _rowNormalBrush,
            HoverCardBrush = _rowHoverBrush,
            SelectedCardBrush = _rowSelectedBrush,
            NormalCardBorderBrush = _rowNormalBorderBrush,
            SelectedCardBorderBrush = _rowSelectedBorderBrush,
            CardCornerRadius = RowCorner,
            IconCornerRadius = FrameCorner,
            ChipCornerRadius = ChipCorner,
        };
    }

    private void UpdateSummary()
    {
        long install = _repositories.Sum(repo => repo.InstallBytes);
        long dedicatedShaders = _repositories
            .Where(repo => !repo.UsingSharedShaderFallback)
            .Sum(repo => repo.ShaderBytes);
        int versions = _repositories.Sum(repo => repo.Versions.Count);
        SummaryText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoManageSummary"),
            _repositories.Count, versions,
            LauncherPaths.FormatBytes(install + dedicatedShaders));
    }

    /// <summary>详情卡跟着左侧选中仓库走：仓库头、磁盘占用、着色器选项、已安装版本清单。</summary>
    private void RefreshDetail()
    {
        _launchCheck?.Cancel();
        if (!_active) return;
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        DetailCard.Visibility = repository is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSplitLayout();
        BindTargets(repository);
        if (repository is null)
        {
            VersionsHost.Children.Clear();
            _versionActionButtons.Clear();
            SyncHealthScope(null);
            return;
        }

        var settings = _access.Current;
        bool perPort = settings.Precompile.CacheMode == "perPort";

        // 仓库身份头
        DetailTitle.Text = repository.Title;
        DetailRepoId.Text = repository.Repo;
        var icon = LoadIcon(repository.IconPath);
        DetailIconImage.Source = icon;
        DetailIconImage.Visibility = icon is null ? Visibility.Collapsed : Visibility.Visible;
        DetailIconFallback.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;

        bool healthy = repository.CurrentVersion.Length > 0 && !repository.FolderMissing;
        bool warning = repository.FolderMissing || repository.HasUpdate;
        string statusText = repository.CurrentVersion.Length == 0
            ? _loc("repoManageStatusUnregistered")
            : repository.FolderMissing
                ? _loc("repoManageStatusMissing")
                : repository.HasUpdate ? _loc("repoManageStatusUpdate") : _loc("repoManageStatusInstalled");
        Brush statusBrush = StatusBrush(healthy, warning);
        DetailStatusText.Text = statusText;
        DetailStatusText.Foreground = statusBrush;
        DetailStatusBadge.BorderBrush = statusBrush;
        DetailStatusBadge.Background = StatusBackground(healthy, warning);

        bool hasBrands = repository.Brands.Length > 0;
        DetailBrandsBadge.Visibility = hasBrands ? Visibility.Visible : Visibility.Collapsed;
        DetailBrandsText.Text = repository.Brands;

        // 磁盘与着色器占用
        InstallSizeValue.Text = LauncherPaths.FormatBytes(repository.InstallBytes);
        InstallVersionCountHint.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageVersionsCountBadge"), repository.Versions.Count);

        int shaderLocationCount = CountNonOverlappingDirectories(repository.ShaderDirectories);
        ShaderSizeValue.Text = shaderLocationCount > 0
            ? string.Format(CultureInfo.CurrentCulture, _loc("repoManageShaderSizeFormat"),
                LauncherPaths.FormatBytes(repository.ShaderBytes), shaderLocationCount)
            : LauncherPaths.FormatBytes(repository.ShaderBytes);

        bool hasAnyRemovableShaders = repository.ShaderDirectories.Count > 0
                                      || repository.Versions.Any(v => v.ShaderDirectories.Count > 0);
        ShaderModeHint.Text = perPort
            ? _loc("repoManageShaderModeIsolated")
            : hasAnyRemovableShaders
                ? _loc("repoManageShaderModeShared")
                : _loc("repoManageShaderModeSharedReadonly");

        DetailHint.Text = repository.FolderMissing
            ? _loc("repoManageDetailMissing")
            : _loc("repoManageDetailHint");

        OpenFolderButton.IsEnabled = !_busy && (!repository.FolderMissing || _activeTarget != null);
        UninstallButton.IsEnabled = !_busy && (repository.CurrentVersion.Length > 0 || repository.Versions.Count > 0);

        // 已安装版本清单
        VersionsSectionCount.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageVersionsCountBadge"), repository.Versions.Count);
        RenderVersionCards(repository, perPort);
        SyncHealthScope(repository);
        UpdateDetailResponsiveLayout();
    }

    private void RenderVersionCards(LocalRepository repository, bool perPort)
    {
        VersionsHost.Children.Clear();
        _versionActionButtons.Clear();

        var ordered = repository.Versions
            .Select(v => (Version: v, Snapshot: ToSnapshot(v)))
            .ToList();
        ordered.Sort((left, right) =>
        {
            int byRecency = LauncherRepositoryRemoval.CompareVersionRecency(left.Snapshot, right.Snapshot);
            if (byRecency != 0)
                return byRecency;
            return (right.Version.Current ? 1 : 0) - (left.Version.Current ? 1 : 0);
        });

        var secondaryStyle = (Style)Resources["RepoCompactSecondaryButtonStyle"];
        var accentStyle = (Style)Resources["RepoCompactAccentButtonStyle"];
        var dangerStyle = (Style)Resources["RepoCompactDangerButtonStyle"];
        var surfaceBrush = (Brush)Resources["RepoSurfaceBrush"];
        var lineBrush = (Brush)Resources["RepoLineBrush"];
        var textBrush = (Brush)Resources["RepoTextBrush"];
        var mutedBrush = (Brush)Resources["RepoMutedBrush"];
        var accentBrush = (Brush)Resources["RepoAccentBrush"];

        var settings = _access.Current;
        var port = settings.FindInstalled(repository.Repo);
        var record = (_repos.Current ?? _catalog)?.Find(repository.Repo);
        foreach (var (version, _) in ordered)
        {
            var card = new Border
            {
                Background = surfaceBrush,
                BorderBrush = version.Current ? _rowSelectedBorderBrush : lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };

            var rootGrid = new Grid();
            if (version.Current)
            {
                rootGrid.Children.Add(new Border
                {
                    Width = 3,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = new Thickness(0, 8, 0, 8),
                    CornerRadius = new CornerRadius(1.5),
                    Background = accentBrush,
                    IsHitTestVisible = false,
                });
            }

            var body = new StackPanel
            {
                Spacing = 6,
                Padding = new Thickness(version.Current ? 15 : 13, 11, 13, 11),
            };

            // 标题 + 状态标签
            var titleRow = new Grid { ColumnSpacing = 8 };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = version.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = textBrush,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titleRow.Children.Add(titleText);

            var badgesPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(badgesPanel, 1);

            if (version.Current)
                badgesPanel.Children.Add(CreatePill(_loc("repoManageVersionCurrentBadge"), installed: true, warning: false));
            if (version.FolderMissing)
                badgesPanel.Children.Add(CreatePill(_loc("repoManageStatusMissing"), installed: false, warning: true));

            if (badgesPanel.Children.Count > 0)
                titleRow.Children.Add(badgesPanel);
            body.Children.Add(titleRow);

            // 元信息：原始版本名 / 构建 ID / 安装时间 / 占用体积 / 版本专属缓存体积
            var metaParts = new List<string>();
            if (!Same(version.Title, version.Version))
                metaParts.Add(version.Version);
            if (version.Builds.Count > 0)
                metaParts.Add(string.Join(" · ", version.Builds));
            if (!string.IsNullOrWhiteSpace(version.InstalledAt))
                metaParts.Add(FormatTime(version.InstalledAt));
            metaParts.Add(LauncherPaths.FormatBytes(version.SizeBytes));
            if (perPort && version.ShaderBytes > 0)
            {
                metaParts.Add(string.Format(CultureInfo.CurrentCulture,
                    _loc("repoManageVersionShaderMeta"), LauncherPaths.FormatBytes(version.ShaderBytes)));
            }

            body.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                FontSize = 12,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });

            string safeId = SanitizeAutomationId($"{repository.Repo}_{version.Version}");
            var contract = RepositoryLaunchCheck.FindVersion(record, version.Version);
            var launcherRequirement = contract is { IsLauncherCompatible: false }
                ? contract.LauncherRequirementLabel(_launcherText?.Language ?? "zh-CN") : null;
            bool registered = port is not null && version.Version.Length > 0 && Same(port.Version, version.Version);
            string registration = registered ? _loc("repoCheckRegistered") : _loc("repoCheckNotCurrent");
            string source = _loc(RepositoryLaunchCheck.ContractKey(contract));
            string prefix = $"{_loc("repoCheckTitle")} · {registration} · {source}";
            string requirements = contract switch
            {
                null => _loc("repoCheckExtrasUnknown"),
                { InvalidRequiredExtras: true } => _loc("repoCheckExtrasInvalid"),
                _ when !contract.Extras.Any(item => item.Required) => _loc("repoCheckNoExtras"),
                _ => string.Format(CultureInfo.CurrentCulture, _loc("repoCheckExtrasDeclared"),
                    contract.Extras.Count(item => item.Required)),
            };
            string fullCheckText = launcherRequirement ?? $"{prefix} · {_loc("repoCheckGameUnknown")} · {requirements}";
            bool conciseNonCurrent = !registered && launcherRequirement is null && contract?.InvalidRequiredExtras != true;
            var checkText = new TextBlock
            {
                Text = conciseNonCurrent ? $"{_loc("repoCheckTitle")} · {source}" : fullCheckText,
                FontSize = 12,
                Foreground = registered && launcherRequirement is null ? textBrush : mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            };
            if (conciseNonCurrent)
            {
                ToolTipService.SetToolTip(checkText, fullCheckText);
                AutomationProperties.SetName(checkText, fullCheckText);
            }
            AutomationProperties.SetAutomationId(checkText, $"RepositoryVersionCheck_{safeId}");
            body.Children.Add(checkText);
            if (registered && contract is { IsLauncherCompatible: true })
                _ = RefreshLaunchCheckAsync(checkText, prefix, contract, port!.PortDir, settings.GameDir, settings.GameExe);

            if (version.Directory.Length > 0)
            {
                var pathText = new TextBlock
                {
                    Text = version.Directory,
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas, Segoe UI Variable Text, Segoe UI"),
                    Foreground = mutedBrush,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsTextSelectionEnabled = true,
                };
                ToolTipService.SetToolTip(pathText, version.Directory);
                body.Children.Add(pathText);
            }

            // 直接操作按钮行：非当前版本提供「设为当前」；所有版本提供「打开目录」与「卸载此版本」。
            var actions = new LauncherRankBadgeWrapPanel
            {
                Margin = new Thickness(0, 2, 0, 0),
            };

            if (launcherRequirement is not null)
            {
                var update = CreateActionButton("\uE895", _loc("repositoryOpenLauncherUpdates"), accentStyle,
                    $"RepositoryVersionLauncherUpdate_{safeId}", $"{_loc("repositoryOpenLauncherUpdates")} · {launcherRequirement}");
                update.IsEnabled = !_busy;
                update.Click += (_, _) => LauncherUpdateRequested?.Invoke(this, EventArgs.Empty);
                actions.Children.Add(update);
                _versionActionButtons.Add(update);
            }
            else if (!version.Current)
            {
                var switchBtn = CreateActionButton(
                    "\uE73E",
                    _loc("repoManageSetCurrent"),
                    accentStyle,
                    $"RepositoryVersionSwitch_{safeId}",
                    $"{_loc("repoManageSetCurrent")} · {version.Title}");
                switchBtn.IsEnabled = !_busy && !version.FolderMissing;
                var capturedVersion = version;
                switchBtn.Click += (_, _) =>
                {
                    if (!_busy)
                        SwitchToVersion(repository, capturedVersion);
                };
                actions.Children.Add(switchBtn);
                _versionActionButtons.Add(switchBtn);
            }

            var openBtn = CreateActionButton(
                "\uE838",
                _loc("repoManageOpenFolderShort"),
                secondaryStyle,
                $"RepositoryVersionOpen_{safeId}",
                $"{_loc("repoManageOpenFolderShort")} · {version.Title}");
            openBtn.IsEnabled = !_busy && !version.FolderMissing;
            var openTarget = version;
            openBtn.Click += (_, _) => OpenVersionFolder(openTarget);
            actions.Children.Add(openBtn);
            _versionActionButtons.Add(openBtn);

            var uninstallBtn = CreateActionButton(
                "\uE74D",
                _loc("repoManageUninstallVersion"),
                dangerStyle,
                $"RepositoryVersionUninstall_{safeId}",
                $"{_loc("repoManageUninstallVersion")} · {version.Title}");
            uninstallBtn.IsEnabled = !_busy;
            var uninstallTarget = version;
            uninstallBtn.Click += async (_, _) => await UninstallVersionAsync(repository, uninstallTarget);
            actions.Children.Add(uninstallBtn);
            _versionActionButtons.Add(uninstallBtn);

            body.Children.Add(actions);
            rootGrid.Children.Add(body);
            card.Child = rootGrid;
            VersionsHost.Children.Add(card);
        }

        LauncherCornerStyle.Sweep(VersionsHost, _rounded);
    }

    private async Task RefreshLaunchCheckAsync(TextBlock label, string prefix, RepositoryVersion contract,
        string portDir, string gameDir, string gameExe)
    {
        using var request = new CancellationTokenSource();
        _launchCheck = request;
        var token = request.Token;
        try
        {
            // Rebuilding the list, typing in search and refreshing disk usage may all replace this card.
            await Task.Delay(150, token);
            var result = await Task.Run(async () =>
            {
                string game = RepositoryLaunchCheck.GameKey(contract, gameDir, gameExe);
                string extras = await RepositoryLaunchCheck.RequiredKeyAsync(contract, portDir, token).ConfigureAwait(false);
                string? runtime = await RepositoryLaunchCheck.OptionalRuntimeKeyAsync(contract, portDir, token).ConfigureAwait(false);
                return (game, extras, runtime);
            }, token);
            if (!token.IsCancellationRequested && ReferenceEquals(_launchCheck, request) && label.IsLoaded)
            {
                string runtime = result.runtime is { } key ? $" · {_loc(key)}" : string.Empty;
                label.Text = $"{prefix} · {_loc(result.game)} · {_loc(result.extras)}{runtime}";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            // Keep the unverified wording. This optional read must never trigger a repair or block launch.
            LauncherLog.Write("repository", $"Preflight unavailable ({error.GetType().Name})");
        }
        finally
        {
            if (ReferenceEquals(_launchCheck, request)) _launchCheck = null;
        }
    }

    private Border CreatePill(string text, bool installed, bool warning)
    {
        Brush brush = StatusBrush(installed, warning);
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = brush,
            Background = StatusBackground(installed, warning),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = brush,
            },
        };
    }

    private static Button CreateActionButton(string glyph, string label, Style style,
        string automationId, string automationName)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Style = style,
            Content = content,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, automationName);
        return button;
    }

    /// <summary>宽屏下列表与详情并排（列表为空时列表撑满整行）；窄宽度时自动上下堆叠。</summary>
    private void UpdateSplitLayout()
    {
        if (SplitLayout is null)
            return;

        bool narrowOverview = ActualWidth > 0 && ActualWidth < 680;
        if (narrowOverview)
        {
            OverviewSummaryCol.Width = new GridLength(0);
            Grid.SetRow(SummaryBadge, 1);
            Grid.SetColumn(SummaryBadge, 0);
            Grid.SetColumnSpan(SummaryBadge, 2);
            SummaryBadge.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            OverviewSummaryCol.Width = GridLength.Auto;
            Grid.SetRow(SummaryBadge, 0);
            Grid.SetColumn(SummaryBadge, 1);
            Grid.SetColumnSpan(SummaryBadge, 1);
            SummaryBadge.HorizontalAlignment = HorizontalAlignment.Right;
        }

        bool detailVisible = DetailCard.Visibility == Visibility.Visible;
        bool stacked = ActualWidth > 0 && ActualWidth < 630;
        List.MaxHeight = stacked ? 128 : 268;
        DescriptionText.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        RefreshButtonText.Visibility = ImportLocalButtonText.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;

        if (!detailVisible)
        {
            SplitCol0.Width = new GridLength(1, GridUnitType.Star);
            SplitCol1.Width = new GridLength(0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(ListCard, 0);
            Grid.SetColumnSpan(ListCard, 2);
            return;
        }

        if (stacked)
        {
            SplitCol0.Width = new GridLength(1, GridUnitType.Star);
            SplitCol1.Width = new GridLength(0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(ListCard, 0);
            Grid.SetColumnSpan(ListCard, 2);
            Grid.SetRow(DetailCard, 1);
            Grid.SetColumn(DetailCard, 0);
            Grid.SetColumnSpan(DetailCard, 2);
        }
        else
        {
            SplitCol0.Width = new GridLength(216);
            SplitCol1.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(ListCard, 0);
            Grid.SetColumnSpan(ListCard, 1);
            Grid.SetRow(DetailCard, 0);
            Grid.SetColumn(DetailCard, 1);
            Grid.SetColumnSpan(DetailCard, 1);
        }

        UpdateDetailResponsiveLayout();
    }

    private void UpdateDetailResponsiveLayout()
    {
        if (DetailHeaderGrid is null || DetailCard.Visibility != Visibility.Visible)
            return;

        double detailWidth = DetailCard.ActualWidth;
        if (detailWidth <= 0 && ActualWidth > 0)
            detailWidth = ActualWidth < 630 || ListCard.Visibility != Visibility.Visible ? ActualWidth : ActualWidth - 228;

        bool stackHeaderActions = detailWidth > 0 && detailWidth < 490;
        if (stackHeaderActions)
        {
            DetailHeaderCol1.Width = new GridLength(0);
            Grid.SetRow(DetailHeaderActions, 1);
            Grid.SetColumn(DetailHeaderActions, 0);
            Grid.SetColumnSpan(DetailHeaderActions, 2);
            DetailHeaderActions.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            DetailHeaderCol1.Width = GridLength.Auto;
            Grid.SetRow(DetailHeaderActions, 0);
            Grid.SetColumn(DetailHeaderActions, 1);
            Grid.SetColumnSpan(DetailHeaderActions, 1);
            DetailHeaderActions.HorizontalAlignment = HorizontalAlignment.Right;
        }

        bool stackMetrics = detailWidth > 0 && detailWidth < 360;
        if (stackMetrics)
        {
            StorageCol1.Width = new GridLength(0);
            Grid.SetRow(ShaderMetricBlock, 1);
            Grid.SetColumn(ShaderMetricBlock, 0);
            Grid.SetColumnSpan(ShaderMetricBlock, 2);
        }
        else
        {
            StorageCol1.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ShaderMetricBlock, 0);
            Grid.SetColumn(ShaderMetricBlock, 1);
            Grid.SetColumnSpan(ShaderMetricBlock, 1);
        }

        if (HealthCheckHeaderGrid is not null)
        {
            bool stackHealthActions = detailWidth > 0 && detailWidth < 460;
            if (stackHealthActions)
            {
                HealthCheckHeaderCol1.Width = new GridLength(0);
                Grid.SetRow(HealthCheckHeaderActions, 1);
                Grid.SetColumn(HealthCheckHeaderActions, 0);
                Grid.SetColumnSpan(HealthCheckHeaderActions, 2);
                HealthCheckHeaderActions.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                HealthCheckHeaderCol1.Width = GridLength.Auto;
                Grid.SetRow(HealthCheckHeaderActions, 0);
                Grid.SetColumn(HealthCheckHeaderActions, 1);
                Grid.SetColumnSpan(HealthCheckHeaderActions, 1);
                HealthCheckHeaderActions.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }
    }

    // ---------------------------------------------------------------- 交互

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_building || _busy)
            return;
        SyncListSelectionVisuals();
        if (List.SelectedItem is not RepoManageListItem item)
            return;
        _focusRepo = item.Repo;
        RefreshDetail();
    }

    private void List_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (_busy)
            return;
        if (args.ClickedItem is RepoManageListItem item)
        {
            _focusRepo = item.Repo;
            TryRestore(item.Repo);
            SyncListSelectionVisuals();
            RefreshDetail();
        }
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: RepoManageListItem item })
            item.IsHovered = true;
    }

    private void Card_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: RepoManageListItem item })
            item.IsHovered = false;
    }

    private void Refresh_Click(object sender, RoutedEventArgs args)
    {
        if (_busy)
            return;
        ResetConfig();
        _catalog = _repos.Current ?? _catalog;
        Reload();
        _ = FetchCatalogAsync();
        Notice(_loc("repoManageRefreshed"));
    }

    private void ChooseRepository_Click(object sender, RoutedEventArgs args) =>
        RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);

    private void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        if (repository is null)
            return;
        if (ConfigPanel.Visibility == Visibility.Visible && _activeTarget is { } target)
        {
            if (Directory.Exists(target.Directory)) LauncherPaths.RevealInExplorer(target.Directory);
            else Notice(_loc("repoManageFolderMissing"));
            return;
        }
        string? targetDir = !string.IsNullOrWhiteSpace(repository.PrimaryDirectory)
                            && System.IO.Directory.Exists(repository.PrimaryDirectory)
            ? repository.PrimaryDirectory
            : repository.Versions.SelectMany(v => v.Directories).FirstOrDefault(System.IO.Directory.Exists);
        if (targetDir is null)
        {
            Notice(_loc("repoManageFolderMissing"));
            return;
        }
        LauncherPaths.RevealInExplorer(targetDir);
    }

    private void OpenVersionFolder(LocalVersion version)
    {
        string? targetDir = version.Directories.FirstOrDefault(System.IO.Directory.Exists)
            ?? (!string.IsNullOrWhiteSpace(version.Directory) && System.IO.Directory.Exists(version.Directory)
                ? version.Directory
                : null);
        if (targetDir is null)
        {
            Notice(_loc("repoManageFolderMissing"));
            return;
        }
        LauncherPaths.RevealInExplorer(targetDir);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (!_ready)
            return;
        string? previous = (List.SelectedItem as RepoManageListItem)?.Repo;
        RebuildRows();
        if (previous is not null)
        {
            TryRestore(previous);
            SyncListSelectionVisuals();
            RefreshDetail();
        }
    }

    // ---------------------------------------------------------------- 键盘

    private void Pane_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || IsFocusIn(Sections) || IsFocusIn(BuildPicker) ||
            IsFocusIn(ConfigPanel) && args.Key != VirtualKey.Escape) return;
        bool inList = IsFocusIn(List);
        bool inDetail = IsFocusInDetail();
        bool inSearch = ReferenceEquals(FocusedElement(), SearchBox);

        switch (args.Key)
        {
            case VirtualKey.Up:
            case VirtualKey.Down:
                if (inSearch)
                {
                    if (args.Key == VirtualKey.Down && _items.Count > 0)
                    {
                        args.Handled = true;
                        FocusListOrDetail();
                    }
                    return;
                }
                if (inDetail)
                {
                    args.Handled = true;
                    MoveDetailFocus(args.Key == VirtualKey.Down ? 1 : -1);
                    return;
                }
                if (_items.Count == 0)
                {
                    args.Handled = MoveEmptyActionFocus(args.Key == VirtualKey.Down ? 1 : -1);
                    return;
                }
                args.Handled = true;
                if (!inList)
                    FocusListOrDetail();
                return;

            case VirtualKey.Home:
            case VirtualKey.End:
            case VirtualKey.PageUp:
            case VirtualKey.PageDown:
                return;

            case VirtualKey.Escape:
            case VirtualKey.Back:
                if (inSearch || !inDetail || ListCard.Visibility != Visibility.Visible)
                    return;
                args.Handled = true;
                FocusListOrDetail();
                BackRequested?.Invoke(this, EventArgs.Empty);
                return;

            case VirtualKey.Left:
                if (inSearch)
                    return;
                if (inDetail)
                {
                    args.Handled = true;
                    if (!MoveDetailFocus(-1) && ListCard.Visibility == Visibility.Visible)
                    {
                        FocusListOrDetail();
                        BackRequested?.Invoke(this, EventArgs.Empty);
                    }
                    return;
                }
                if (inList)
                    args.Handled = true;
                else if (_items.Count == 0)
                    args.Handled = MoveEmptyActionFocus(-1);
                return;

            case VirtualKey.Right:
                if (inSearch)
                    return;
                if (inList && DetailCard.Visibility == Visibility.Visible)
                {
                    args.Handled = true;
                    if (FocusFirstDetailControl())
                        ForwardRequested?.Invoke(this, EventArgs.Empty);
                    return;
                }
                if (inDetail)
                {
                    args.Handled = true;
                    MoveDetailFocus(1);
                }
                else if (_items.Count == 0)
                {
                    args.Handled = MoveEmptyActionFocus(1);
                }
                return;

            case VirtualKey.Enter:
                if (inList && DetailCard.Visibility == Visibility.Visible)
                {
                    args.Handled = true;
                    if (FocusFirstDetailControl())
                        ForwardRequested?.Invoke(this, EventArgs.Empty);
                }
                return;
        }
    }

    private Control[] DetailFocusStops()
    {
        var list = new List<Control>();
        void Add(Control control)
        {
            if (control.Visibility == Visibility.Visible && control.IsEnabled)
                list.Add(control);
        }

        Add(OpenFolderButton);
        if (ConfigPanel.Visibility == Visibility.Visible)
        {
            Add(BuildPicker);
            if (ConfigCommands.Visibility == Visibility.Visible) Add(ApplyConfig);
            AddConfigStops(ConfigPanel, list);
        }
        else
        {
            Add(HealthCheckRunButton);
            Add(HealthCheckCancelButton);
            foreach (var btn in _versionActionButtons) Add(btn);
            Add(UninstallButton);
        }
        return list.ToArray();
    }

    private bool FocusFirstDetailControl()
    {
        var stops = DetailFocusStops();
        if (stops.Length == 0)
            return false;
        return stops[0].Focus(FocusState.Keyboard);
    }

    private bool MoveDetailFocus(int direction)
    {
        var stops = DetailFocusStops();
        if (stops.Length == 0)
            return false;
        var focused = FocusedElement() as Control;
        int index = Array.FindIndex(stops, control => ReferenceEquals(control, focused));
        if (index < 0)
            return stops[0].Focus(FocusState.Keyboard);
        int next = index + direction;
        if (next < 0 || next >= stops.Length)
            return false;
        return stops[next].Focus(FocusState.Keyboard);
    }

    private bool IsFocusInDetail() => IsFocusIn(DetailCard);

    private bool IsFocusIn(DependencyObject container)
    {
        var node = FocusedElement();
        while (node is not null && !ReferenceEquals(node, this))
        {
            if (ReferenceEquals(node, container))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private DependencyObject? FocusedElement() =>
        XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;

    private void FocusListOrDetail()
    {
        if (_items.Count == 0)
            return;
        if (ListCard.Visibility != Visibility.Visible)
        {
            FocusFirstDetailControl();
            return;
        }
        if (List.SelectedIndex < 0)
            List.SelectedIndex = 0;
        if (!List.Focus(FocusState.Keyboard))
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    if (ListCard.Visibility == Visibility.Visible && _items.Count > 0)
                        List.Focus(FocusState.Keyboard);
                });
    }

    // ---------------------------------------------------------------- 行渲染

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
            return;
        args.ItemContainer.CornerRadius = RowCorner;
        if (args.Item is RepoManageListItem item)
        {
            AutomationProperties.SetAutomationId(args.ItemContainer, item.AutomationId);
            AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
        }
    }

    // ---------------------------------------------------------------- 目录 / 站点目录

    /// <summary>单个版本的专属着色器缓存目录：仅在版本隔离（perPort）模式下返回，共享模式下返回空序列。</summary>
    private static IEnumerable<string> VersionShaderDirectoriesFor(LauncherSettings settings, string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0 || settings.Precompile.CacheMode != "perPort")
            yield break;

        string isolated = LauncherPrecompile.VersionIsolatedCacheDir(settings, repo, version);
        if (isolated.Length > 0)
            yield return isolated;

        string legacy = settings.ShaderDirFor(repo, version);
        if (legacy.Length > 0)
            yield return legacy;
    }

    /// <summary>整仓级别的着色器缓存目录（不含跨端口共享缓存根），仅在整仓卸载或卸掉最后一个版本时使用。</summary>
    private static IEnumerable<string> RepoLevelShaderDirectoriesFor(LauncherSettings settings, string repo)
    {
        if (repo.Length == 0)
            yield break;

        string privateCache = LauncherPrecompile.PrivateCacheDir(repo);
        if (privateCache.Length > 0)
            yield return privateCache;

        if (settings.Precompile.CacheMode == "perPort" && LauncherPrecompile.HasUserCacheDir(settings))
            yield return Path.Combine(settings.ShaderRoot, "per-version", LauncherPaths.RepoSegment(repo));

        if (settings.EffectiveShaderDir.Length > 0)
            yield return Path.Combine(settings.EffectiveShaderDir, LauncherPaths.RepoSegment(repo));
    }

    private static InstalledVersionSnapshot ToSnapshot(LocalVersion version) =>
        new(
            Version: version.Version,
            DisplayLabel: version.DisplayLabel.Length > 0 ? version.DisplayLabel : version.Version,
            BuiltAt: version.BuiltAt,
            InstalledAt: version.InstalledAt,
            BuildIds: version.Builds.ToArray(),
            Directories: version.Directories.ToArray(),
            ShaderDirectories: version.ShaderDirectories.ToArray(),
            IsCurrent: version.Current,
            FolderExists: !version.FolderMissing);

    /// <summary>站点仓库目录：标题 / 图标 / "有没有更新" 都靠它，拿不到就退回仓库 id。</summary>
    private async Task FetchCatalogAsync()
    {
        if (!_active || _catalogFetch is not null || _catalog is not null)
            return;
        _catalog ??= _repos.Current;
        if (_catalog is not null)
            return;
        using var request = _catalogFetch = new CancellationTokenSource();
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            var catalog = await downloader.FetchCatalogAsync(request.Token).ConfigureAwait(true);
            if (request.IsCancellationRequested || !_active) return;
            _catalog = catalog;
            _repos.Current = catalog;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"本地仓库页读取站点目录失败：{error.Message}");
        }
        finally
        {
            if (ReferenceEquals(_catalogFetch, request)) _catalogFetch = null;
        }

        if (_active && _catalog is not null)
            Reload(scanDisk: false);
    }

    // 双标签：一个仓库可能同时适配 N 卡和 A 卡，按 Categories 全列出来。
    private static IEnumerable<string> BrandTagsOf(RepositoryRecord repository) =>
        repository.Categories.Select(category => category switch
        {
            "Nvidia" => LauncherRepositoryBrands.Nvidia,
            "AMD" => LauncherRepositoryBrands.Amd,
            "Intel" => LauncherRepositoryBrands.Intel,
            _ => null,
        }).OfType<string>();

    private static string NewestCatalogVersion(RepositoryRecord? record) =>
        record is null
            ? string.Empty
            : LauncherRepositoryInstall.PickVersion(record, versionName: null)?.Name ?? string.Empty;

    private static string BuiltAtOf(RepositoryRecord? record, string version) =>
        record?.Versions.FirstOrDefault(entry => Same(entry.Name, version))?.BuiltAt ?? string.Empty;

    private static string LabelOf(RepositoryRecord? record, string versionName) =>
        record?.Versions.FirstOrDefault(version => Same(version.Name, versionName))?.DisplayName ?? versionName;

    private string DescribeVersion(string version, string builtAt) =>
        LauncherRepositoryPickerPanel.DescribeVersion(_launcherText, version, builtAt);

    private string VersionLabelOf(LocalRepository repository)
    {
        var current = repository.Versions.FirstOrDefault(version => version.Current);
        if (current is not null)
            return current.Title;
        return repository.CurrentVersion.Length > 0
            ? DescribeVersion(repository.CurrentVersion, string.Empty)
            : _loc("repoManageVersionUnknown");
    }

    private static string FormatTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "—";
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out DateTime parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : value;
    }

    private static bool MatchesSearch(RepoManageListItem item, string query) =>
        item.SearchHaystack.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static (DateTime Date, int Ordinal) VersionOrder(LocalVersion version) =>
        LauncherVersionNames.TryParse(version.Version, out var stamp)
            ? (stamp.Date, stamp.Ordinal)
            : (LauncherVersionNames.ParseTime(version.InstalledAt), 0);

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string SanitizeAutomationId(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (char ch in raw)
            builder.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return builder.ToString();
    }

    private static int CountNonOverlappingDirectories(IEnumerable<string> directories)
    {
        var sorted = directories
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path.Length)
            .ToList();
        var topLevel = new List<string>(sorted.Count);
        foreach (string path in sorted)
        {
            if (topLevel.Any(parent => LauncherPaths.IsInside(parent, path)))
                continue;
            topLevel.Add(path);
        }
        return topLevel.Count;
    }

    // ---------------------------------------------------------------- 提示 / 主题

    private void Notice(string message)
    {
        NoticeText.Text = message;
        NoticeBanner.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Color ColorOfResource(string key, Color fallback) =>
        Resources.TryGetValue(key, out object? value) && value is SolidColorBrush brush
            ? brush.Color
            : fallback;

    private void SetResourceColor(string key, Color color)
    {
        if (Resources.TryGetValue(key, out object? existing) && existing is SolidColorBrush target)
        {
            if (target.Color != color)
                target.Color = color;
            return;
        }
        Resources[key] = new SolidColorBrush(color);
    }

    private static bool IsHighContrast()
    {
        try
        {
            return new AccessibilitySettings().HighContrast;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Color ResolveDangerColor(bool isDark, bool highContrast)
    {
        if (highContrast && LookupBrush("SystemFillColorCriticalBrush") is SolidColorBrush hcCritical)
            return hcCritical.Color;
        return isDark
            ? Color.FromArgb(0xFF, 0xFF, 0x7B, 0x72)
            : Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C);
    }

    /// <summary>状态色与首页一致：已部署走系统成功色，有更新 / 缺失走警示色。</summary>
    private Brush StatusBrush(bool installed, bool warning)
    {
        string key = warning
            ? "SystemFillColorCautionBrush"
            : installed ? "SystemFillColorSuccessBrush" : string.Empty;
        return key.Length > 0 ? LookupBrush(key) ?? _mutedBrush : _mutedBrush;
    }

    private Brush StatusBackground(bool installed, bool warning)
    {
        Brush color = StatusBrush(installed, warning);
        if (color is not SolidColorBrush solid)
            return _cardBrush;
        return new SolidColorBrush(Color.FromArgb(0x22, solid.Color.R, solid.Color.G, solid.Color.B));
    }

    private static Brush? LookupBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value)
            ? value switch
            {
                Brush brush => brush,
                Color color => new SolidColorBrush(color),
                _ => null,
            }
            : null;

    private static ImageSource? LoadIcon(string path) => LauncherRepositoryPickerPanel.LoadIcon(path);

    private CornerRadius FieldCorner => _rounded ? new CornerRadius(6) : new CornerRadius(0);
    private CornerRadius RowCorner => _rounded ? new CornerRadius(6) : new CornerRadius(0);
    private CornerRadius ChipCorner => _rounded ? new CornerRadius(4) : new CornerRadius(0);
    private CornerRadius FrameCorner => _rounded ? new CornerRadius(6) : new CornerRadius(0);

    internal void AnimateEntrance(bool reduceMotion)
    {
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
}
