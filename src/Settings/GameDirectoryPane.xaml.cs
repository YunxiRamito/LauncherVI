using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// Game directory settings: point the launcher at the title, validate it, scan
/// the local drives for an existing copy, and choose where deployed ports live.
/// </summary>
public sealed partial class GameDirectoryPane : UserControl
{
    private Engine.LauncherPortOperation _deployment = null!;
    private GameDirectoryAccess _directoryAccess = null!;
    private WindowSettings _access = null!;
    internal void AttachServices(Engine.LauncherPortOperation deployment, GameDirectoryAccess directoryAccess, WindowSettings access)
    {
        _deployment = deployment;
        _directoryAccess = directoryAccess;
        _access = access;
    }

    private Storyboard? _entranceStoryboard;

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    internal Func<Task<string>>? ClearShadersAsync { get; set; }
    private bool _cacheClearing;

    internal void SetCleanupBusy(bool busy)
    {
        _cacheClearing = busy;
        ClearCacheButton.IsEnabled = !busy;
        StorageAnalysisButton.IsEnabled = !busy && !_managingDownloads && !_managingCrashDumps && !_analyzing;
        if (!busy && Visibility == Visibility.Visible)
            UpdateCacheSize();
    }
    private CancellationTokenSource? _scanCancellation;
    // 缓存目录统计的代次号：切页 / 改目录时自增，过期的后台结果据此丢弃。
    private int _cacheSizeGeneration;
    // 游戏目录检查的代次号：连续选目录 / 页面反复打开时，只采用最后一次探测的结果。
    private int _gameDirGeneration;
    // 正在落盘游戏目录：这期间不跑「复检已保存目录」，否则一次操作会连着写两套提示。
    private bool _applyingGameDir;

