using System.Globalization;
using System.IO;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Precompile settings：运行端口自带的着色器 / 管线预热，并查看它启动的任务。
/// 缓存位置与清理策略已经合并到「目录」页，这里只显示缓存路径，避免两处各配一份。
/// </summary>
public sealed partial class PrecompilePane : UserControl
{
    private Storyboard? _entranceStoryboard;
    internal Func<Task<string>>? ClearShadersAsync { get; set; }
    internal event EventHandler? ManageStorageRequested;
    internal bool CleaningShaders { get; private set; }
    private string _currentCachePath = string.Empty;

    internal void SetCleanupBusy(bool busy)
    {
        CleaningShaders = busy;
        ClearShadersButton.IsEnabled = !busy && _job is null;
        if (busy)
            RunButton.IsEnabled = false;
        else
            UpdateSupport();
    }

    private string PrecompileTextOr(string key, string zh, string hant, string en, string ja)
    {
        string value = _loc(key);
        if (!string.Equals(value, key, StringComparison.Ordinal))
            return value;
        return _locale switch
        {
            "zh-TW" or "zh-Hant" => hant,
            "en" => en,
            "ja" => ja,
            _ => zh,
        };
    }

    private LauncherDialogTheme PrecompileDialogTheme() =>
        LauncherDialogTheme.FromBrushes((Brush)Resources["PaneCardBrush"], (Brush)Resources["PaneLineBrush"],
            (Brush)Resources["PaneTextBrush"], (Brush)Resources["PaneTextBrush"],
            (Brush)Resources["PaneMutedBrush"], (Brush)Resources["PaneAccentBrush"],
            LauncherDialogTheme.RoundedFromResources());

