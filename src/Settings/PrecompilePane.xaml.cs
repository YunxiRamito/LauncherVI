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
    private Engine.LauncherJobManager _jobManager = null!;
    private Engine.LauncherPortOperation _deployment = null!;
    private Engine.LauncherUpdateCoordinator _transfers = null!;
    private GameDirectoryAccess _directoryAccess = null!;
    private RepositoryAccess _repos = null!;
    private OperationReports _reports = null!;
    private WindowSettings _access = null!;
    internal void AttachServices(Engine.LauncherJobManager jobManager, Engine.LauncherPortOperation deployment, Engine.LauncherUpdateCoordinator transfers, GameDirectoryAccess directoryAccess, RepositoryAccess repos, WindowSettings access, OperationReports reports)
    {
        _jobManager = jobManager;
        _deployment = deployment;
        _transfers = transfers;
        _directoryAccess = directoryAccess;
        _repos = repos;
        _reports = reports;
        _access = access;
    }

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

    private async void ClearShaders_Click(object sender, RoutedEventArgs args)
    {
        if (ClearShadersAsync is null || CleaningShaders || _job is not null || XamlRoot is null)
            return;
        CleanupStatus.Visibility = Visibility.Visible;
        CleanupStatus.Text = _loc("precompileClearing");
        CleanupStatus.Text = await ClearShadersAsync();
        if (CleanupStatus.Text.Length == 0)
            CleanupStatus.Visibility = Visibility.Collapsed;
    }

    private void OpenCacheDir_Click(object sender, RoutedEventArgs args)
    {
        CacheOpenStatus.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(_currentCachePath) && Directory.Exists(_currentCachePath))
        {
            LauncherPaths.RevealInExplorer(_currentCachePath);
            return;
        }
        CacheOpenStatus.Visibility = Visibility.Visible;
        CacheOpenStatus.Text = PrecompileTextOr("precompileCacheNotCreatedYet",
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
    private (string Repo, string Version) _skipTarget = ("", "");
    private LauncherJob? _job;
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
        OnLaunchLabel.Text = _loc("precompileOnLaunchLabel");
        AutomationProperties.SetLabeledBy(OnLaunchToggle, OnLaunchLabel);
        SkipRepoLabel.Text = _loc("precompileSkipRepoLabel");
        AutomationProperties.SetLabeledBy(SkipRepoToggle, SkipRepoLabel);
        ModeHint.Text = _loc("precompileModeHint");
        ModeLabel.Text = _loc("precompileModeLabel");
        AutomationProperties.SetLabeledBy(ModeSelector, ModeLabel);
        AdvancedExpanderHeader.Text = _loc("precompileAdvancedHeading");
        AutomationProperties.SetName(AdvancedExpander, AdvancedExpanderHeader.Text);
        JobsLabel.Text = _loc("precompileJobsLabel");
        AutomationProperties.SetLabeledBy(JobsBox, JobsLabel);
        RunTitle.Text = _loc("precompileRunTitle");
        RunHint.Text = _loc("precompileRunHint");
        ClearShadersButton.Content = _loc("precompileClearCache");
        OpenCacheDirButton.Content = PrecompileTextOr("precompileOpenCacheDir", "打开缓存目录", "開啟快取目錄", "Open cache folder", "キャッシュを開く");
        ManageCacheDirButton.Content = PrecompileTextOr("precompileManageCacheDir", "前往目录与存储", "前往目錄與儲存", "Storage & paths", "ストレージとパス");
        AutomationProperties.SetName(OpenCacheDirButton, OpenCacheDirButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(ManageCacheDirButton, ManageCacheDirButton.Content?.ToString() ?? string.Empty);
        ArgsTitle.Text = _loc("precompileArgsTitle");
        AutomationProperties.SetLabeledBy(ArgsBox, ArgsTitle);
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
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    private void OnLaunchRow_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool stacked = args.NewSize.Width < 476;
        bool skipRow = ReferenceEquals(sender, SkipRepoRow);
        FrameworkElement label = skipRow ? SkipRepoText : OnLaunchLabel;
        var toggle = skipRow ? SkipRepoToggle : OnLaunchToggle;
        Grid.SetColumnSpan(label, stacked ? 2 : 1);
        Grid.SetRow(toggle, stacked ? 1 : 0);
        Grid.SetColumn(toggle, stacked ? 0 : 1);
        toggle.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    internal Control[] FocusStops()
    {
        List<Control> stops = [OnLaunchToggle, SkipRepoToggle, ModeSelector, ManageCacheDirButton, OpenCacheDirButton,
            RunButton, NvidiaProfileApplyButton, NvidiaProfileRecheckButton, AdvancedExpander];
        if (AdvancedExpander.IsExpanded)
            stops.AddRange([JobsBox, ArgsBox, ClearShadersButton]);
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = _access.Current;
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
        CacheOpenStatus.Visibility = Visibility.Collapsed;
        _currentCachePath = cachePath;
        string modeScope = _loc(LauncherPortRegistry.UsesVersionIsolatedCache(repo, settings.Precompile.CacheMode)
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
        _catalog = _repos.Current;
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
            _repos.Current = _catalog;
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

    private InstalledPort? ResolveInstalled(LauncherSettings settings, string repo, LauncherAdapter? adapter)
    {
        var installed = _access.Current.FindInstalled(repo);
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
        _catalog = _repos.Current ?? _catalog;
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

    private bool RequiresPreparation(LauncherSettings settings, string repo)
    {
        // The next launch may deploy a selected version other than the one used by Run now.
        string version = settings.Ui.SelectedVersion;
        if (version.Length == 0) version = settings.FindInstalled(repo)?.Version ?? "";
        var record = (_repos.Current ?? _catalog)?.Find(repo);
        var contract = version.Length == 0 ? record?.LatestCompatible : record?.Versions.FirstOrDefault(
            item => string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));
        string target = contract?.Name ?? version;
        return LauncherDarnerLaunch.PreparesDuringRun(repo, target, contract) ||
            LauncherVersionContract.RequiresPrecompileContract(contract, repo, target);
    }

    private void RefreshSkipRepo(bool saveFailed = false)
    {
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        _skipTarget = (repo, settings.Ui.SelectedVersion);
        bool applicable = PrecompileSettings.CanSkipOnLaunch(repo);
        bool required = applicable && RequiresPreparation(settings, repo);
        SkipRepoToggle.IsEnabled = applicable && !required && settings.Precompile.OnLaunch;
        _loading = true;
        try { SkipRepoToggle.IsOn = !required && settings.Precompile.SkipsOnLaunch(repo); }
        finally { _loading = false; }
        SkipRepoDetail.Text = !applicable
            ? _loc(repo.Length == 0 ? "precompileNoRepo" : "precompileLocalUnsupported")
            : string.Format(CultureInfo.CurrentCulture, _loc(required ? "precompileSkipRepoRequired" :
                settings.Precompile.OnLaunch ? "precompileSkipRepoHint" : "precompileSkipRepoOff"), repo);
        if (saveFailed) SkipRepoDetail.Text += " " + _loc("updatePreferenceSaveFailed");
        AutomationProperties.SetHelpText(SkipRepoToggle, SkipRepoDetail.Text);
    }

    private void UpdateSupport()
    {
        RefreshSkipRepo();
        SupportStatus.Style = (Style)Resources["PaneHintStyle"];
        RunButton.Content = _loc(_job is null ? "precompileRun" : "cancel");
        if (_job is { } running)
        {
            SupportStatus.Text = $"{running.Repo} · {_loc("precompileRunning")}";
            RunButton.IsEnabled = running.IsRunning;
            return;
        }
        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo))
        {
            SupportStatus.Text = _loc("precompileNoRepo");
            RunButton.IsEnabled = false;
            return;
        }

        if (repo == LauncherLocalRepository.Id)
        {
            SupportStatus.Text = _loc("precompileLocalUnsupported");
            RunButton.IsEnabled = false;
            return;
        }

        var adapter = _repos.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out var record);
        if (contractVersion is { IsLauncherCompatible: false })
        {
            SupportStatus.Style = (Style)Resources["PaneCautionStyle"];
            SupportStatus.Text = contractVersion.LauncherRequirementLabel(_locale);
            RunButton.IsEnabled = false;
            return;
        }
        string displayName = record?.Title(_locale) ?? adapter?.Title ?? repo;

        bool contractSupported = contractVersion is { ShaderCache: { Supported: true, Precompile: not null } };
        if (LauncherDarnerLaunch.PreparesDuringRun(repo, installed?.Version ?? contractVersion?.Name ??
            settings.Ui.SelectedVersion, contractVersion))
        {
            SupportStatus.Style = (Style)Resources["PaneSuccessStyle"];
            SupportStatus.Text = _loc("precompileDarnerOnLaunch");
            RunButton.IsEnabled = false;
            return;
        }
        bool contractExplicitUnsupported = contractVersion is not null && !contractVersion.ShaderCache.Supported;
        var adapterSupport = adapter is not null
            ? LauncherPrecompile.Support(adapter)
            : (Supported: false, Reason: string.Empty);
        bool supported = contractSupported || (contractVersion?.AllowsAdapterPrecompile != false &&
            adapterSupport.Supported);

        if (!supported)
        {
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
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNotInstalled"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.GameDir))
        {
            SupportStatus.Style = (Style)Resources["PaneCautionStyle"];
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNeedGameDir"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        SupportStatus.Style = (Style)Resources["PaneSuccessStyle"];
        SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileSupported"), displayName);
        RunButton.IsEnabled = _job is null && !CleaningShaders;
    }

    private void EditPrecompile(Action<PrecompileSettings> edit, Action<PrecompileSettings> restore)
    {
        if (_access.Edit(settings => edit(settings.Precompile))) return;
        _loading = true;
        try { restore(_access.Current.Precompile); }
        finally { _loading = false; }
        SupportStatus.Style = (Style)Resources["PaneCautionStyle"];
        SupportStatus.Text = _loc("updatePreferenceSaveFailed");
    }

    private void OnLaunch_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        bool enabled = OnLaunchToggle.IsOn;
        EditPrecompile(p => p.OnLaunch = enabled, p => OnLaunchToggle.IsOn = p.OnLaunch);
        RefreshSkipRepo();
    }

    private void SkipRepo_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        var owner = _access.Current;
        var target = _skipTarget;
        bool skip = SkipRepoToggle.IsOn;
        bool Matches(LauncherSettings s) => (s.Ui.SelectedRepo, s.Ui.SelectedVersion) == target && s.Precompile.OnLaunch;
        if (!SkipRepoToggle.IsEnabled || !Matches(owner) || RequiresPreparation(owner, target.Repo))
        {
            RefreshSkipRepo();
            return;
        }
        bool saved = _access.TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, _access.Current) || !Matches(owner) || !Matches(draft)) return false;
            draft.Precompile.SetSkipOnLaunch(target.Repo, skip);
            return true;
        }, (live, _) => live.Precompile.SetSkipOnLaunch(target.Repo, skip));
        RefreshSkipRepo(saveFailed: !saved);
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || ModeSelector.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        EditPrecompile(p => p.Mode = tag, p => SelectByValue(ModeSelector, p.Mode));
    }

    private void Jobs_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        int jobs = (int)Math.Clamp(args.NewValue, 0, 128);
        EditPrecompile(p => p.Jobs = jobs, p => JobsBox.Value = p.Jobs);
    }

    private void Args_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        var values = (ArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        EditPrecompile(p => p.ExtraArgs = [.. values], p => ArgsBox.Text = string.Join(Environment.NewLine, p.ExtraArgs));
    }

    private async void Run_Click(object sender, RoutedEventArgs args)
    {
        if (_job is { } running)
        {
            RunButton.IsEnabled = false;
            running.Cancel();
            return;
        }
        if (CleaningShaders)
            return;

        var settings = _access.Current;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return;

        // Manual compilation survives settings navigation. Keep the same exclusive
        // lease as a launch until the process and all cache bookkeeping have settled.
        using var operation = _deployment.TryEnter();
        if (operation is null || _access.Game.IsRunning)
        {
            RunStatus.Text = _loc("shaderCleanupBusy");
            return;
        }

        var adapter = _repos.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out _);
        if (installed is null || LauncherDarnerLaunch.PreparesDuringRun(repo, installed.Version, contractVersion))
            return;

        var completion = new PrecompileCommit(_access, settings, installed);
        PrecompilePlan? contractPlan = null;
        string contractError = LauncherVersionContract.RequiredPrecompileError(contractVersion, repo, installed.Version,
            new(_locale)) ?? string.Empty;
        if (contractError.Length == 0 && contractVersion is { ShaderCache: { Supported: true, Precompile: not null } })
        {
            contractPlan = LauncherLaunch.BuildContractPrecompilePlan(
                contractVersion, settings, installed, adapter, _repos.Current, out contractError);
        }

        if (contractPlan is null && (contractVersion?.AllowsAdapterPrecompile == false ||
            ShaderWarmup.RequiresContract(contractVersion, installed)
            || adapter is null || !LauncherPrecompile.Support(adapter).Supported))
        {
            if (contractError.Length > 0)
            {
                _reports.ReportLaunchFailure("precompile", contractError, repo: repo, operation: "Manual");
                RunStatus.Text = contractError;
            }
            return;
        }

        string targetCacheDir = contractPlan is { CacheDir.Length: > 0 }
            ? contractPlan.CacheDir
            : LauncherPrecompile.PortCacheDir(settings, repo);
        var job = _job = _jobManager.Start("precompile", repo, repo);
        using var task = _transfers.Track("shader", _loc("precompileRunning"),
            $"{repo} {installed.Version}", repo, isUpdate: false, parent: job.Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(job.Token, task.Token);
        var token = cancellation.Token;
        ClearShadersButton.IsEnabled = false;
        CleanupStatus.Visibility = Visibility.Collapsed;
        CacheOpenStatus.Visibility = Visibility.Collapsed;
        UpdateSupport();
        RunProgress.Visibility = Visibility.Visible;
        RunProgress.Value = 0;
        RunStatus.Text = _loc("precompileRunning");

        void OnProgress(LauncherJob changed) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed) || token.IsCancellationRequested || !completion.Current)
                return;
            var progress = changed.Snapshot().Progress;
            RunProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            RunStatus.Text = detail.Length > 0 ? $"{progress.Percent}% · {detail}" : _loc("precompileRunning");
            task.ReportStatus(RunStatus.Text, progress.Percent);
        });
        job.Changed += OnProgress;

        var stageStartedAt = DateTime.UtcNow;
        bool completed = false;
        bool cancelled = false;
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
                    progress: null, showConsole: settings.Ui.LogMode, words: new(_locale)).ConfigureAwait(true)
                : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                    _directoryAccess.GameExePath(), token,
                    progress: null, showConsole: settings.Ui.LogMode).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (precompileResult.Cancelled || !ReferenceEquals(_job, job) || !completion.Current)
            {
                cancelled = true;
                return;
            }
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
                _reports.ReportLaunchFailure("precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, repo: repo,
                    operation: "Manual",
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds);
            }
            if (ReferenceEquals(_job, job))
            {
                RunStatus.Text = ok ? string.Format(_loc("precompileDone"), cacheDir) : error;
                RunProgress.Value = ok ? 100 : 0;
            }
            if (ok)
            {
                completed = completion.CommitWithMarkers(draft => LauncherPrecompile.RecordCompletion(precompileResult, draft, installed,
                    cacheDir.Length > 0 ? cacheDir : targetCacheDir, stageStartedAt,
                    (line, level) => job.Log(line, level), contractPlan));
                if (!completed) RunStatus.Text = _loc("updatePreferenceSaveFailed");
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception or InvalidDataException)
        {
            if (!reported && !completed && ReferenceEquals(_job, job) && !token.IsCancellationRequested && job.State != LauncherJobState.Cancelled)
                _reports.ReportLaunchFailure("precompile", error: error, repo: repo, operation: "Manual",
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds);
            if (ReferenceEquals(_job, job))
                RunStatus.Text = error.Message;
        }
        finally
        {
            job.Changed -= OnProgress;
            if (cancelled || token.IsCancellationRequested)
            {
                job.Finish(LauncherJobState.Cancelled);
                string message = _loc("precompileCancelled");
                if (ReferenceEquals(_job, job)) RunStatus.Text = message;
                task.Cancelled(message);
            }
            else
            {
                job.Finish(completed ? LauncherJobState.Done : LauncherJobState.Failed);
                task.Complete(completed, RunStatus.Text);
            }
            if (ReferenceEquals(_job, job))
            {
                _job = null;
                ClearShadersButton.IsEnabled = !CleaningShaders;
                RunProgress.Visibility = Visibility.Collapsed;
                UpdateSupport();
            }
        }
    }

    internal void CancelNvidiaProbe() => _nvidiaProbeCts?.Cancel();

    private void SetNvidiaStatus(string message, string style = "PaneHintStyle", bool needsApply = false)
    {
        NvidiaProfileStatus.Style = (Style)Resources[style];
        NvidiaProfileStatus.Text = message;
        NvidiaProfileBadge.Visibility = needsApply ? Visibility.Visible : Visibility.Collapsed;
        NvidiaProfileApplyButton.Visibility = needsApply ? Visibility.Visible : Visibility.Collapsed;
        NvidiaProfileApplyButton.IsEnabled = needsApply && !_nvidiaApplying;
    }

    private async Task RefreshNvidiaProfileAsync()
    {
        _nvidiaProbeCts?.Cancel();
        _nvidiaProbeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _nvidiaProbeCts = cts;

        var settings = _access.Current;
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
            var adapter = _repos.AdapterFor(repo);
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
            SetNvidiaStatus(_loc("nvidiaProfileNonNvidia"));
            return;
        }

        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            SetNvidiaStatus(_loc("nvidiaProfileNoPort"));
            return;
        }

        if (!LauncherNvidiaProfile.IsCandidatePort(repo, exe))
        {
            SetNvidiaStatus(_loc("nvidiaProfileUnsupportedPort"));
            return;
        }

        SetNvidiaStatus(_loc("nvidiaProfileChecking"));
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
                    SetNvidiaStatus(_loc("nvidiaProfileStatusApplied"), "PaneSuccessStyle");
                    break;
                case Engine.NvidiaProfileStatus.NeedsApply:
                    SetNvidiaStatus(_loc("nvidiaProfileStatusDefault512"), "PaneCautionStyle", needsApply: true);
                    break;
                case Engine.NvidiaProfileStatus.NotApplicable:
                    SetNvidiaStatus(_loc("nvidiaProfileNonNvidia"));
                    break;
                default:
                    SetNvidiaStatus(_loc("nvidiaProfileUnsupportedPort"));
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
                SetNvidiaStatus(string.Format(CultureInfo.CurrentCulture, _loc("nvidiaProfileFailedFormat"), error.Message),
                    "PaneCriticalStyle");
            }
        }
    }

    private async void NvidiaProfileApply_Click(object sender, RoutedEventArgs args)
    {
        if (_nvidiaApplying || _lastNvidiaProbe.Status != Engine.NvidiaProfileStatus.NeedsApply
            || string.IsNullOrWhiteSpace(_lastNvidiaExe))
            return;

        var probe = _nvidiaProbeCts;
        if (probe == null || probe.IsCancellationRequested) return;
        var owner = _access.Current;
        _nvidiaApplying = true;
        NvidiaProfileApplyButton.IsEnabled = false;
        NvidiaProfileRecheckButton.IsEnabled = false;
        SetNvidiaStatus(_loc("nvidiaProfileApplying"), needsApply: true);
        try
        {
            var outcome = await LauncherNvidiaProfile.ApplyAsync(
                _lastNvidiaRepo, _lastNvidiaExe, _lastNvidiaWorkdir,
                _lastNvidiaProbe.Protocol, _lastNvidiaProbe.TargetMiB, CancellationToken.None)
                .ConfigureAwait(true);
            if (probe.IsCancellationRequested || probe != _nvidiaProbeCts || !ReferenceEquals(owner, _access.Current)) return;
            if (outcome.Applied)
            {
                bool saved = !owner.Launch.DismissNvidiaProfilePrompt ||
                    _access.Edit(settings => settings.Launch.DismissNvidiaProfilePrompt = false);
                string message = _loc("nvidiaProfileAppliedNotice");
                if (!saved) message += Environment.NewLine + _loc("updatePreferenceSaveFailed");
                SetNvidiaStatus(message, saved ? "PaneSuccessStyle" : "PaneCautionStyle");
                _lastNvidiaProbe = _lastNvidiaProbe with { Status = Engine.NvidiaProfileStatus.Applied };
            }
            else if (outcome.Canceled)
            {
                SetNvidiaStatus(_loc("nvidiaProfileCanceledNotice"), "PaneCautionStyle", needsApply: true);
            }
            else
            {
                SetNvidiaStatus(string.Format(CultureInfo.CurrentCulture, _loc("nvidiaProfileFailedFormat"), outcome.Detail),
                    "PaneCriticalStyle", needsApply: true);
            }
        }
        finally
        {
            _nvidiaApplying = false;
            NvidiaProfileApplyButton.IsEnabled = _lastNvidiaProbe.Status == Engine.NvidiaProfileStatus.NeedsApply;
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