    // 隐式 Button 样式没有可供 Sweep 恢复的设计圆角。创建时登记一次，
    // 包括尚未展开或尚未启用的按钮，切换窗口风格时统一由 Sweep 更新。
    private static void RegisterButtonCorners(Button button) =>
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6));

    public GameDirectoryPane()
    {
        InitializeComponent();
        foreach (var button in new[] { StorageAnalysisButton, RevealButton, GameManage, BrowseButton, ScanButton,
                     OpenVersionButton, RepoManage, PortsBrowseButton, PortsOpenButton, ClearCacheButton, ShaderManage,
                     ShaderBrowseButton, ShaderOpenButton, DownloadsClear, DownloadManage, DownloadsMove, DownloadsReset,
                     CrashDumpsClear, CrashDumpsManage, CrashDumpsOpenArchive, CrashDumpsOpenSystem,
                     OpenDataButton, DataManage, DataDirBrowseButton, DataDirApplyButton })
            RegisterButtonCorners(button);
        CacheScope.DropDownOpened += (_, _) =>
        {
            if (XamlRoot is { } root)
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                    LauncherCornerStyle.Sweep(popup.Child);
        };
        // 仅在实际可见时刷新，避免设置面板隐藏时在启动首帧就遍历数十万着色器缓存文件。
        Loaded += (_, _) =>
        {
            if (Visibility == Visibility.Visible)
                Refresh();
        };
        Unloaded += (_, _) =>
        {
            _pickerGeneration++;
            _cacheSizeGeneration++;
            _downloadsGeneration++;
            _crashDumpsGeneration++;
            _gameDirGeneration++;
        };
    }

    /// <summary>ScanStatus 的三种语气：普通说明、检查通过、检查没过。</summary>
    private enum StatusTone
    {
        None,
        Success,
        Warning,
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        DetectTitle.Text = _loc("gameDirDetectTitle");
        DetectHint.Text = _loc("gameDirDetectHint");
        BrowseButton.Content = _loc("gameDirBrowse");
        ScanButton.Content = _loc(_scanCancellation is null ? "gameDirScan" : "gameDirScanCancel");
        GameSectionTitle.Text = _loc("gameDirGroupGame");
        CacheSectionTitle.Text = _loc("gameDirGroupCache");
        DataSectionTitle.Text = _loc("gameDirGroupData");
        StorageAnalysisButton.Content = _loc("gameDirAnalysis");
        RevealButton.Content = _loc("gameDirOpenGame");
        GameCheckText.Text = _loc("gameDirFound");
        CurrentRepoLabel.Text = _loc("gameDirCurrent");
        OpenVersionButton.Content = _loc("gameDirOpenVersion");
        ShaderTitle.Text = _loc("gameDirShaderTitle");
        DataTitle.Text = _loc("gameDirDataTitle");
        PortsBrowseButton.Content = _loc("gameDirBrowse");
        PortsOpenButton.Content = _loc("gameDirOpen");
        RepoDirLabel.Text = _loc("gameDirRepoLabel");
        ShaderDirLabel.Text = _loc("gameDirShaderLabel");
        CacheScope.Header = _loc("gameDirVersionIsolation");
        VersionScope.Content = _loc("gameDirVersionIsolationOn");
        SharedScope.Content = _loc("gameDirVersionIsolationOff");
        ClearCacheButton.Content = DownloadsClear.Content = CrashDumpsClear.Content = _loc("gameDirClean");
        AutoPruneShadersLabel.Text = _loc("gameDirAutoPruneShaders");
        AutoPruneLimitLabel.Text = _loc("gameDirAutoPruneLimitLabel");
        DownloadsTitle.Text = _loc("gameDirDownloadsTitle");
        DownloadsHint.Text = _loc("gameDirDownloadsHint");
        DownloadsMove.Content = _loc("gameDirDownloadsMove");
        DownloadsReset.Content = _loc("gameDirDownloadsReset");
        CrashDumpsTitle.Text = _loc("gameDirCrashDumpsTitle");
        AutoCleanCrashDumpsLabel.Text = _loc("gameDirCrashDumpsAuto");
        CrashDumpsDaysLabel.Text = _loc("gameDirCrashDumpsDaysLabel");
        CrashDumpsDaysUnit.Text = _loc("gameDirCrashDumpsDaysUnit");
        CrashDumpsLimitLabel.Text = _loc("gameDirCrashDumpsLimitLabel");
        CrashDumpsOpenArchive.Content = _loc("gameDirCrashDumpsOpenArchive");
        CrashDumpsOpenSystem.Content = _loc("gameDirCrashDumpsOpenSystem");
        AutomationProperties.SetName(DownloadsClear, $"{DownloadsTitle.Text} · {DownloadsClear.Content}");
        AutomationProperties.SetName(ClearCacheButton, $"{ShaderTitle.Text} · {ClearCacheButton.Content}");
        AutomationProperties.SetName(CrashDumpsClear, $"{CrashDumpsTitle.Text} · {CrashDumpsClear.Content}");
        AutomationProperties.SetName(DownloadsPath, DownloadsTitle.Text);
        AutomationProperties.SetName(AutoCleanCrashDumpsToggle, AutoCleanCrashDumpsLabel.Text);
        AutomationProperties.SetLabeledBy(AutoCleanCrashDumpsToggle, AutoCleanCrashDumpsLabel);
        AutomationProperties.SetName(CrashDumpsDaysBox, CrashDumpsDaysLabel.Text);
        AutomationProperties.SetName(CrashDumpsLimitBox, $"{CrashDumpsLimitLabel.Text} (MB)");
        AutomationProperties.SetName(CrashDumpsOpenArchive, $"{CrashDumpsTitle.Text} · {CrashDumpsOpenArchive.Content}");
        AutomationProperties.SetName(CrashDumpsOpenSystem, $"{CrashDumpsTitle.Text} · {CrashDumpsOpenSystem.Content}");
        DataDirLabel.Text = _loc("gameDirDataLabel");
        DataDirHint.Text = _loc("gameDirDataHint");
        ShaderBrowseButton.Content = _loc("gameDirBrowse");
        ShaderOpenButton.Content = _loc("gameDirOpen");
        DataDirBrowseButton.Content = _loc("gameDirBrowse");
        OpenDataButton.Content = _loc("gameDirOpenData");
        DataDirApplyButton.Content = _loc("gameDirDataApply");
        PortsDirBox.PlaceholderText = _loc("gameDirRepoPlaceholder");
        ShaderDirBox.PlaceholderText = _loc("gameDirShaderPlaceholder");
        AutomationProperties.SetName(GameDirBox, DetectTitle.Text);
        AutomationProperties.SetName(DataDirBox, DataDirLabel.Text);
        AutomationProperties.SetName(DataDirBrowseButton, $"{DataDirLabel.Text} · {DataDirBrowseButton.Content}");
        AutomationProperties.SetName(DataDirApplyButton, DataDirApplyButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(BrowseButton, $"{DetectTitle.Text} · {BrowseButton.Content}");
        AutomationProperties.SetName(PortsBrowseButton, $"{RepoDirLabel.Text} · {PortsBrowseButton.Content}");
        AutomationProperties.SetName(PortsOpenButton, $"{RepoDirLabel.Text} · {PortsOpenButton.Content}");
        AutomationProperties.SetName(PortsDirBox, RepoDirLabel.Text);
        AutomationProperties.SetName(ShaderDirBox, ShaderDirLabel.Text);
        AutomationProperties.SetName(ShaderBrowseButton, $"{ShaderDirLabel.Text} · {ShaderBrowseButton.Content}");
        AutomationProperties.SetName(ShaderOpenButton, $"{ShaderDirLabel.Text} · {ShaderOpenButton.Content}");
        AutomationProperties.SetName(CacheScope, CacheScope.Header?.ToString() ?? string.Empty);
        AutomationProperties.SetName(AutoPruneShadersToggle, AutoPruneShadersLabel.Text);
        AutomationProperties.SetLabeledBy(AutoPruneShadersToggle, AutoPruneShadersLabel);
        AutomationProperties.SetName(AutoPruneLimitBox, $"{AutoPruneLimitLabel.Text} (GB)");
        UpdateManageButtons();
        // Refresh 里会按新语言把已保存目录的检查结果重算一次（页面可见时）。
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        PaneAdaptivePalette.ApplyBase(Resources, "Pane", surface, line, text, muted, accent, accentSoft);
        LauncherCornerStyle.Sweep(PaneBody);
    }

    internal void ApplyExtendedPalette(Brush surface, Brush onAccentSoft, bool highContrast) =>
        PaneAdaptivePalette.ApplyExtended(Resources, "Pane", surface, onAccentSoft, highContrast);

    private bool _reduceMotion;
    private readonly HashSet<StackPanel> _animatingDetails = [];

    private (Button Button, StackPanel Panel, string Label, string Action)[] Sections() =>
    [
        (GameManage, GameDetails, DetectTitle.Text, "gameDirChange"),
        (RepoManage, RepoDetails, CurrentRepoLabel.Text, "gameDirManage"),
        (ShaderManage, ShaderDetails, ShaderTitle.Text, "gameDirManage"),
        (DownloadManage, DownloadDetails, DownloadsTitle.Text, "gameDirManage"),
        (CrashDumpsManage, CrashDumpsDetails, CrashDumpsTitle.Text, "gameDirManage"),
        (DataManage, DataDetails, DataTitle.Text, "gameDirMove")
    ];

    private void UpdateManageButtons()
    {
        foreach (var (button, panel, label, action) in Sections())
        {
            bool open = panel.Visibility == Visibility.Visible;
            button.Content = _loc(open ? "gameDirCollapse" : action);
            button.Background = (Brush)Resources[open ? "PaneAccentSoftBrush" : "PaneCommandBrush"];
            button.Foreground = (Brush)Resources[open ? "PaneOnAccentSoftBrush" : "PaneTextBrush"];
            AutomationProperties.SetName(button, $"{label} · {button.Content}");
        }
    }

    private void Manage_Click(object sender, RoutedEventArgs args)
    {
        ToggleSection(Sections().First(section => ReferenceEquals(section.Button, sender)).Panel);
    }

    internal void RevealSetting(FrameworkElement target)
    {
        foreach (var section in Sections())
            for (DependencyObject? node = target; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node == section.Panel && section.Panel.Visibility == Visibility.Collapsed)
                {
                    ToggleSection(section.Panel);
                    return;
                }
    }

    private void ToggleSection(StackPanel panel)
    {
        if (!_animatingDetails.Add(panel)) return;
        bool show = panel.Visibility == Visibility.Collapsed;
        if (show)
        {
            panel.Visibility = Visibility.Visible;
            LauncherCornerStyle.Sweep(panel);
            UpdateManageButtons();
        }

        void Complete()
        {
            if (!show) panel.Visibility = Visibility.Collapsed;
            panel.Opacity = 1;
            _animatingDetails.Remove(panel);
            UpdateManageButtons();
        }

        if (_reduceMotion)
        {
            Complete();
            return;
        }
        var fade = new DoubleAnimation
        {
            From = show ? 0 : 1,
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 160 : 110),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        var storyboard = new Storyboard();
        Storyboard.SetTarget(fade, panel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            storyboard.Stop();
            Complete();
        };
        storyboard.Begin();
    }

    private void SummaryRow_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var row = (Grid)sender;
        var actions = row.Children.OfType<LauncherRankBadgeWrapPanel>().Single();
        bool narrow = args.NewSize.Width < 610;
        if (Grid.GetRow(actions) == (narrow ? 1 : 0)) return;
        Grid.SetRow(actions, narrow ? 1 : 0);
        Grid.SetColumn(actions, narrow ? 1 : 3);
        Grid.SetColumnSpan(actions, narrow ? 3 : 1);
        actions.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
    }

    private void CleanupToggleRow_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var row = (Grid)sender;
        var toggle = row.Children.OfType<ToggleSwitch>().Single();
        bool narrow = args.NewSize.Width < 476;
        if (Grid.GetRow(toggle) == (narrow ? 1 : 0)) return;
        Grid.SetColumnSpan(row.Children.OfType<TextBlock>().Single(), narrow ? 2 : 1);
        Grid.SetRow(toggle, narrow ? 1 : 0);
        Grid.SetColumn(toggle, narrow ? 0 : 1);
        toggle.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    internal Control[] FocusStops()
    {
        List<Control> stops = [StorageAnalysisButton, RevealButton, GameManage];
        if (GameDetails.Visibility == Visibility.Visible)
        {
            stops.AddRange([GameDirBox, BrowseButton, ScanButton]);
            stops.AddRange(DetectedList.Children.OfType<Button>());
        }
        stops.AddRange([OpenVersionButton, RepoManage]);
        if (RepoDetails.Visibility == Visibility.Visible)
        {
            stops.AddRange([PortsDirBox, PortsBrowseButton, PortsOpenButton]);
            stops.AddRange(InstalledList.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>()));
        }
        stops.AddRange([ClearCacheButton, ShaderManage]);
        if (ShaderDetails.Visibility == Visibility.Visible)
            stops.AddRange([ShaderDirBox, ShaderBrowseButton, ShaderOpenButton, CacheScope, AutoPruneShadersToggle, AutoPruneLimitBox]);
        stops.AddRange([DownloadsClear, DownloadManage]);
        if (DownloadDetails.Visibility == Visibility.Visible)
            stops.AddRange([DownloadsPath, DownloadsMove, DownloadsReset]);
        stops.AddRange([CrashDumpsClear, CrashDumpsManage]);
        if (CrashDumpsDetails.Visibility == Visibility.Visible)
            stops.AddRange([AutoCleanCrashDumpsToggle, CrashDumpsDaysBox, CrashDumpsLimitBox, CrashDumpsOpenArchive, CrashDumpsOpenSystem]);
        stops.AddRange([OpenDataButton, DataManage]);
        if (DataDetails.Visibility == Visibility.Visible)
            stops.AddRange([DataDirBox, DataDirBrowseButton, DataDirApplyButton]);
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = _access.Current;
        _loading = true;
        GameDirBox.Text = settings.GameDir;
        if (_scanCancellation is null)
        {
            DetectedList.Children.Clear();
            DetectedList.Visibility = Visibility.Collapsed;
        }
        PortsDirBox.Text = settings.DeployRoot;
        ShaderDirBox.Text = settings.ShaderRoot;
        CacheScope.SelectedIndex = settings.Precompile.CacheMode == "perPort" ? 1 : 0;
        AutoPruneShadersToggle.IsOn = settings.Precompile.AutoPruneCache;
        int limitGb = Math.Clamp(settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : settings.Precompile.AutoPruneMaxGb, 1, 200);
        AutoPruneLimitBox.Value = limitGb;
        AutoCleanCrashDumpsToggle.IsOn = settings.CrashDumps.AutoClean;
        int dumpDays = Math.Clamp(
            settings.CrashDumps.RetentionDays <= 0 ? LauncherCrashDumpCleanup.DefaultRetentionDays : settings.CrashDumps.RetentionDays,
            LauncherCrashDumpCleanup.MinRetentionDays, LauncherCrashDumpCleanup.MaxRetentionDays);
        int dumpLimitMb = Math.Clamp(
            settings.CrashDumps.MaxTotalMb <= 0 ? LauncherCrashDumpCleanup.DefaultMaxTotalMb : settings.CrashDumps.MaxTotalMb,
            LauncherCrashDumpCleanup.MinMaxTotalMb, LauncherCrashDumpCleanup.MaxMaxTotalMb);
        CrashDumpsDaysBox.Value = dumpDays;
        CrashDumpsLimitBox.Value = dumpLimitMb;
        DataDirBox.Text = LauncherPaths.DataDir;
        _loading = false;
        UpdateAutoPruneUi(limitGb);
        UpdateCrashDumpsPolicyUi(dumpDays, dumpLimitMb);
        UpdateStorageAvailability();
        UpdateDetected();
        UpdateCacheSize();
        _ = RefreshDownloadsAsync();
        _ = RefreshCrashDumpsAsync();
        // 每次真正显示目录页（打开设置 / 导航回来 / 换语言）都把已保存的目录复检一遍：
        // 目录被移动、主程序被删、归档被解到别的层，都该在这里看到，而不是等点了启动才发现。
        // 落盘流程自己会写检查结果，用 _applyingGameDir 防止一次操作出两套文案。
        if (!_applyingGameDir && _scanCancellation is null && IsLoaded && Visibility == Visibility.Visible)
            _ = CheckSavedGameDirAsync();
    }

    /// <summary>
    /// 「仓库位置 / 着色器位置」只有在选过游戏目录之后才有意义：没选时两项灰掉、不可编辑，
    /// 占位文字也换成「尚未设置」，免得看着像已经有一份默认路径（那两份默认位置是从游戏目录
    /// 推出来的，见 <see cref="LauncherSettings.DefaultDeployRootFor"/> / DefaultShaderRootFor）。
    /// </summary>
    private void UpdateStorageAvailability()
    {
        bool chosen = _access.Current.HasGameDirectory;
        string unset = _loc("gameDirStatusUnset");
        GameSummary.Text = chosen ? _access.Current.GameDir : unset;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DataSummary.Text = CompactPath(LauncherPaths.DataDir, local, "%LOCALAPPDATA%");
        ToolTipService.SetToolTip(GameSummary, GameSummary.Text);
        ToolTipService.SetToolTip(DataSummary, LauncherPaths.DataDir);
        RevealButton.IsEnabled = chosen && Directory.Exists(GameDirBox.Text);
        PortsDirBox.IsEnabled = chosen;
        PortsBrowseButton.IsEnabled = chosen;
        PortsOpenButton.IsEnabled = chosen && Directory.Exists(PortsDirBox.Text);
        ShaderDirBox.IsEnabled = chosen;
        ShaderBrowseButton.IsEnabled = chosen;
        ShaderOpenButton.IsEnabled = chosen && Directory.Exists(ShaderDirBox.Text);
        PortsDirBox.PlaceholderText = chosen ? _loc("gameDirRepoPlaceholder") : unset;
        ShaderDirBox.PlaceholderText = chosen ? _loc("gameDirShaderPlaceholder") : unset;
        OpenDataButton.IsEnabled = Directory.Exists(LauncherPaths.DataDir);
    }

    /// <summary>
    /// 刷新缓存占用。UI 线程上只做零 IO 的赋值，目录遍历放到后台，
    /// 否则打开目录页会同步递归遍历最多 20 万个文件。
    /// </summary>
    private void UpdateCacheSize()
    {
        string dir = LauncherPrecompile.ResolveCacheDir(_access.Current);
        int generation = ++_cacheSizeGeneration;
        ActiveShaderPath.Text = dir;
        CacheSizeValue.Text = "…";
        ClearCacheButton.IsEnabled = !_cacheClearing;
        if (!IsLoaded || Visibility != Visibility.Visible)
            return;
        _ = MeasureCacheSizeAsync(dir, generation);
    }

    private async Task MeasureCacheSizeAsync(string dir, int generation)
    {
        (long Bytes, bool Capped) result;
        try
        {
            result = await Task.Run(() => LauncherPaths.MeasureDirSize(dir))
                .ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _cacheSizeGeneration)
                CacheSizeValue.Text = "—";
            return;
        }

        if (generation != _cacheSizeGeneration)
            return;
        string formatted = LauncherPaths.FormatBytes(result.Bytes);
        CacheSizeValue.Text = result.Capped
            ? string.Format(CultureInfo.CurrentCulture, _loc("gameDirSizeAtLeastFormat"), formatted)
            : formatted;
    }

    private int _pickerGeneration;

    private async Task<string?> PickCurrentFolderAsync(TextBox box)
    {
        int generation = ++_pickerGeneration;
        var current = _access.CaptureDirectoryEdit(box.Text);
        string? picked = await PickFolderAsync();
        return IsLoaded && generation == _pickerGeneration && current(box.Text) ? picked : null;
    }

    private bool CommitDirectoryEdit(Action<LauncherSettings> edit, Action<LauncherSettings> restore)
    {
        if (_access.Edit(edit)) return true;
        _loading = true;
        try { restore(_access.Current); }
        finally { _loading = false; }
        SetScanStatus(_loc("updatePreferenceSaveFailed"), StatusTone.Warning);
        return false;
    }

    private void CacheScope_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || CacheScope.SelectedIndex < 0)
            return;
        var settings = _access.Current;
        string mode = CacheScope.SelectedIndex == 1 ? "perPort" : "shared";
        if (mode == settings.Precompile.CacheMode)
            return;
        if (!CommitDirectoryEdit(s =>
        {
            s.Precompile.CacheMode = mode;
            s.ResetCacheProgress();
        }, s => CacheScope.SelectedIndex = s.Precompile.CacheMode == "perPort" ? 1 : 0)) return;
        UpdateAutoPruneUi((int)AutoPruneLimitBox.Value);
        UpdateCacheSize();
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs args)
    {
        if (_cacheClearing || _analyzing || _migratingData || ClearShadersAsync is null || XamlRoot is null)
            return;
        CacheStatus.Visibility = Visibility.Visible;
        CacheStatus.Text = _loc("precompileClearing");
        CacheStatus.Text = await ClearShadersAsync();
        CacheStatus.Visibility = string.IsNullOrEmpty(CacheStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool _managingDownloads;
    private int _downloadsGeneration;

    private void DownloadsMessage(string key)
    {
        DownloadsStatus.Text = _loc(key);
        DownloadsStatus.Visibility = Visibility.Visible;
    }

    private async Task RefreshDownloadsAsync(string? status = null)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || _managingDownloads) return;
        int generation = ++_downloadsGeneration;
        DownloadsStatus.Text = status ?? string.Empty;
        DownloadsStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        DownloadsUsage.Text = DownloadBytes.Text = "…";
        DownloadsExpiry.Visibility = Visibility.Collapsed;
        DownloadsClear.IsEnabled = DownloadsReset.IsEnabled = false;
        try
        {
            var data = await Task.Run(() => (DownloadPackageCache.Location, Usage: DownloadPackageCache.Measure()));
            if (generation != _downloadsGeneration) return;
            DownloadsPath.Text = data.Location;
            ToolTipService.SetToolTip(DownloadsPath, data.Location);
            DownloadBytes.Text = LauncherPaths.FormatBytes(data.Usage.Bytes);
            DownloadsUsage.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirPackagesSummary"), data.Usage.Count);
            if (data.Usage.EarliestExpiry is DateTime expiry)
            {
                DownloadsExpiry.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDownloadsExpiry"),
                    expiry.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
                DownloadsExpiry.Visibility = Visibility.Visible;
            }
            DownloadsClear.IsEnabled = data.Usage.Count > 0;
            DownloadsReset.IsEnabled = !data.Location.Equals(DownloadPackageCache.DefaultRoot,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation != _downloadsGeneration) return;
            DownloadsUsage.Text = _loc("gameDirDownloadsFailure");
            DownloadBytes.Text = "—";
        }
    }

    private async Task ManageDownloadsAsync<T>(Func<Task<T>> operation, Func<T, string> describe)
    {
        if (_managingDownloads || _analyzing) return;
        _managingDownloads = true;
        StorageAnalysisButton.IsEnabled = false;
        int generation = ++_downloadsGeneration;
        DownloadsMove.IsEnabled = DownloadsReset.IsEnabled = DownloadsClear.IsEnabled = false;
        DownloadsMessage("gameDirDownloadsWorking");
        string status;
        try { status = describe(await Task.Run(operation)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            status = _loc("gameDirDownloadsFailure");
        }
        finally
        {
            _managingDownloads = false;
            StorageAnalysisButton.IsEnabled = !_cacheClearing && !_managingCrashDumps && !_analyzing;
            DownloadsMove.IsEnabled = DownloadsReset.IsEnabled = DownloadsClear.IsEnabled = true;
        }
        await RefreshDownloadsAsync(generation == _downloadsGeneration ? status : null);
    }

    private Task MoveDownloadsAsync(string? folder) =>
        ManageDownloadsAsync(() => DownloadPackageCache.MoveAsync(folder),
            moved => _loc(moved ? "gameDirDownloadsDone" : "gameDirDownloadsFailure"));

    private string DescribeDownloadCleanup(DownloadPackageCache.CleanupResult result)
    {
        string summary = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDownloadsResult"),
            result.Count, result.Skipped, LauncherPaths.FormatBytes(result.Bytes));
        return result.Completed ? summary : $"{summary}\n{_loc("gameDirDownloadsFailure")}";
    }

    private async void DownloadsMove_Click(object sender, RoutedEventArgs args)
    {
        if (await PickFolderAsync() is not { } folder) return;
        var settings = _access.Current;
        if (!DownloadPackageCache.CanChoose(folder, settings.EffectivePortsDir, settings.EffectiveShaderDir))
        {
            DownloadsMessage("gameDirDownloadsConflict");
            return;
        }
        await MoveDownloadsAsync(folder);
    }

    private async void DownloadsReset_Click(object sender, RoutedEventArgs args) =>
        await MoveDownloadsAsync(null);

    private async void DownloadsConfirm_Click(object sender, RoutedEventArgs args)
    {
        if (_managingDownloads || _analyzing || XamlRoot is not { } root) return;
        string path = DownloadPackageCache.Location;
        var theme = StorageDialogTheme();
        var dialog = LauncherDialog.Create(root, theme, _loc("gameDirDownloadsClear"),
            LauncherDialog.Scroll(LauncherDialog.Text($"{_loc("gameDirDownloadsConfirm")}\n\n{path}", theme)),
            primaryButtonText: _loc("gameDirDownloadsClear"), closeButtonText: _loc("cancel"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "DownloadsCacheClearDialog");
        if (await LauncherDialog.ShowSerializedAsync(dialog, "storage") != ContentDialogResult.Primary ||
            !path.Equals(DownloadPackageCache.Location, StringComparison.OrdinalIgnoreCase)) return;
        await ManageDownloadsAsync(() => Task.FromResult(DownloadPackageCache.CleanAll()), DescribeDownloadCleanup);
    }

    private bool _managingCrashDumps;
    private int _crashDumpsGeneration;
    private CrashDumpUsage _lastCrashDumpUsage = new(0, 0, 0, 0);

    internal void RefreshCrashDumps()
    {
        if (IsLoaded && Visibility == Visibility.Visible)
            _ = RefreshCrashDumpsAsync();
    }

    private static string[] CollectCrashDumpPortExecutables(LauncherSettings settings) =>
        LauncherInstalledBuilds.Load().Select(b => b.FileName)
            .Concat(settings.Installed.Values.Select(port => port.Exe))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private void UpdateCrashDumpsPolicyUi(int retentionDays, int maxTotalMb)
    {
        CrashDumpsDaysBox.IsEnabled = AutoCleanCrashDumpsToggle.IsOn;
        CrashDumpsLimitBox.IsEnabled = AutoCleanCrashDumpsToggle.IsOn;
        CrashDumpsHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsHint"), retentionDays, maxTotalMb);
        UpdateCrashDumpsSummaryText(retentionDays, maxTotalMb);
    }

    private void UpdateCrashDumpsSummaryText(int retentionDays, int maxTotalMb)
    {
        string countPart = string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsCount"), _lastCrashDumpUsage.Count);
        string policyPart = AutoCleanCrashDumpsToggle.IsOn
            ? string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsAutoSummary"), retentionDays, maxTotalMb)
            : _loc("gameDirPruneDisabled");
        CrashDumpsSummary.Text = $"{countPart} · {policyPart}";
    }

    private async Task RefreshCrashDumpsAsync()
    {
        if (!IsLoaded || Visibility != Visibility.Visible || _managingCrashDumps) return;
        int generation = ++_crashDumpsGeneration;
        CrashDumpsStatus.Visibility = Visibility.Collapsed;
        CrashDumpsBytes.Text = "…";
        CrashDumpsClear.IsEnabled = false;
        var settings = _access.Current;
        string archiveDir = LauncherCrashDumpCleanup.ArchiveRootDir(LauncherPaths.LogDir);
        string? systemDir = LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir();
        CrashDumpsOpenArchive.IsEnabled = Directory.Exists(archiveDir);
        CrashDumpsOpenSystem.IsEnabled = !string.IsNullOrWhiteSpace(systemDir) && Directory.Exists(systemDir);
        try
        {
            string[] portExes = CollectCrashDumpPortExecutables(settings);
            var usage = await Task.Run(() => LauncherCrashDumpCleanup.Measure(
                LauncherPaths.DataDir, LauncherPaths.LogDir, systemDir, portExes)).ConfigureAwait(true);
            if (generation != _crashDumpsGeneration) return;
            _lastCrashDumpUsage = usage;
            CrashDumpsBytes.Text = LauncherPaths.FormatBytes(usage.Bytes);
            CrashDumpsClear.IsEnabled = usage.CleanableCount > 0;
            CrashDumpsOpenArchive.IsEnabled = Directory.Exists(archiveDir);
            CrashDumpsOpenSystem.IsEnabled = !string.IsNullOrWhiteSpace(systemDir) && Directory.Exists(systemDir);
            UpdateCrashDumpsSummaryText(settings.CrashDumps.RetentionDays, settings.CrashDumps.MaxTotalMb);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation != _crashDumpsGeneration) return;
            CrashDumpsBytes.Text = "—";
            CrashDumpsSummary.Text = _loc("gameDirCrashDumpsFailure");
        }
    }

    private async void CrashDumpsConfirm_Click(object sender, RoutedEventArgs args)
    {
        if (_managingCrashDumps || _managingDownloads || _cacheClearing || _analyzing || XamlRoot is not { } root)
            return;
        var settings = _access.Current;
        string? systemDir = LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir();
        string[] portExes = CollectCrashDumpPortExecutables(settings);
        var usage = await Task.Run(() => LauncherCrashDumpCleanup.Measure(
            LauncherPaths.DataDir, LauncherPaths.LogDir, systemDir, portExes)).ConfigureAwait(true);
        if (!IsLoaded || XamlRoot != root) return;
        if (usage.CleanableCount == 0)
        {
            await RefreshCrashDumpsAsync();
            CrashDumpsStatus.Text = _loc("gameDirCrashDumpsEmpty");
            CrashDumpsStatus.Visibility = Visibility.Visible;
            return;
        }

        var theme = StorageDialogTheme();
        string prompt = string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsConfirm"),
            usage.CleanableCount, LauncherPaths.FormatBytes(usage.CleanableBytes));
        var dialog = LauncherDialog.Create(root, theme, _loc("gameDirCrashDumpsClearTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(prompt, theme)),
            primaryButtonText: _loc("gameDirClean"), closeButtonText: _loc("cancel"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "CrashDumpsClearDialog");
        if (await LauncherDialog.ShowSerializedAsync(dialog, "storage") != ContentDialogResult.Primary)
            return;

        _managingCrashDumps = true;
        _crashDumpsGeneration++;
        StorageAnalysisButton.IsEnabled = false;
        CrashDumpsClear.IsEnabled = false;
        CrashDumpsStatus.Text = _loc("gameDirCrashDumpsWorking");
        CrashDumpsStatus.Visibility = Visibility.Visible;
        bool skipTitleTemp = StorageInUse?.Invoke() == true;
        CrashDumpCleanupResult result;
        try
        {
            result = await Task.Run(() => LauncherCrashDumpCleanup.CleanAll(
                LauncherPaths.DataDir, LauncherPaths.LogDir, systemDir, portExes, skipTitleTemp: skipTitleTemp)).ConfigureAwait(true);
        }
        finally
        {
            _managingCrashDumps = false;
            StorageAnalysisButton.IsEnabled = !_cacheClearing && !_managingDownloads && !_analyzing;
        }
        if (result.Deleted > 0 || result.Failed > 0)
            LauncherLog.Write("cleanup",
                $"手动清理崩溃转储：删除 {result.Deleted} 份（{LauncherPaths.FormatBytes(result.FreedBytes)}），剩余 {result.RemainingCount} 份，失败 {result.Failed} 份");
        await RefreshCrashDumpsAsync();
        CrashDumpsStatus.Text = result.Deleted == 0 && result.Failed == 0
            ? _loc("gameDirCrashDumpsEmpty")
            : result.Failed > 0
                ? string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsPartial"),
                    result.Deleted, LauncherPaths.FormatBytes(result.FreedBytes), result.Failed)
                : string.Format(CultureInfo.CurrentCulture, _loc("gameDirCrashDumpsDone"),
                    result.Deleted, LauncherPaths.FormatBytes(result.FreedBytes));
        CrashDumpsStatus.Visibility = Visibility.Visible;
    }

    private void AutoCleanCrashDumps_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        var dumps = _access.Current.CrashDumps;
        bool enabled = AutoCleanCrashDumpsToggle.IsOn;
        CommitDirectoryEdit(s => s.CrashDumps.AutoClean = enabled,
            s => AutoCleanCrashDumpsToggle.IsOn = s.CrashDumps.AutoClean);
        UpdateCrashDumpsPolicyUi(dumps.RetentionDays, dumps.MaxTotalMb);
    }

    private void CrashDumpsDays_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading)
            return;
        var dumps = _access.Current.CrashDumps;
        if (double.IsNaN(args.NewValue) || !double.IsFinite(args.NewValue))
        {
            int fallback = Math.Clamp(dumps.RetentionDays, LauncherCrashDumpCleanup.MinRetentionDays, LauncherCrashDumpCleanup.MaxRetentionDays);
            _loading = true;
            CrashDumpsDaysBox.Value = fallback;
            _loading = false;
            UpdateCrashDumpsPolicyUi(fallback, dumps.MaxTotalMb);
            return;
        }
        int clamped = Math.Clamp((int)Math.Round(args.NewValue),
            LauncherCrashDumpCleanup.MinRetentionDays, LauncherCrashDumpCleanup.MaxRetentionDays);
        if (Math.Abs(CrashDumpsDaysBox.Value - clamped) > 0.001)
        {
            _loading = true;
            CrashDumpsDaysBox.Value = clamped;
            _loading = false;
        }
        if (dumps.RetentionDays != clamped)
        {
            int requested = clamped;
            if (!CommitDirectoryEdit(s => s.CrashDumps.RetentionDays = requested, s => CrashDumpsDaysBox.Value = s.CrashDumps.RetentionDays))
                clamped = dumps.RetentionDays;
        }
        UpdateCrashDumpsPolicyUi(clamped, dumps.MaxTotalMb);
    }

    private void CrashDumpsLimit_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading)
            return;
        var dumps = _access.Current.CrashDumps;
        if (double.IsNaN(args.NewValue) || !double.IsFinite(args.NewValue))
        {
            int fallback = Math.Clamp(dumps.MaxTotalMb, LauncherCrashDumpCleanup.MinMaxTotalMb, LauncherCrashDumpCleanup.MaxMaxTotalMb);
            _loading = true;
            CrashDumpsLimitBox.Value = fallback;
            _loading = false;
            UpdateCrashDumpsPolicyUi(dumps.RetentionDays, fallback);
            return;
        }
        int clamped = Math.Clamp((int)Math.Round(args.NewValue),
            LauncherCrashDumpCleanup.MinMaxTotalMb, LauncherCrashDumpCleanup.MaxMaxTotalMb);
        if (Math.Abs(CrashDumpsLimitBox.Value - clamped) > 0.001)
        {
            _loading = true;
            CrashDumpsLimitBox.Value = clamped;
            _loading = false;
        }
        if (dumps.MaxTotalMb != clamped)
        {
            int requested = clamped;
            if (!CommitDirectoryEdit(s => s.CrashDumps.MaxTotalMb = requested, s => CrashDumpsLimitBox.Value = s.CrashDumps.MaxTotalMb))
                clamped = dumps.MaxTotalMb;
        }
        UpdateCrashDumpsPolicyUi(dumps.RetentionDays, clamped);
    }

    private void CrashDumpsOpenArchive_Click(object sender, RoutedEventArgs args) =>
        OpenDirectory(LauncherCrashDumpCleanup.ArchiveRootDir(LauncherPaths.LogDir));

    private void CrashDumpsOpenSystem_Click(object sender, RoutedEventArgs args) =>
        OpenDirectory(LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir());

    private void UpdateAutoPruneUi(int limitGb)
    {
        string scope = _loc(CacheScope.SelectedIndex == 1 ? "gameDirVersionIsolationOn" : "gameDirVersionIsolationOff");
        string policy = AutoPruneShadersToggle.IsOn
            ? string.Format(CultureInfo.CurrentCulture, _loc("gameDirPruneSummary"), limitGb)
            : _loc("gameDirPruneDisabled");
        ShaderSummary.Text = $"{scope} · {policy}";
        AutoPruneLimitBox.IsEnabled = AutoPruneShadersToggle.IsOn;
        AutoPruneHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirAutoPruneHint"), limitGb);
    }

    private void AutoPruneShaders_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        var precompile = _access.Current.Precompile;
        bool enabled = AutoPruneShadersToggle.IsOn;
        int limitGb = Math.Clamp(precompile.AutoPruneMaxGb <= 0 ? 10 : precompile.AutoPruneMaxGb, 1, 200);
        CommitDirectoryEdit(s =>
        {
            s.Precompile.AutoPruneCache = enabled;
            s.Precompile.AutoPruneMaxGb = limitGb;
        }, s => AutoPruneShadersToggle.IsOn = s.Precompile.AutoPruneCache);
        UpdateAutoPruneUi(limitGb);
    }

    private void AutoPruneLimit_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading)
            return;
        if (double.IsNaN(args.NewValue) || !double.IsFinite(args.NewValue))
        {
            int fallback = Math.Clamp(_access.Current.Precompile.AutoPruneMaxGb <= 0 ? 10 : _access.Current.Precompile.AutoPruneMaxGb, 1, 200);
            _loading = true;
            AutoPruneLimitBox.Value = fallback;
            _loading = false;
            UpdateAutoPruneUi(fallback);
            return;
        }
        int clamped = Math.Clamp((int)Math.Round(args.NewValue), 1, 200);
        if (Math.Abs(AutoPruneLimitBox.Value - clamped) > 0.001)
        {
            _loading = true;
            AutoPruneLimitBox.Value = clamped;
            _loading = false;
        }
        var precompile = _access.Current.Precompile;
        if (precompile.AutoPruneMaxGb != clamped)
        {
            int requested = clamped;
            if (!CommitDirectoryEdit(s => s.Precompile.AutoPruneMaxGb = requested, s => AutoPruneLimitBox.Value = s.Precompile.AutoPruneMaxGb))
                clamped = precompile.AutoPruneMaxGb;
        }
        UpdateAutoPruneUi(clamped);
    }

    // Keep the complete path for shell actions and tooltips. Only abbreviate a real child path.
    private static string CompactPath(string path, string parent, string label)
    {
        if (parent.Length == 0) return path;
        string prefix = Path.TrimEndingDirectorySeparator(parent);
        if (!Path.EndsInDirectorySeparator(prefix)) prefix += Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? label + Path.DirectorySeparatorChar + path[prefix.Length..] : path;
    }

    private string? _versionPath;

    private void OpenVersion_Click(object sender, RoutedEventArgs args) => OpenDirectory(_versionPath);

    private void UpdateDetected()
    {
        InstalledList.Children.Clear();
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        string version = settings.Ui.SelectedVersion;
        settings.Installed.TryGetValue(repo, out var active);
        if (version.Length == 0) version = active?.Version ?? "";
        string? directory = active != null && active.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(active.PortDir) ? active.PortDir : null;
        if (directory == null && repo.Length != 0 && version.Length != 0)
            directory = LauncherInstalledBuilds.Load().FirstOrDefault(entry =>
                entry.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase) &&
                entry.Version.Equals(version, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(entry.Directory))?.Directory;
        _versionPath = directory;
        CurrentVersion.Text = repo.Length == 0 || version.Length == 0 ? repo : $"{repo} · {version}";
        RepoSummary.Text = directory == null ? _loc("gameDirNoBuild")
            : CompactPath(directory, settings.GameDir, DetectTitle.Text);
        ToolTipService.SetToolTip(RepoSummary, directory ?? RepoSummary.Text);
        OpenVersionButton.IsEnabled = directory != null;
        var others = settings.Installed.Values
            .Where(entry => entry.PortDir.Length > 0 && !entry.PortDir.Equals(directory, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(entry.PortDir))
            .OrderBy(entry => entry.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (others.Count == 0)
        {
            InstalledList.Visibility = Visibility.Collapsed;
            return;
        }

        InstalledList.Visibility = Visibility.Visible;
        foreach (var entry in others)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock
            {
                Text = $"{entry.Repo} · {entry.Version}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var reveal = new Button
            {
                Content = _loc("gameDirReveal"),
                MinHeight = 30,
                Padding = new Thickness(10, 4, 10, 4),
            };
            RegisterButtonCorners(reveal);
            string dir = entry.PortDir;
            AutomationProperties.SetAutomationId(reveal, $"GameDirectoryInstalled{InstalledList.Children.Count}");
            AutomationProperties.SetName(reveal, $"{label.Text} · {reveal.Content}");
            reveal.Click += (_, _) => LauncherPaths.RevealInExplorer(dir);
            Grid.SetColumn(reveal, 1);
            row.Children.Add(label);
            row.Children.Add(reveal);
            InstalledList.Children.Add(row);
        }
        LauncherCornerStyle.Sweep(InstalledList);
    }

    private async void Browse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickCurrentFolderAsync(GameDirBox);
        if (picked is null)
            return;
        GameDirBox.Text = picked;
        await ApplyGameDirAsync(picked);
    }

    private async Task<string?> PickFolderAsync()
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
            SetScanStatus(error.Message, StatusTone.Warning);
            return null;
        }
    }

    private void GameDirBox_LostFocus(object sender, RoutedEventArgs args) => _ = ApplyGameDirAsync(GameDirBox.Text);

    /// <summary>
    /// 回车就落盘。以前只有 LostFocus 一个时机，输入路径后按回车不会保存，
    /// 重启后又被读回「未设置」，看着像是「明明设过」。
    /// </summary>
    private void GameDirBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA))
            return;
        args.Handled = true;
        _ = ApplyGameDirAsync(GameDirBox.Text);
    }

    /// <summary>
    /// 落盘一个游戏目录，但先检查「目录结构 + 主程序」：
    /// <list type="bullet">
    /// <item>主程序就在这一层 → 落盘，并确认识别到的是哪个 exe；</item>
    /// <item>这一层没有、唯一的子目录里有 → 直接落到子目录，并说明换到了哪一层；</item>
    /// <item>哪儿都没有 → 不落盘，提示去检查 <c>game_scarlett_master.exe</c> 是否存在。</item>
    /// </list>
    /// 探测放后台（网络盘 / 层级很深的目录不至于卡住界面），代次号保证只采用最后一次结果。
    /// 落盘 + 回填默认存储位置仍然只走 <see cref="_directoryAccess.SelectGameDirectory"/> 一个入口。
    /// </summary>
    private async Task ApplyGameDirAsync(string value)
    {
        if (_loading || !IsLoaded)
            return;
        int generation = ++_gameDirGeneration;
        string cleaned = (value ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            // 清空选择：目录本身清掉，已经填过的存储位置沿用老规则（不清空）。
            if (!SaveGameDirectory(string.Empty)) return;
            SetScanStatus(string.Empty);
            RefreshAfterGameDirChange();
            return;
        }
        if (!Directory.Exists(cleaned))
        {
            SetScanStatus(_loc("gameDirStatusMissing"), StatusTone.Warning);
            return;
        }

        SetScanStatus(_loc("gameDirChecking"));
        var matches = _access.CaptureDirectoryEdit(GameDirBox.Text);
        bool Current() => IsLoaded && generation == _gameDirGeneration && matches(GameDirBox.Text);
        GameDirectoryProbe probe;
        try
        {
            probe = await Task.Run(() => LauncherGameDirProbe.Inspect(cleaned)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (Current())
                SetScanStatus(error.Message, StatusTone.Warning);
            return;
        }
        if (!Current())
            return;

        string exe = LauncherGameAssets.ScarlettExecutable;
        switch (probe.State)
        {
            case GameDirectoryState.Missing:
                SetScanStatus(_loc("gameDirStatusMissing"), StatusTone.Warning);
                return;

            case GameDirectoryState.ExeMissing:
                // 用户报「选不了目录」时，日志里得能查到是哪个目录、缺哪个 exe。
                LauncherLog.Write("settings", $"游戏目录检查未通过：{cleaned} 里没有 {exe}，子目录里也没有找到");
                SetScanStatus(string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckExeMissing"), exe),
                    StatusTone.Warning);
                return;

            case GameDirectoryState.Ambiguous:
                LauncherLog.Write("settings", $"游戏目录检查未通过：{cleaned} 的多个子目录里都有 {exe}，无法自动选择");
                SetScanStatus(string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckAmbiguous"), exe, cleaned),
                    StatusTone.Warning);
                return;

            case GameDirectoryState.Nested:
                LauncherLog.Write("settings", $"游戏目录检查：{cleaned} 里没有 {exe}，已切到子目录 {probe.NestedDirectory}");
                if (!SaveGameDirectory(probe.NestedDirectory)) return;
                RefreshAfterGameDirChange();
                SetScanStatus(ComposeDirectoryStatus(string.Format(CultureInfo.CurrentCulture,
                        _loc("gameDirCheckNested"), Path.GetFileName(probe.Executable), probe.NestedDirectory), probe),
                    probe.HasStructureWarning ? StatusTone.Warning : StatusTone.Success);
                return;

            case GameDirectoryState.Ready:
                if (!SaveGameDirectory(cleaned)) return;
                RefreshAfterGameDirChange();
                SetScanStatus(ComposeDirectoryStatus(string.Format(CultureInfo.CurrentCulture,
                        _loc("gameDirCheckReady"), Path.GetFileName(probe.Executable)), probe),
                    probe.HasStructureWarning ? StatusTone.Warning : StatusTone.Success);
                return;
        }
    }

    /// <summary>
    /// 落盘游戏目录后重画整页：期间不跑「复检已保存目录」，
    /// 提示由这次操作自己写（切换子目录 / 识别到主程序 / 结构提醒）。
    /// </summary>
    private bool SaveGameDirectory(string path)
    {
        if (_directoryAccess.SelectGameDirectory(path)) return true;
        RefreshAfterGameDirChange();
        SetScanStatus(_loc("updatePreferenceSaveFailed"), StatusTone.Warning);
        return false;
    }

    private void RefreshAfterGameDirChange()
    {
        _applyingGameDir = true;
        try
        {
            Refresh();
        }
        finally
        {
            _applyingGameDir = false;
        }
    }

    /// <summary>
    /// 打开设置页时把已保存的目录再验一遍（只提示，不偷偷改设置）：
    /// 目录被移动、主程序被删、归档被解到别的层，都该在这里看到，而不是等点了启动才发现。
    /// </summary>
    private async Task CheckSavedGameDirAsync()
    {
        int generation = ++_gameDirGeneration;
        string saved = _access.Current.GameDir.Trim();
        if (saved.Length == 0)
        {
            SetScanStatus(string.Empty);
            return;
        }
        if (!Directory.Exists(saved))
        {
            SetScanStatus(_loc("gameDirStatusMissing"), StatusTone.Warning);
            return;
        }

        GameDirectoryProbe probe;
        try
        {
            probe = await Task.Run(() => LauncherGameDirProbe.Inspect(saved)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _gameDirGeneration)
                SetScanStatus(error.Message, StatusTone.Warning);
            return;
        }
        if (generation != _gameDirGeneration || !IsLoaded)
            return;

        string exe = LauncherGameAssets.ScarlettExecutable;
        switch (probe.State)
        {
            case GameDirectoryState.ExeMissing:
                SetScanStatus(string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckExeMissing"), exe),
                    StatusTone.Warning);
                return;
            case GameDirectoryState.Ambiguous:
                SetScanStatus(string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckAmbiguous"), exe, saved),
                    StatusTone.Warning);
                return;
            case GameDirectoryState.Nested:
                SetScanStatus(string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckNestedHint"),
                        exe, probe.NestedDirectory),
                    StatusTone.Warning);
                return;
            case GameDirectoryState.Ready:
                SetScanStatus(ComposeDirectoryStatus(string.Format(CultureInfo.CurrentCulture,
                        _loc("gameDirCheckReady"), Path.GetFileName(probe.Executable)), probe),
                    probe.HasStructureWarning ? StatusTone.Warning : StatusTone.Success);
                return;
        }
    }

    /// <summary>在「找到了主程序」这句后面补一条结构提醒；结构没问题时原样返回。</summary>
    private string ComposeDirectoryStatus(string text, GameDirectoryProbe probe)
    {
        string prefix = text == string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckReady"),
            Path.GetFileName(probe.Executable)) ? string.Empty : text + "\n";
        if (probe.ArchiveDirectory.Length > 0)
            return prefix + string.Format(CultureInfo.CurrentCulture,
                _loc("gameDirCheckArchivesElsewhere"), probe.ArchiveDirectory);
        if (probe.MissingArchives.Count > 0)
            return prefix + string.Format(CultureInfo.CurrentCulture,
                _loc("gameDirCheckArchivesMissing"), probe.MissingArchives.Count, probe.MissingArchives[0]);
        return text;
    }

    /// <summary>ScanStatus 的统一出口：文案 + 语气色（检查通过走成功色，检查没过走警示色）。</summary>
    private void SetScanStatus(string text, StatusTone tone = StatusTone.None)
    {
        bool ready = tone == StatusTone.Success && text.Equals(
            string.Format(CultureInfo.CurrentCulture, _loc("gameDirCheckReady"), LauncherGameAssets.ScarlettExecutable),
            StringComparison.OrdinalIgnoreCase);
        GameCheckBadge.Visibility = tone == StatusTone.Success ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(GameCheckBadge, text);
        ScanStatus.Visibility = text.Length == 0 || ready ? Visibility.Collapsed : Visibility.Visible;
        ScanStatus.Text = text;
        ScanStatus.Foreground = tone switch
        {
            StatusTone.Success => StatusBrush("SystemFillColorSuccessBrush"),
            StatusTone.Warning => (Brush)Resources["PaneAccentBrush"],
            _ => StatusBrush(string.Empty),
        };
    }

    /// <summary>取系统语义色；取不到时退回面板的弱化色，保证文字仍然可读。</summary>
    private Brush StatusBrush(string key)
    {
        if (key.Length > 0 && Application.Current is { } app
            && app.Resources.TryGetValue(key, out object? value) && value is Brush brush)
            return brush;
        return (Brush)Resources["PaneMutedBrush"];
    }

    private void PortsDirBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA))
            return;
        args.Handled = true;
        PortsDirBox_LostFocus(sender, new RoutedEventArgs());
    }

    private void PortsDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 没选游戏目录时这一项是禁用的：值本来就是空，别去建目录、也别报错。
        if (_loading || !_access.Current.HasGameDirectory)
            return;
        string cleaned = (PortsDirBox.Text ?? string.Empty).Trim();
        if (Path.IsPathFullyQualified(cleaned) && DownloadPackageCache.Overlaps(cleaned))
        {
            DownloadsMessage("gameDirDownloadsConflict");
            return;
        }
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                SetScanStatus(error.Message, StatusTone.Warning);
                return;
            }
        }
        if (!CommitDirectoryEdit(s => s.DeployRoot = cleaned, s => PortsDirBox.Text = s.DeployRoot)) return;
        UpdateStorageAvailability();
        UpdateDetected();
    }

    private async void PortsBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickCurrentFolderAsync(PortsDirBox);
        if (picked is null)
            return;
        PortsDirBox.Text = picked;
        PortsDirBox_LostFocus(PortsDirBox, new RoutedEventArgs());
    }

    private void ShaderDirBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA))
            return;
        args.Handled = true;
        ShaderDirBox_LostFocus(sender, new RoutedEventArgs());
    }

    private void ShaderDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 同上：没选游戏目录时这一项是禁用的，空值是正常状态，不建目录也不报错。
        if (_loading || !_access.Current.HasGameDirectory)
            return;
        string cleaned = (ShaderDirBox.Text ?? string.Empty).Trim();
        if (Path.IsPathFullyQualified(cleaned) && DownloadPackageCache.Overlaps(cleaned))
        {
            DownloadsMessage("gameDirDownloadsConflict");
            return;
        }
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                SetScanStatus(error.Message, StatusTone.Warning);
                return;
            }
        }
        if (!CommitDirectoryEdit(s =>
        {
            if (!string.Equals(s.ShaderRoot, cleaned, StringComparison.OrdinalIgnoreCase))
                s.ResetCacheProgress();
            s.ShaderRoot = cleaned;
        }, s => ShaderDirBox.Text = s.ShaderRoot)) return;
        UpdateStorageAvailability();
        UpdateCacheSize();
    }

    private async void ShaderBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickCurrentFolderAsync(ShaderDirBox);
        if (picked is null)
            return;
        ShaderDirBox.Text = picked;
        ShaderDirBox_LostFocus(ShaderDirBox, new RoutedEventArgs());
    }

    private void PortsOpen_Click(object sender, RoutedEventArgs args) => OpenDirectory(PortsDirBox.Text);

    private void ShaderOpen_Click(object sender, RoutedEventArgs args) => OpenDirectory(ShaderDirBox.Text);

    private async void DataDirBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is not null)
            DataDirBox.Text = picked;
    }

    private bool _migratingData;

    private string DataDirTextOr(string key, string zh, string hant, string en, string ja)
    {
        string value = _loc(key);
        if (!string.Equals(value, key, StringComparison.Ordinal))
            return value;
        string lang = string.IsNullOrWhiteSpace(_access.Current.Ui.Language)
            ? CultureInfo.CurrentUICulture.Name
            : _access.Current.Ui.Language;
        if (lang.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return en;
        if (lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return ja;
        if (lang.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
            || lang.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
            || lang.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)) return hant;
        return zh;
    }

    private async void DataDirApply_Click(object sender, RoutedEventArgs args)
    {
        if (_migratingData || _analyzing || _cacheClearing || _managingDownloads)
            return;
        string target = (DataDirBox.Text ?? string.Empty).Trim();
        if (target.Length == 0)
        {
            DataDirHint.Text = _loc("gameDirDataEmpty");
            return;
        }
        string current = LauncherPaths.DataDir;
        bool restoringDefault;
        try
        {
            static string NormalizeDirectory(string path) =>
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

            string normalizedTarget = NormalizeDirectory(target);
            bool sameTarget = string.Equals(normalizedTarget, NormalizeDirectory(current), StringComparison.OrdinalIgnoreCase);
            restoringDefault = string.Equals(normalizedTarget, NormalizeDirectory(LauncherPaths.DefaultDataDir), StringComparison.OrdinalIgnoreCase)
                && LauncherPaths.Origin != LauncherPaths.DataDirOrigin.Environment
                && (!sameTarget || LauncherPaths.ConfiguredDataDir.Length > 0 || LauncherPaths.DataDirWarning is not null);
            if (sameTarget && !restoringDefault)
            {
                DataDirHint.Text = _loc("gameDirDataSame");
                return;
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            DataDirBox.Text = current;
            DataDirHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDataFailed"), error.Message);
            return;
        }

        if (XamlRoot is not { } root)
            return;

        _migratingData = true;
        try
        {
            var theme = StorageDialogTheme();
            string body = string.Format(CultureInfo.CurrentCulture,
                DataDirTextOr("gameDirDataConfirmFormat",
                    "将把启动器设置和本地记录复制到以下目录：\n{0}\n\n迁移在后台进行，重启启动器后生效，原目录会保留（可确认无误后自行删除）。",
                    "將把啟動器設定與本機記錄複製到以下目錄：\n{0}\n\n遷移會在背景進行，重新啟動啟動器後生效，原目錄會保留（確認無誤後可自行刪除）。",
                    "Launcher settings and local records will be copied to:\n{0}\n\nMigration runs in the background and takes effect after restarting the launcher. The old folder is kept.",
                    "ランチャーの設定とローカル記録を次のフォルダーへコピーします：\n{0}\n\n移行はバックグラウンドで行われ、再起動後に有効になります。元のフォルダーは残ります。"),
                target);
            var dialog = LauncherDialog.Create(
                root,
                theme,
                _loc("gameDirDataTitle"),
                LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
                primaryButtonText: _loc("gameDirDataApply"),
                closeButtonText: _loc("cancel"),
                defaultButton: ContentDialogButton.Close);
            var choice = await LauncherDialog.ShowSerializedAsync(dialog, "storage");
            if (choice != ContentDialogResult.Primary)
                return;

            using var lease = _deployment.TryEnter();
            if (lease is null || StorageInUse?.Invoke() == true)
            {
                DataDirHint.Text = _loc("shaderCleanupBusy");
                return;
            }

            DataDirBox.IsEnabled = DataDirBrowseButton.IsEnabled = DataDirApplyButton.IsEnabled = false;
            StorageAnalysisButton.IsEnabled = false;
            DataDirHint.Text = DataDirTextOr("gameDirDataMigrating",
                "正在迁移数据…", "正在遷移資料…", "Migrating data…", "データを移行中…");
            try
            {
                int copied = await Task.Run(() => LauncherPaths.MigrateData(target)).ConfigureAwait(true);
                if (copied < 0)
                {
                    DataDirBox.Text = current;
                    DataDirHint.Text = string.Format(CultureInfo.CurrentCulture,
                        _loc("gameDirDataFailed"), LauncherPaths.DataDirWarning ?? _loc("gameDirDataSame"));
                    return;
                }
                DataDirHint.Text = restoringDefault
                    ? _loc("gameDirDataRestored")
                    : string.Format(CultureInfo.CurrentCulture, _loc("gameDirDataMigrated"), copied);
                DataDirBox.Text = LauncherPaths.DataDir;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or InvalidOperationException or NotSupportedException)
            {
                // A failed probe or validation must never make the pending target
                // look like the active data directory.
                DataDirBox.Text = current;
                DataDirHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDataFailed"), error.Message);
            }
            UpdateStorageAvailability();
        }
        finally
        {
            _migratingData = false;
            DataDirBox.IsEnabled = DataDirBrowseButton.IsEnabled = DataDirApplyButton.IsEnabled = true;
            StorageAnalysisButton.IsEnabled = !_cacheClearing && !_managingDownloads && !_analyzing;
        }
    }
    private void Reveal_Click(object sender, RoutedEventArgs args)
    {
        string dir = _access.Current.GameDir;
        if (dir.Length > 0 && Directory.Exists(dir))
            LauncherPaths.RevealInExplorer(dir);
    }

    private void OpenData_Click(object sender, RoutedEventArgs args) => LauncherPaths.RevealInExplorer(LauncherPaths.DataDir);

    private static void OpenDirectory(string? value)
    {
        string path = (value ?? string.Empty).Trim();
        if (path.Length > 0 && Directory.Exists(path))
            LauncherPaths.RevealInExplorer(path);
    }

    private async void Scan_Click(object sender, RoutedEventArgs args)
    {
        if (_scanCancellation is not null)
        {
            _scanCancellation.Cancel();
            return;
        }

        _gameDirGeneration++;
        _scanCancellation = new CancellationTokenSource();
        ScanButton.Content = _loc("gameDirScanCancel");
        ScanProgress.Visibility = Visibility.Visible;
        SetScanStatus(_loc("gameDirScanRunning"));
        DetectedList.Children.Clear();
        DetectedList.Visibility = Visibility.Collapsed;
        var token = _scanCancellation.Token;

        try
        {
            var result = await Task.Run(() => LauncherScan.FindGameDirs(2, 6000, TimeSpan.FromSeconds(20), null, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                SetScanStatus(_loc("gameDirScanCancelled"));
                return;
            }

            if (result.Found.Count == 0)
            {
                SetScanStatus(result.TimedOut ? _loc("gameDirScanTimeout") : _loc("gameDirScanEmpty"));
                return;
            }

            SetScanStatus(string.Format(_loc("gameDirScanFound"), result.Found.Count));
            DetectedList.Visibility = Visibility.Visible;
            foreach (string dir in result.Found.Take(20))
            {
                var button = new Button
                {
                    Content = dir,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    MinHeight = 32,
                    Padding = new Thickness(10, 4, 10, 4),
                };
                RegisterButtonCorners(button);
                AutomationProperties.SetAutomationId(button, $"GameDirectoryScanResult{DetectedList.Children.Count}");
                button.Click += (_, _) =>
                {
                    GameDirBox.Text = dir;
                    _ = ApplyGameDirAsync(dir);
                };
                DetectedList.Children.Add(button);
            }
            LauncherCornerStyle.Sweep(DetectedList);
        }
        catch (OperationCanceledException)
        {
            SetScanStatus(_loc("gameDirScanCancelled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetScanStatus(error.Message, StatusTone.Warning);
        }
        finally
        {
            _scanCancellation.Dispose();
            _scanCancellation = null;
            ScanButton.Content = _loc("gameDirScan");
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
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