    private async void ClearShaders_Click(object sender, RoutedEventArgs args)
    {
        if (ClearShadersAsync is null || CleaningShaders || _job is not null)
            return;
        if (XamlRoot is { } root)
        {
            var settings = LauncherRuntime.Settings;
            bool perPort = settings.Precompile.CacheMode == "perPort";
            string repo = settings.Ui.SelectedRepo;
            string dir = repo.Length > 0 && repo != LauncherLocalRepository.Id
                ? LauncherPrecompile.PortCacheDir(settings, repo)
                : LauncherPrecompile.ResolveCacheDir(settings);
            int affectedCount = perPort ? 1 : Math.Max(1, settings.Installed.Count);
            string scopeDesc = perPort
                ? PrecompileTextOr("shaderCleanupScopePerPort",
                    "当前为「仅当前版本独立缓存」模式，清理后仅当前版本下次启动需要重新编译着色器，不影响其他已装版本。",
                    "目前為「僅目前版本獨立快取」模式，清理後僅目前版本下次啟動需要重新編譯著色器，不影響其他已裝版本。",
                    "Cache mode is per-version isolated. Only the current version will need to recompile shaders; other installed versions are unaffected.",
                    "現在は「バージョン別キャッシュ」モードです。現在のバージョンのみ再コンパイルが必要になり、他のバージョンには影響しません。")
                : string.Format(CultureInfo.CurrentCulture, PrecompileTextOr("shaderCleanupScopeSharedFormat",
                    "当前为「全局共享缓存」模式，清理将波及所有共用此目录的已安装版本（当前共 {0} 个已装仓库），下次启动均需重新编译着色器。",
                    "目前為「全域共用快取」模式，清理將波及所有共用此目錄的已安裝版本（目前共 {0} 個已裝倉庫），下次啟動皆需重新編譯著色器。",
                    "Cache mode is globally shared. Clearing affects all installed versions sharing this folder ({0} installed repositories); each will need to recompile shaders.",
                    "現在は「グローバル共有キャッシュ」モードです。このフォルダーを共有するすべての導入済みバージョン（{0} 件）に影響し、次回起動時に再コンパイルが必要です。"),
                    affectedCount);
            var theme = PrecompileDialogTheme();
            var dialog = LauncherDialog.Create(
                root,
                theme,
                _loc("precompileClearCache"),
                LauncherDialog.Scroll(LauncherDialog.Text($"{scopeDesc}\n\n{dir}", theme)),
                primaryButtonText: PrecompileTextOr("shaderCleanupContinue", "继续清理", "繼續清理", "Continue", "続行"),
                closeButtonText: _loc("cancel"),
                defaultButton: ContentDialogButton.Close);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "precompile") != ContentDialogResult.Primary)
                return;
        }
        CleanupStatus.Visibility = Visibility.Visible;
        CleanupStatus.Text = _loc("precompileClearing");
        CleanupStatus.Text = await ClearShadersAsync();
        if (CleanupStatus.Text.Length == 0)
            CleanupStatus.Visibility = Visibility.Collapsed;
    }

    private void OpenCacheDir_Click(object sender, RoutedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(_currentCachePath) && Directory.Exists(_currentCachePath))
        {
            LauncherPaths.RevealInExplorer(_currentCachePath);
            return;
        }
        CleanupStatus.Visibility = Visibility.Visible;
        CleanupStatus.Text = PrecompileTextOr("precompileCacheNotCreatedYet",
            "着色器缓存目录尚未生成，将在首次预编译或启动游戏后自动创建。",
            "著色器快取目錄尚未產生，將在首次預編譯或啟動遊戲後自動建立。",
            "Shader cache folder does not exist yet; it will be created on first precompile or launch.",
            "シェーダーキャッシュフォルダーはまだ作成されていません。初回プリコンパイルまたは起動時に自動生成されます。");
    }

    private void ManageCacheDir_Click(object sender, RoutedEventArgs args) =>
        ManageStorageRequested?.Invoke(this, EventArgs.Empty);

    private static readonly (string Key, string Value)[] Modes = LauncherOptionSets.PrecompileModes;

    private Func<string, string> _loc = key => key;
    private string _locale = "zh-CN";
    private bool _loading = true;
    private LauncherJob? _job;
    private CancellationTokenSource? _cancellation;
    private RepositoryCatalog? _catalog;
    private bool _fetchingCatalog;
    private CancellationTokenSource? _nvidiaProbeCts;
    private NvidiaProfileProbeResult _lastNvidiaProbe;
    private string _lastNvidiaRepo = string.Empty;
    private string _lastNvidiaExe = string.Empty;
    private string _lastNvidiaWorkdir = string.Empty;
    private bool _nvidiaApplying;

    public PrecompilePane()
    {
        InitializeComponent();
        // 设置面板启动时处于 Collapsed；仅在页面实际可见时再刷新，避免首帧 XAML Loaded 回调里无谓拉起探测子进程。
        Loaded += (_, _) =>
        {
            if (Visibility == Visibility.Visible)
                Refresh();
        };
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        _locale = text.Language switch
        {
            "zh-Hant" => "zh-TW",
            "en" => "en",
            "ja" => "ja",
            _ => "zh-CN",
        };
        ModeTitle.Text = _loc("precompileModeTitle");
        ModeHint.Text = _loc("precompileModeHint");
        AutomationProperties.SetName(OnLaunchToggle, ModeTitle.Text);
        AutomationProperties.SetLabeledBy(OnLaunchToggle, ModeTitle);
        ModeLabel.Text = _loc("precompileModeLabel");
        AutomationProperties.SetLabeledBy(ModeSelector, ModeLabel);
        JobsLabel.Text = _loc("precompileJobsLabel");
        AutomationProperties.SetLabeledBy(JobsBox, JobsLabel);
        AdvancedExpanderHeader.Text = PrecompileTextOr("precompileAdvancedHeading",
            "高级选项（线程数、附加参数与手动清理）", "進階選項（執行緒數、附加參數與手動清理）",
            "Advanced options (jobs, extra arguments & manual cleanup)", "詳細オプション（スレッド数・追加引数・手動クリア）");
        AutomationProperties.SetName(AdvancedExpander, AdvancedExpanderHeader.Text);
        RunTitle.Text = _loc("precompileRunTitle");
        RunHint.Text = _loc("precompileRunHint");
        RunButton.Content = _loc("precompileRun");
        ClearShadersButton.Content = _loc("precompileClearCache");
        OpenCacheDirButton.Content = PrecompileTextOr("precompileOpenCacheDir", "打开缓存目录", "開啟快取目錄", "Open cache folder", "キャッシュを開く");
        ManageCacheDirButton.Content = PrecompileTextOr("precompileManageCacheDir", "前往目录与存储", "前往目錄與儲存", "Storage & paths", "ストレージとパス");
        AutomationProperties.SetName(OpenCacheDirButton, OpenCacheDirButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(ManageCacheDirButton, ManageCacheDirButton.Content?.ToString() ?? string.Empty);
        ArgsTitle.Text = _loc("precompileArgsTitle");
        ArgsHint.Text = _loc("precompileArgsHint");
        NvidiaProfileTitle.Text = _loc("nvidiaProfileTitle");
        NvidiaProfileHint.Text = _loc("nvidiaProfileHint");
        NvidiaProfileBadgeText.Text = _loc("nvidiaProfileRecommendedBadge");
        NvidiaProfileApplyButton.Content = _loc("nvidiaProfileApplyAdmin");
        NvidiaProfileRecheckButton.Content = _loc("nvidiaProfileRecheck");
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ModeSelector.Items.Clear();
        foreach (var (key, value) in Modes)
            ModeSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        var cardColor = ((SolidColorBrush)surface).Color;
        bool isDark = LauncherDialogTheme.Luminance(cardColor) < 0.45;
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = cardColor;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;

        var successColor = ResolveSemanticColor("SystemFillColorSuccessBrush",
            isDark ? Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F) : Windows.UI.Color.FromArgb(0xFF, 0x0F, 0x7B, 0x0F));
        var cautionColor = ResolveSemanticColor("SystemFillColorCautionBrush",
            isDark ? Windows.UI.Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00) : Windows.UI.Color.FromArgb(0xFF, 0x9D, 0x5D, 0x00));
        var criticalColor = ResolveSemanticColor("SystemFillColorCriticalBrush",
            isDark ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4) : Windows.UI.Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C));
        ((SolidColorBrush)Resources["PaneSuccessBrush"]).Color = successColor;
        ((SolidColorBrush)Resources["PaneCautionBrush"]).Color = cautionColor;
        ((SolidColorBrush)Resources["PaneCautionBgBrush"]).Color =
            Windows.UI.Color.FromArgb(0x22, cautionColor.R, cautionColor.G, cautionColor.B);
        ((SolidColorBrush)Resources["PaneCriticalBrush"]).Color = criticalColor;
    }

    private static Windows.UI.Color ResolveSemanticColor(string resourceKey, Windows.UI.Color fallback) =>
        Application.Current.Resources.TryGetValue(resourceKey, out object? value)
            ? value switch
            {
                SolidColorBrush brush => brush.Color,
                Windows.UI.Color color => color,
                _ => fallback,
            }
            : fallback;

    private Brush SemanticBrush(string key) => (Brush)Resources[key];

    internal Control[] FocusStops()
    {
        var stops = new List<Control>
        {
            OnLaunchToggle, ModeSelector, ManageCacheDirButton, OpenCacheDirButton,
            RunButton, NvidiaProfileApplyButton, NvidiaProfileRecheckButton, AdvancedExpander,
        };
        if (AdvancedExpander.IsExpanded)
            stops.AddRange([JobsBox, ArgsBox, ClearShadersButton]);
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var precompile = settings.Precompile;
        _loading = true;
        OnLaunchToggle.IsOn = precompile.OnLaunch;
        SelectByValue(ModeSelector, precompile.Mode);
        JobsBox.Value = precompile.Jobs;
        ArgsBox.Text = string.Join(Environment.NewLine, precompile.ExtraArgs);
        _loading = false;
        string repo = settings.Ui.SelectedRepo;
        string cachePath = repo.Length > 0 && repo != LauncherLocalRepository.Id
            ? LauncherPrecompile.PortCacheDir(settings, repo)
            : LauncherPrecompile.ResolveCacheDir(settings);
        _currentCachePath = cachePath;
        string modeScope = _loc(settings.Precompile.CacheMode == "perPort"
            ? "gameDirVersionIsolationOn"
            : "gameDirVersionIsolationOff");
        CacheLocationHint.Text = $"{_loc("gameDirShaderLabel")}（{modeScope}）· {cachePath}";
        OpenCacheDirButton.IsEnabled = !string.IsNullOrWhiteSpace(cachePath);
        UpdateSupport();
        if (Visibility == Visibility.Visible)
            _ = RefreshNvidiaProfileAsync();
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private async Task EnsureCatalogAsync()
    {
        if (_fetchingCatalog || _catalog is not null)
            return;
        _catalog = LauncherRuntime.RepositoryCatalog;
        if (_catalog is not null)
        {
            UpdateSupport();
            return;
        }

        _fetchingCatalog = true;
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            _catalog = await downloader.FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _catalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            LauncherLog.Write("precompile", $"读取仓库目录失败：{error.Message}");
        }
        finally
        {
            _fetchingCatalog = false;
        }
        UpdateSupport();
    }

    private static InstalledPort? ResolveInstalled(LauncherSettings settings, string repo, LauncherAdapter? adapter)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is not null)
            return installed;

        // 兼容仅写入 launcher-builds.json 的下载记录。
        var builds = LauncherInstalledBuilds.Load()
            .Where(entry => string.Equals(entry.Repo, repo, StringComparison.OrdinalIgnoreCase)
                            && Directory.Exists(entry.Directory))
            .ToList();
        if (builds.Count == 0)
            return null;

        string wanted = settings.Ui.SelectedVersion;
        var picked = (wanted.Length > 0
                ? builds.FirstOrDefault(entry => string.Equals(entry.Version, wanted, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? builds[^1];

        return new InstalledPort
        {
            Repo = picked.Repo,
            PortDir = picked.Directory,
            Exe = picked.FileName,
            Version = picked.Version,
            DeployedAt = picked.InstalledAt,
            SizeBytes = picked.SizeBytes,
            AdapterId = adapter?.Id ?? string.Empty,
            Source = "repository",
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };
    }

    private RepositoryVersion? ResolveContractVersion(LauncherSettings settings, string repo, InstalledPort? installed,
        out RepositoryRecord? record)
    {
        _catalog = LauncherRuntime.RepositoryCatalog ?? _catalog;
        record = _catalog?.Find(repo);
        if (record is null)
            return null;

        string targetVersion = installed?.Version is { Length: > 0 } installedVer
            ? installedVer
            : settings.Ui.SelectedVersion;
        RepositoryVersion? match = targetVersion.Length > 0
            ? record.Versions.FirstOrDefault(item => string.Equals(item.Name, targetVersion, StringComparison.OrdinalIgnoreCase))
            : null;
        return match ?? record.LatestCompatible ?? record.Versions.FirstOrDefault();
    }

    private void UpdateSupport()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo))
        {
            SupportStatus.Foreground = SemanticBrush("PaneMutedBrush");
            SupportStatus.Text = _loc("precompileNoRepo");
            RunButton.IsEnabled = false;
            return;
        }

        if (repo == LauncherLocalRepository.Id)
        {
            SupportStatus.Foreground = SemanticBrush("PaneMutedBrush");
            SupportStatus.Text = _loc("precompileLocalUnsupported");
            RunButton.IsEnabled = false;
            return;
        }

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out var record);
        if (contractVersion is { IsLauncherCompatible: false })
        {
            SupportStatus.Foreground = SemanticBrush("PaneCautionBrush");
            SupportStatus.Text = contractVersion.LauncherRequirementLabel(_locale);
            RunButton.IsEnabled = false;
            return;
        }
        string displayName = record?.Title(_locale) ?? adapter?.Title ?? repo;

        bool contractSupported = contractVersion is { ShaderCache: { Supported: true, Precompile: not null } };
        bool contractExplicitUnsupported = contractVersion is not null && !contractVersion.ShaderCache.Supported;
        var adapterSupport = adapter is not null
            ? LauncherPrecompile.Support(adapter)
            : (Supported: false, Reason: string.Empty);
        bool supported = contractSupported || (contractVersion?.Requirement.AllowsLegacyFallback != false &&
            adapterSupport.Supported);

        if (!supported)
        {
            SupportStatus.Foreground = SemanticBrush("PaneMutedBrush");
            if (_catalog is null && !contractExplicitUnsupported)
            {
                SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileChecking"), displayName);
                RunButton.IsEnabled = false;
                _ = EnsureCatalogAsync();
                return;
            }

            SupportStatus.Text = adapter is not null && adapterSupport.Reason.Length > 0
                ? adapterSupport.Reason
                : string.Format(CultureInfo.CurrentCulture, _loc("precompileUnsupported"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        if (installed is null)
        {
            SupportStatus.Foreground = SemanticBrush("PaneMutedBrush");
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNotInstalled"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.GameDir))
        {
            SupportStatus.Foreground = SemanticBrush("PaneCautionBrush");
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNeedGameDir"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        SupportStatus.Foreground = SemanticBrush("PaneSuccessBrush");
        SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileSupported"), displayName);
        RunButton.IsEnabled = _job is null && !CleaningShaders;
    }

    private void OnLaunch_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.OnLaunch = OnLaunchToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (ModeSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Precompile.Mode = tag;
        LauncherRuntime.Save();
    }

    private void Jobs_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Precompile.Jobs = (int)Math.Clamp(args.NewValue, 0, 128);
        LauncherRuntime.Save();
    }

    private void Args_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.ExtraArgs = (ArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        LauncherRuntime.Save();
    }

    private async void Run_Click(object sender, RoutedEventArgs args)
    {
        if (_job is not null || CleaningShaders)
            return;

        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return;

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out _);
        if (installed is null)
            return;

        PrecompilePlan? contractPlan = null;
        string contractError = string.Empty;
        if (contractVersion is { ShaderCache: { Supported: true, Precompile: not null } })
        {
            contractPlan = LauncherLaunch.BuildContractPrecompilePlan(
                contractVersion, settings, installed, adapter, out contractError);
        }

        if (contractPlan is null && (contractVersion?.Requirement.AllowsLegacyFallback == false ||
            LauncherPortRegistry.IsNerrNative(repo, installed.Version)
            || adapter is null || !LauncherPrecompile.Support(adapter).Supported))
        {
            if (contractError.Length > 0)
            {
                MainWindow.ReportLaunchFailure("precompile", contractError, repo: repo, operation: "Manual");
                RunStatus.Text = contractError;
            }
            return;
        }

        _cancellation = new CancellationTokenSource();
        _job = LauncherRuntime.Jobs.Start("precompile", repo);
        ClearShadersButton.IsEnabled = false;
        CleanupStatus.Visibility = Visibility.Collapsed;
        RunButton.IsEnabled = false;
        RunProgress.Visibility = Visibility.Visible;
        RunProgress.Value = 0;
        RunStatus.Text = _loc("precompileRunning");

        var job = _job;
        job.Changed += changed => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed))
                return;
            var progress = changed.Snapshot().Progress;
            RunProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            RunStatus.Text = detail.Length > 0 ? $"{progress.Percent}% · {detail}" : _loc("precompileRunning");
        });

        var token = _cancellation.Token;
        var stageStartedAt = DateTime.UtcNow;
        string targetCacheDir = contractPlan is { CacheDir.Length: > 0 }
            ? contractPlan.CacheDir
            : LauncherPrecompile.PortCacheDir(settings, repo);
        bool completed = false;
        bool reported = false;
        try
        {
            var memSample = LauncherMemoryCleanup.ReadMemoryHeadroom();
            var memLevel = LauncherMemoryCleanup.EvaluateMemoryHeadroom(memSample);
            if (memLevel != MemoryHeadroomLevel.Healthy && memSample is { } mem)
            {
                string availPhys = LauncherMemoryCleanup.FormatGiB(mem.AvailablePhysicalBytes);
                string availCommit = LauncherMemoryCleanup.FormatGiB(mem.AvailablePageFileBytes);
                string formatKey = memLevel == MemoryHeadroomLevel.Critical
                    ? "memoryLowCriticalFormat"
                    : "memoryLowWarningFormat";
                string warning = string.Format(CultureInfo.CurrentCulture, _loc(formatKey), availPhys, availCommit);
                job.Log(warning, "warn");
                LauncherLog.Write("precompile",
                    $"Low memory headroom ({memLevel}) before manual precompile: availPhys={availPhys} GiB, availCommit={availCommit} GiB");
            }
            LauncherPipelineWarmup.MarkIncomplete(targetCacheDir,
                shaders: !settings.ShadersUsable(repo, installed.Version),
                pipelines: true);
            var precompileResult = contractPlan is not null
                ? await LauncherPrecompile.RunPlanAsync(job, contractPlan, token,
                    progress: null, showConsole: settings.Ui.LogMode).ConfigureAwait(true)
                : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                    LauncherRuntime.GameExePath(), token,
                    progress: null, showConsole: settings.Ui.LogMode).ConfigureAwait(true);
            bool ok = precompileResult.Ok;
            string error = precompileResult.Error;
            string cacheDir = precompileResult.CacheDir;
            string exitText = precompileResult.ExitCode is { } code
                ? code.ToString(CultureInfo.InvariantCulture)
                : "未启动";
            // 面板上没有日志页，但失败排查全靠这一行：写进日志文件，别只留在界面上。
            LauncherLog.Write("precompile", $"预编译进程退出码 {exitText}（缓存 {cacheDir}）");
            if (!ok && !token.IsCancellationRequested && job.State != LauncherJobState.Cancelled && ReferenceEquals(_job, job))
            {
                reported = true;
                MainWindow.ReportLaunchFailure("precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, repo: repo,
                    operation: "Manual",
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds);
            }
            completed = ok;
            if (ReferenceEquals(_job, job))
            {
                RunStatus.Text = ok ? string.Format(_loc("precompileDone"), cacheDir) : error;
                RunProgress.Value = ok ? 100 : 0;
            }
            if (ok)
            {
                LauncherPrecompile.RecordCompletion(settings, installed,
                    cacheDir.Length > 0 ? cacheDir : targetCacheDir, stageStartedAt,
                    (line, level) => job.Log(line, level), contractPlan);
                LauncherRuntime.Save();
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_job, job))
                RunStatus.Text = _loc("precompileCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception or InvalidDataException)
        {
            if (!reported && !completed && ReferenceEquals(_job, job) && !token.IsCancellationRequested && job.State != LauncherJobState.Cancelled)
                MainWindow.ReportLaunchFailure("precompile", error: error, repo: repo, operation: "Manual",
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds);
            if (ReferenceEquals(_job, job))
                RunStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                // 取消路径下 Cancel() 已把状态置为 Cancelled，Finish() 会静默返回；
                // 这里按真实结果收尾，避免任务状态与界面提示不一致。
                job.Finish(completed ? LauncherJobState.Done : LauncherJobState.Failed);
                _job = null;
                ClearShadersButton.IsEnabled = !CleaningShaders;
                _cancellation?.Dispose();
                _cancellation = null;
                RunProgress.Visibility = Visibility.Collapsed;
                UpdateSupport();
            }
        }
    }

    internal void CancelPendingRun()
    {
        _cancellation?.Cancel();
        _nvidiaProbeCts?.Cancel();
    }

    private async Task RefreshNvidiaProfileAsync()
    {
        _nvidiaProbeCts?.Cancel();
        _nvidiaProbeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _nvidiaProbeCts = cts;

        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        string exe = string.Empty;
        string workdir = string.Empty;

        if (repo == LauncherLocalRepository.Id)
        {
            exe = settings.Ui.CustomRepositoryExecutable;
            workdir = Path.GetDirectoryName(exe) ?? string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(repo))
        {
            var adapter = LauncherRuntime.AdapterFor(repo);
            var installed = ResolveInstalled(settings, repo, adapter);
            if (installed is not null)
            {
                exe = installed.ExePath;
                workdir = installed.PortDir;
            }
        }

        _lastNvidiaRepo = repo;
        _lastNvidiaExe = exe;
        _lastNvidiaWorkdir = workdir;
        _lastNvidiaProbe = default;

        var adapters = LauncherGpuInventory.Detect();
        if (!LauncherGpuInventory.HasVendor("Nvidia", adapters))
        {
            NvidiaProfileBadge.Visibility = Visibility.Collapsed;
            NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
            NvidiaProfileStatus.Text = _loc("nvidiaProfileNonNvidia");
            NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
            NvidiaProfileApplyButton.IsEnabled = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            NvidiaProfileBadge.Visibility = Visibility.Collapsed;
            NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
            NvidiaProfileStatus.Text = _loc("nvidiaProfileNoPort");
            NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
            NvidiaProfileApplyButton.IsEnabled = false;
            return;
        }

        if (!LauncherNvidiaProfile.IsCandidatePort(repo, exe))
        {
            NvidiaProfileBadge.Visibility = Visibility.Collapsed;
            NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
            NvidiaProfileStatus.Text = _loc("nvidiaProfileUnsupportedPort");
            NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
            NvidiaProfileApplyButton.IsEnabled = false;
            return;
        }

        NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
        NvidiaProfileStatus.Text = _loc("nvidiaProfileChecking");
        NvidiaProfileApplyButton.IsEnabled = false;
        try
        {
            var probe = await LauncherNvidiaProfile.ProbeAsync(repo, exe, workdir, adapters, cts.Token)
                .ConfigureAwait(true);
            if (!ReferenceEquals(_nvidiaProbeCts, cts) || cts.IsCancellationRequested)
                return;

            _lastNvidiaProbe = probe;
            switch (probe.Status)
            {
                case Engine.NvidiaProfileStatus.Applied:
                    NvidiaProfileBadge.Visibility = Visibility.Collapsed;
                    NvidiaProfileStatus.Foreground = SemanticBrush("PaneSuccessBrush");
                    NvidiaProfileStatus.Text = _loc("nvidiaProfileStatusApplied");
                    NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
                    NvidiaProfileApplyButton.IsEnabled = false;
                    break;
                case Engine.NvidiaProfileStatus.NeedsApply:
                    NvidiaProfileBadge.Visibility = Visibility.Visible;
                    NvidiaProfileStatus.Foreground = SemanticBrush("PaneCautionBrush");
                    NvidiaProfileStatus.Text = _loc("nvidiaProfileStatusDefault512");
                    NvidiaProfileApplyButton.Visibility = Visibility.Visible;
                    NvidiaProfileApplyButton.IsEnabled = !_nvidiaApplying;
                    break;
                case Engine.NvidiaProfileStatus.NotApplicable:
                    NvidiaProfileBadge.Visibility = Visibility.Collapsed;
                    NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
                    NvidiaProfileStatus.Text = _loc("nvidiaProfileNonNvidia");
                    NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
                    NvidiaProfileApplyButton.IsEnabled = false;
                    break;
                default:
                    NvidiaProfileBadge.Visibility = Visibility.Collapsed;
                    NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
                    NvidiaProfileStatus.Text = _loc("nvidiaProfileUnsupportedPort");
                    NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
                    NvidiaProfileApplyButton.IsEnabled = false;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (ReferenceEquals(_nvidiaProbeCts, cts))
            {
                NvidiaProfileBadge.Visibility = Visibility.Collapsed;
                NvidiaProfileStatus.Foreground = SemanticBrush("PaneCriticalBrush");
                NvidiaProfileStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("nvidiaProfileFailedFormat"), error.Message);
                NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
                NvidiaProfileApplyButton.IsEnabled = false;
            }
        }
    }

    private async void NvidiaProfileApply_Click(object sender, RoutedEventArgs args)
    {
        if (_nvidiaApplying || _lastNvidiaProbe.Status != Engine.NvidiaProfileStatus.NeedsApply
            || string.IsNullOrWhiteSpace(_lastNvidiaExe))
            return;

        _nvidiaApplying = true;
        NvidiaProfileApplyButton.IsEnabled = false;
        NvidiaProfileRecheckButton.IsEnabled = false;
        NvidiaProfileStatus.Foreground = SemanticBrush("PaneMutedBrush");
        NvidiaProfileStatus.Text = _loc("nvidiaProfileApplying");
        try
        {
            var outcome = await LauncherNvidiaProfile.ApplyAsync(
                _lastNvidiaRepo, _lastNvidiaExe, _lastNvidiaWorkdir,
                _lastNvidiaProbe.Protocol, _lastNvidiaProbe.TargetMiB, CancellationToken.None)
                .ConfigureAwait(true);
            if (outcome.Applied)
            {
                if (LauncherRuntime.Settings.Launch.DismissNvidiaProfilePrompt)
                {
                    LauncherRuntime.Settings.Launch.DismissNvidiaProfilePrompt = false;
                    LauncherRuntime.Save();
                }
                NvidiaProfileBadge.Visibility = Visibility.Collapsed;
                NvidiaProfileStatus.Foreground = SemanticBrush("PaneSuccessBrush");
                NvidiaProfileStatus.Text = _loc("nvidiaProfileAppliedNotice");
                NvidiaProfileApplyButton.Visibility = Visibility.Collapsed;
                _lastNvidiaProbe = _lastNvidiaProbe with { Status = Engine.NvidiaProfileStatus.Applied };
            }
            else if (outcome.Canceled)
            {
                NvidiaProfileStatus.Foreground = SemanticBrush("PaneCautionBrush");
                NvidiaProfileStatus.Text = _loc("nvidiaProfileCanceledNotice");
                NvidiaProfileApplyButton.Visibility = Visibility.Visible;
                NvidiaProfileApplyButton.IsEnabled = true;
            }
            else
            {
                NvidiaProfileStatus.Foreground = SemanticBrush("PaneCriticalBrush");
                NvidiaProfileStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("nvidiaProfileFailedFormat"), outcome.Detail);
                NvidiaProfileApplyButton.Visibility = Visibility.Visible;
                NvidiaProfileApplyButton.IsEnabled = true;
            }
        }
        finally
        {
            _nvidiaApplying = false;
            NvidiaProfileRecheckButton.IsEnabled = true;
        }
    }

    private void NvidiaProfileRecheck_Click(object sender, RoutedEventArgs args) =>
        _ = RefreshNvidiaProfileAsync();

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
