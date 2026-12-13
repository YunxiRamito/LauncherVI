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
        };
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
            AutoPruneShadersToggle, AutoPruneLimitBox, DataDirBox, DataDirBrowseButton, OpenDataButton, DataDirApplyButton];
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
        LauncherRuntime.Settings.Precompile.CacheMode = VersionIsolationToggle.IsOn ? "perPort" : "shared";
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
        ApplyGameDir(picked);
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
            ScanStatus.Text = error.Message;
            return null;
        }
    }

    private void GameDirBox_LostFocus(object sender, RoutedEventArgs args) => ApplyGameDir(GameDirBox.Text);

    /// <summary>
    /// 回车就落盘。以前只有 LostFocus 一个时机，输入路径后按回车不会保存，
    /// 重启后又被读回「未设置」，看着像是「明明设过」。
    /// </summary>
    private void GameDirBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA))
            return;
        args.Handled = true;
        ApplyGameDir(GameDirBox.Text);
    }

    private void ApplyGameDir(string value)
    {
        if (_loading)
            return;
        string cleaned = (value ?? string.Empty).Trim();
        if (cleaned.Length > 0 && !Directory.Exists(cleaned))
        {
            ScanStatus.Text = _loc("gameDirStatusMissing");
            return;
        }
        // 落盘 + 回填默认存储位置都走同一个入口：选了目录就把「仓库位置 / 着色器位置」里
        // 还没设过的两项定位到游戏目录下（用户改过的不动），然后整页刷新一次把新值显示出来。
        LauncherRuntime.SelectGameDirectory(cleaned);
        ScanStatus.Text = string.Empty;
        Refresh();
    }

    private void PortsDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 没选游戏目录时这一项是禁用的：值本来就是空，别去建目录、也别报错。
        if (_loading || !LauncherRuntime.HasGameDirectory)
            return;
        string cleaned = (PortsDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                ScanStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.DeployRoot = cleaned;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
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
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                ScanStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.ShaderRoot = cleaned;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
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
        ScanStatus.Text = _loc("gameDirScanRunning");
        DetectedList.Children.Clear();
        DetectedList.Visibility = Visibility.Collapsed;
        var token = _scanCancellation.Token;

        try
        {
            var result = await Task.Run(() => LauncherScan.FindGameDirs(2, 6000, TimeSpan.FromSeconds(20), null, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                ScanStatus.Text = _loc("gameDirScanCancelled");
                return;
            }

            if (result.Found.Count == 0)
            {
                ScanStatus.Text = result.TimedOut ? _loc("gameDirScanTimeout") : _loc("gameDirScanEmpty");
                return;
            }

            ScanStatus.Text = string.Format(_loc("gameDirScanFound"), result.Found.Count);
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
                    ApplyGameDir(dir);
                };
                DetectedList.Children.Add(button);
            }
        }
        catch (OperationCanceledException)
        {
            ScanStatus.Text = _loc("gameDirScanCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ScanStatus.Text = error.Message;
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
