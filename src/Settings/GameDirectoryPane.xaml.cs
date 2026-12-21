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
    private Storyboard? _entranceStoryboard;

    private LauncherText? _text;
    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    internal Func<Task<string>>? ClearShadersAsync { get; set; }
    private bool _cacheClearing;

    internal void SetCleanupBusy(bool busy)
    {
        _cacheClearing = busy;
        ClearCacheButton.IsEnabled = !busy;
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

    public GameDirectoryPane()
    {
        InitializeComponent();
        // 仅在实际可见时刷新，避免设置面板隐藏时在启动首帧就遍历数十万着色器缓存文件。
        Loaded += (_, _) =>
        {
            if (Visibility == Visibility.Visible)
                Refresh();
        };
        Unloaded += (_, _) =>
        {
            _cacheSizeGeneration++;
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
        _text = text;
        _loc = text.Get;
        DetectTitle.Text = _loc("gameDirDetectTitle");
        DetectHint.Text = _loc("gameDirDetectHint");
        BrowseButton.Content = _loc("gameDirBrowse");
        ScanButton.Content = _loc("gameDirScan");
        RevealButton.Content = _loc("gameDirOpen");
        StorageTitle.Text = _loc("gameDirStorageTitle");
        RepoDirHint.Text = _loc("gameDirDefaultHint");
        ShaderDirHint.Text = _loc("gameDirDefaultHint");
        PortsBrowseButton.Content = _loc("gameDirBrowse");
        PortsOpenButton.Content = _loc("gameDirOpen");
        RepoDirLabel.Text = _loc("gameDirRepoLabel");
        ShaderDirLabel.Text = _loc("gameDirShaderLabel");
        VersionIsolationToggle.Header = _loc("gameDirVersionIsolation");
        VersionIsolationToggle.OnContent = _loc("gameDirVersionIsolationOn");
        VersionIsolationToggle.OffContent = _loc("gameDirVersionIsolationOff");
        ClearCacheButton.Content = _loc("precompileClearCache");
        AutoPruneShadersToggle.Header = _loc("gameDirAutoPruneShaders");
        AutoPruneShadersToggle.OnContent = _loc("gameDirAutoPruneOn");
        AutoPruneShadersToggle.OffContent = _loc("gameDirAutoPruneOff");
        AutoPruneLimitLabel.Text = _loc("gameDirAutoPruneLimitLabel");
        DownloadsTitle.Text = _loc("gameDirDownloadsTitle");
        DownloadsHint.Text = _loc("gameDirDownloadsHint");
        DownloadsMove.Content = _loc("gameDirDownloadsMove");
        DownloadsReset.Content = _loc("gameDirDownloadsReset");
        DownloadsClear.Content = DownloadsConfirm.Content = _loc("gameDirDownloadsClear");
        DownloadsClearNotice.Text = _loc("gameDirDownloadsConfirm");
        AutomationProperties.SetName(DownloadsPath, DownloadsTitle.Text);
        DataDirLabel.Text = _loc("gameDirDataLabel");
        DataDirHint.Text = _loc("gameDirDataHint");
        ShaderBrowseButton.Content = _loc("gameDirBrowse");
        ShaderOpenButton.Content = _loc("gameDirOpen");
        DataDirBrowseButton.Content = _loc("gameDirBrowse");
        OpenDataButton.Content = _loc("gameDirOpen");
        DataDirApplyButton.Content = _loc("gameDirDataApply");
        PortsDirBox.PlaceholderText = _loc("gameDirRepoPlaceholder");
        ShaderDirBox.PlaceholderText = _loc("gameDirShaderPlaceholder");
        AutomationProperties.SetName(GameDirBox, DetectTitle.Text);
        AutomationProperties.SetName(PortsDirBox, StorageTitle.Text);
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
        AutomationProperties.SetName(VersionIsolationToggle, VersionIsolationToggle.Header?.ToString() ?? string.Empty);
        AutomationProperties.SetName(AutoPruneShadersToggle, AutoPruneShadersToggle.Header?.ToString() ?? string.Empty);
        AutomationProperties.SetName(AutoPruneLimitBox, $"{AutoPruneLimitLabel.Text} (GB)");
        // Refresh 里会按新语言把已保存目录的检查结果重算一次（页面可见时）。
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [GameDirBox, BrowseButton, RevealButton, ScanButton, PortsDirBox, PortsBrowseButton,
            PortsOpenButton, ShaderDirBox, ShaderBrowseButton, ShaderOpenButton, VersionIsolationToggle, ClearCacheButton,
            AutoPruneShadersToggle, AutoPruneLimitBox, DownloadsPath, DownloadsMove, DownloadsClear, DownloadsReset,
            DataDirBox, DataDirBrowseButton, OpenDataButton, DataDirApplyButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        _loading = true;
        GameDirBox.Text = settings.GameDir;
        PortsDirBox.Text = settings.DeployRoot;
        ShaderDirBox.Text = settings.ShaderRoot;
        VersionIsolationToggle.IsOn = settings.Precompile.CacheMode == "perPort";
        AutoPruneShadersToggle.IsOn = settings.Precompile.AutoPruneCache;
        int limitGb = Math.Clamp(settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : settings.Precompile.AutoPruneMaxGb, 1, 200);
        AutoPruneLimitBox.Value = limitGb;
        DataDirBox.Text = LauncherPaths.DataDir;
        _loading = false;
        UpdateAutoPruneUi(limitGb);
        UpdateStorageAvailability();
        UpdateDetected();
        UpdateCacheSize();
        _ = RefreshDownloadsAsync();
        // 每次真正显示目录页（打开设置 / 导航回来 / 换语言）都把已保存的目录复检一遍：
        // 目录被移动、主程序被删、归档被解到别的层，都该在这里看到，而不是等点了启动才发现。
        // 落盘流程自己会写检查结果，用 _applyingGameDir 防止一次操作出两套文案。
        if (!_applyingGameDir && IsLoaded && Visibility == Visibility.Visible)
            _ = CheckSavedGameDirAsync();
    }

    /// <summary>
    /// 「仓库位置 / 着色器位置」只有在选过游戏目录之后才有意义：没选时两项灰掉、不可编辑，
    /// 占位文字也换成「尚未设置」，免得看着像已经有一份默认路径（那两份默认位置是从游戏目录
    /// 推出来的，见 <see cref="LauncherSettings.DefaultDeployRootFor"/> / DefaultShaderRootFor）。
    /// </summary>
    private void UpdateStorageAvailability()
    {
        bool chosen = LauncherRuntime.HasGameDirectory;
        string unset = _loc("gameDirStatusUnset");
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
        string dir = LauncherPrecompile.ResolveCacheDir(LauncherRuntime.Settings);
        int generation = ++_cacheSizeGeneration;
        CacheSizeValue.Text = $"{dir} · …";
        ClearCacheButton.IsEnabled = !_cacheClearing;
        if (!IsLoaded || Visibility != Visibility.Visible)
            return;
        _ = MeasureCacheSizeAsync(dir, generation);
    }

    private async Task MeasureCacheSizeAsync(string dir, int generation)
    {
        long bytes;
        try
        {
            bytes = await Task.Run(() => Directory.Exists(dir) ? LauncherPaths.DirSize(dir) : 0)
                .ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _cacheSizeGeneration)
                CacheSizeValue.Text = dir;
            return;
        }

        if (generation != _cacheSizeGeneration)
            return;
        CacheSizeValue.Text = $"{dir} · {LauncherPaths.FormatBytes(bytes)}";
    }

    private void VersionIsolation_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        var settings = LauncherRuntime.Settings;
        string mode = VersionIsolationToggle.IsOn ? "perPort" : "shared";
        if (mode == settings.Precompile.CacheMode)
            return;
        settings.Precompile.CacheMode = mode;
        settings.ResetCacheProgress();
        LauncherRuntime.Save();
        UpdateCacheSize();
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs args)
    {
        if (_cacheClearing || ClearShadersAsync is null)
            return;
        CacheStatus.Text = _loc("precompileClearing");
        CacheStatus.Text = await ClearShadersAsync();
    }

    private bool _managingDownloads;
    private int _downloadsGeneration;

    private void DownloadsMessage(string key)
    {
        DownloadsStatus.Text = _loc(key);
        DownloadsStatus.Visibility = Visibility.Visible;
    }

    private async Task RefreshDownloadsAsync()
    {
        if (!IsLoaded || Visibility != Visibility.Visible || _managingDownloads) return;
        int generation = ++_downloadsGeneration;
        DownloadsStatus.Visibility = Visibility.Collapsed;
        DownloadsUsage.Text = "…";
        try
        {
            var data = await Task.Run(() => (DownloadPackageCache.Location, Usage: DownloadPackageCache.Measure()));
            if (generation != _downloadsGeneration) return;
            DownloadsPath.Text = data.Location;
            ToolTipService.SetToolTip(DownloadsPath, data.Location);
            DownloadsUsage.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDownloadsUsage"),
                data.Usage.Count, LauncherPaths.FormatBytes(data.Usage.Bytes));
            if (data.Usage.EarliestExpiry is DateTime expiry)
                DownloadsUsage.Text += " · " + string.Format(CultureInfo.CurrentCulture, _loc("gameDirDownloadsExpiry"),
                    expiry.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
            DownloadsClear.IsEnabled = data.Usage.Count > 0;
            DownloadsReset.IsEnabled = !data.Location.Equals(DownloadPackageCache.DefaultRoot,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _downloadsGeneration) DownloadsUsage.Text = _loc("gameDirDownloadsFailure");
        }
    }

    private async Task ManageDownloadsAsync(Func<Task<bool>> operation)
    {
        if (_managingDownloads) return;
        _managingDownloads = true;
        _downloadsGeneration++;
        DownloadsMove.IsEnabled = DownloadsReset.IsEnabled = DownloadsClear.IsEnabled = false;
        DownloadsMessage("gameDirDownloadsWorking");
        bool done;
        try { done = await Task.Run(operation); }
        finally
        {
            _managingDownloads = false;
            DownloadsMove.IsEnabled = DownloadsReset.IsEnabled = DownloadsClear.IsEnabled = true;
        }
        await RefreshDownloadsAsync();
        DownloadsMessage(done ? "gameDirDownloadsDone" : "gameDirDownloadsFailure");
    }

    private async void DownloadsMove_Click(object sender, RoutedEventArgs args)
    {
        if (await PickFolderAsync() is not { } folder) return;
        var settings = LauncherRuntime.Settings;
        if (!DownloadPackageCache.CanChoose(folder, settings.EffectivePortsDir, settings.EffectiveShaderDir))
        {
            DownloadsMessage("gameDirDownloadsConflict");
            return;
        }
        await ManageDownloadsAsync(() => DownloadPackageCache.MoveAsync(folder));
    }

    private async void DownloadsReset_Click(object sender, RoutedEventArgs args) =>
        await ManageDownloadsAsync(() => DownloadPackageCache.MoveAsync(null));

    private async void DownloadsConfirm_Click(object sender, RoutedEventArgs args)
    {
        DownloadsClearFlyout.Hide();
        await ManageDownloadsAsync(() => Task.FromResult(DownloadPackageCache.Clean(all: true)));
    }

    private void UpdateAutoPruneUi(int limitGb)
    {
        AutoPruneLimitBox.IsEnabled = AutoPruneShadersToggle.IsOn;
        AutoPruneHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirAutoPruneHint"), limitGb);
    }

    private void AutoPruneShaders_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        var precompile = LauncherRuntime.Settings.Precompile;
        precompile.AutoPruneCache = AutoPruneShadersToggle.IsOn;
        int limitGb = Math.Clamp(precompile.AutoPruneMaxGb <= 0 ? 10 : precompile.AutoPruneMaxGb, 1, 200);
        precompile.AutoPruneMaxGb = limitGb;
        LauncherRuntime.Save();
        UpdateAutoPruneUi(limitGb);
    }

    private void AutoPruneLimit_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading)
            return;
        if (double.IsNaN(args.NewValue) || !double.IsFinite(args.NewValue))
        {
            int fallback = Math.Clamp(LauncherRuntime.Settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : LauncherRuntime.Settings.Precompile.AutoPruneMaxGb, 1, 200);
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
        var precompile = LauncherRuntime.Settings.Precompile;
        if (precompile.AutoPruneMaxGb != clamped)
        {
            precompile.AutoPruneMaxGb = clamped;
            LauncherRuntime.Save();
        }
        UpdateAutoPruneUi(clamped);
    }

    private void UpdateDetected()
    {
        DetectedList.Children.Clear();
        var settings = LauncherRuntime.Settings;
        var others = settings.Installed.Values
            .Where(entry => entry.PortDir.Length > 0 && Directory.Exists(entry.PortDir))
            .OrderBy(entry => entry.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (others.Count == 0)
        {
            DetectedList.Visibility = Visibility.Collapsed;
            return;
        }

        DetectedList.Visibility = Visibility.Visible;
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
            string dir = entry.PortDir;
            reveal.Click += (_, _) => LauncherPaths.RevealInExplorer(dir);
            Grid.SetColumn(reveal, 1);
            row.Children.Add(label);
            row.Children.Add(reveal);
            DetectedList.Children.Add(row);
        }
    }

    private async void Browse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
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
    /// 落盘 + 回填默认存储位置仍然只走 <see cref="LauncherRuntime.SelectGameDirectory"/> 一个入口。
    /// </summary>
    private async Task ApplyGameDirAsync(string value)
    {
        if (_loading)
            return;
        int generation = ++_gameDirGeneration;
        string cleaned = (value ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            // 清空选择：目录本身清掉，已经填过的存储位置沿用老规则（不清空）。
            LauncherRuntime.SelectGameDirectory(string.Empty);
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
        GameDirectoryProbe probe;
        try
        {
            probe = await Task.Run(() => LauncherGameDirProbe.Inspect(cleaned)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _gameDirGeneration)
                SetScanStatus(error.Message, StatusTone.Warning);
            return;
        }
        if (generation != _gameDirGeneration)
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
                LauncherRuntime.SelectGameDirectory(probe.NestedDirectory);
                RefreshAfterGameDirChange();
                SetScanStatus(ComposeDirectoryStatus(string.Format(CultureInfo.CurrentCulture,
                        _loc("gameDirCheckNested"), Path.GetFileName(probe.Executable), probe.NestedDirectory), probe),
                    probe.HasStructureWarning ? StatusTone.Warning : StatusTone.Success);
                return;

            case GameDirectoryState.Ready:
                LauncherRuntime.SelectGameDirectory(cleaned);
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
        string saved = LauncherRuntime.Settings.GameDir.Trim();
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
        if (probe.ArchiveDirectory.Length > 0)
            return text + "\n" + string.Format(CultureInfo.CurrentCulture,
                _loc("gameDirCheckArchivesElsewhere"), probe.ArchiveDirectory);
        if (probe.MissingArchives.Count > 0)
            return text + "\n" + string.Format(CultureInfo.CurrentCulture,
                _loc("gameDirCheckArchivesMissing"), probe.MissingArchives.Count, probe.MissingArchives[0]);
        return text;
    }

    /// <summary>ScanStatus 的统一出口：文案 + 语气色（检查通过走成功色，检查没过走警示色）。</summary>
    private void SetScanStatus(string text, StatusTone tone = StatusTone.None)
    {
        ScanStatus.Text = text;
        ScanStatus.Foreground = tone switch
        {
            StatusTone.Success => StatusBrush("SystemFillColorSuccessBrush"),
            StatusTone.Warning => StatusBrush("SystemFillColorCautionBrush"),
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

    private void PortsDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 没选游戏目录时这一项是禁用的：值本来就是空，别去建目录、也别报错。
        if (_loading || !LauncherRuntime.HasGameDirectory)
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
        LauncherRuntime.Settings.DeployRoot = cleaned;
        LauncherRuntime.Save();
        SetScanStatus(string.Empty);
        UpdateStorageAvailability();
        UpdateDetected();
    }

    private async void PortsBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        PortsDirBox.Text = picked;
        PortsDirBox_LostFocus(PortsDirBox, new RoutedEventArgs());
    }

    private void ShaderDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 同上：没选游戏目录时这一项是禁用的，空值是正常状态，不建目录也不报错。
        if (_loading || !LauncherRuntime.HasGameDirectory)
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
        var settings = LauncherRuntime.Settings;
        if (!string.Equals(settings.ShaderRoot, cleaned, StringComparison.OrdinalIgnoreCase))
            settings.ResetCacheProgress();
        settings.ShaderRoot = cleaned;
        LauncherRuntime.Save();
        SetScanStatus(string.Empty);
        UpdateStorageAvailability();
        UpdateCacheSize();
    }

    private async void ShaderBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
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

    private void DataDirApply_Click(object sender, RoutedEventArgs args)
    {
        string target = (DataDirBox.Text ?? string.Empty).Trim();
        if (target.Length == 0)
        {
            DataDirHint.Text = _loc("gameDirDataEmpty");
            return;
        }
        string current = LauncherPaths.DataDir;
        try
        {
            int copied = LauncherPaths.MigrateData(target);
            DataDirHint.Text = copied == 0
                ? _loc("gameDirDataSame")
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
    private void Reveal_Click(object sender, RoutedEventArgs args)
    {
        string dir = LauncherRuntime.Settings.GameDir;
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
                button.Click += (_, _) =>
                {
                    GameDirBox.Text = dir;
                    _ = ApplyGameDirAsync(dir);
                };
                DetectedList.Children.Add(button);
            }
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
