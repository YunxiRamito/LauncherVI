using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using LauncherVI.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly LaunchPreparation _preparation = new();
    private RepositoryCatalog? ActiveRepositoryCatalog => _repositories.Current;
    private bool _launchInFlight => _preparation.Active;
    /// <summary>区分不同启动的临时选项和迟到的星探通知。</summary>
    private int _launchFlowGeneration;
    private bool _forceStoppedByUser;
    private Storyboard? _forceStopStoryboard;

    // Late callbacks may only report failures for their own launch.
    private void ReportLaunchJobFailure(LauncherJob job, string stage, string? detail = null,
        Exception? error = null, int? exitCode = null, string? operation = null, RepositoryDownloadTrace? download = null)
    {
        if (_closed || _forceStoppedByUser || !_preparation.TryReportFailure(job)) return;
        OperationReports.ReportLaunchFailure(stage, detail, error, exitCode, job.Repo, operation,
            (DateTime.UtcNow - (_preparation.StartedAt ?? job.StartedAt)).TotalSeconds, download: download);
    }

    private bool _minimizedForGame;

    /// <summary>
    /// 瞬时 / 一次性提示（启动中、已取消、缺游戏目录…）：盖住三段状态行。
    /// null 表示显示「构建版本 · 游戏路径 · 预热状态」，见 <see cref="ComposeLaunchStatus"/>。
    /// </summary>
    private string? _launchHintOverride;

    /// <summary>
    /// 这条提示要一直留着（预检拦下启动就是这么用的），别被下一次状态重算冲掉。
    /// 换仓库或再点一次启动时才清。
    /// </summary>
    private bool _launchHintSticky;

    private readonly LaunchDiagnostics _diagnostics = new();

    // 端口回执一分多钟才来一行，计时不能靠它驱动：这里用独立秒表每秒刷新一次副标题。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _stageTimer;
    private DateTime _stageStartedAt;
    private string _stageCaption = string.Empty;
    private int _stageGeneration;

    /// <summary>按钮进度的分段：部署 0–20、校验落地 20–30、着色器 30–95、启动 95–100。</summary>
    private const double DeployBandEnd = 20;
    private const double VerifyBandEnd = 30;
    private const double ShaderBandEnd = 95;

    /// <summary>闪电（MDL2/Fluent 同码位，E945）：这一步包含着色器编译。</summary>
    private const string FlashGlyph = "\uE945";
    private const string DownloadGlyph = "\uE896";
    /// <summary>文件夹（E8B7）：还没选游戏目录时按钮上就是这个图标，点它去选目录。</summary>
    private const string FolderGlyph = "\uE8B7";

    /// <summary>
    /// Point the repository selector at the current catalogue choice and render that
    /// project's icon, name and status on the shell button. The list itself lives in
    /// <see cref="LauncherRepositoryPickerPanel"/>, which draws the archive content.
    /// </summary>
    private void RefreshRepositoryList() => RefreshRepositoryList(deferPanelLoad: false);

    private void RefreshRepositoryList(bool deferPanelLoad, bool useSavedSelection = false)
    {
        _launchHintSticky = false;   // 换了仓库/版本：上一次的预检提示不再适用
        var settings = _settingsSession.Current;
        string? priorId = useSavedSelection ? settings.Ui.SelectedRepo : RepositoryPicker.SelectedRepository;
        if (priorId is null && settings.Ui.SelectedRepo.Length > 0)
            priorId = settings.Ui.SelectedRepo;

        string priorVersion = useSavedSelection ? settings.Ui.SelectedVersion : RepositoryPickerPanel.SelectedVersion;
        if (priorVersion.Length == 0)
            priorVersion = settings.Ui.SelectedVersion;

        if (deferPanelLoad)
            RepositoryPickerPanel.AdoptSelection(priorId ?? string.Empty, priorVersion);
        else
            RepositoryPickerPanel.Load(priorId, priorVersion);
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    /// <summary>
    /// 进度的"心跳闸门"：端口的回执不是每秒都变（Darner 的着色器计数 1~2 分钟才跳一次），
    /// 数字一停超过 4 秒就把进度条切成不确定动画，避免看起来像卡死。
    /// </summary>
    private double? GateProgress(string key, double percent)
    {
        lock (_progressGate)
        {
            if (!string.Equals(key, _lastProgressKey, StringComparison.Ordinal))
            {
                _lastProgressKey = key;
                _lastProgressChangeAt = DateTime.UtcNow;
                return percent;
            }
            return (DateTime.UtcNow - _lastProgressChangeAt).TotalSeconds > 4 ? null : percent;
        }
    }

    private readonly object _progressGate = new();
    private string _lastProgressKey = string.Empty;
    private DateTime _lastProgressChangeAt = DateTime.UtcNow;
    private int _larpPipelinePeak;

    /// <summary>
    /// 游戏自己启动阶段的回执（着色器缓存命中数、file x of y）也显示在加载动画上：
    /// 进度压在 95–99 之间，别让人对着一个不动的 95% 干等。
    /// </summary>
    /// <summary>
    /// 端口启动阶段值得给用户看的日志关键点（原样显示，不翻译）：
    /// 图形设备就绪、DLSS 缺文件、预热完成、真正开始进游戏、以及错误行。
    /// </summary>
    private static readonly string[] StartupHighlights =
    [
        "D3D12 device ready",
        "running without DLSS",
        "no NVIDIA files",
        "Shaders preloaded in",
        "Starting the game",
        "error:",
        "cannot",
        "failed",
    ];

    private void ApplyGameStartupLine(string line, int gameGeneration)
    {
        if (line.Length == 0 || _closed || gameGeneration != Volatile.Read(ref _stageGeneration) ||
            (!_launchInFlight && !_inlineLaunchLoading && !_launchLoadingScreenOpen))
            return;

        // Theme screens use the overall 95–99% band. The inline card uses only the
        // displayed stage's measured counts and stays indeterminate for plain log text.
        void Report(string caption, double? overall, double? measured = null) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && gameGeneration == _stageGeneration)
                    SetGameLaunchLoadingStatus(caption, _inlineLaunchLoading ? measured : overall);
            });

        // 先看有没有值得显示的日志关键点：这些比数字更能说明"现在在干什么"。
        foreach (string marker in StartupHighlights)
        {
            if (!line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                continue;
            string caption = line.Length > 90 ? line[..90] + "…" : line;
            double? shownPercent = GateProgress(caption, ShaderBandEnd + 1);
            Report(caption, shownPercent);
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpQueued(line) is { Queued: > 0 } larpQueued)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpQueued.Queued);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), 0, peak);
            double? shownLarp = GateProgress($"larp-pipeline 0/{peak}", ShaderBandEnd + 1);
            Report(caption, shownLarp, 0);
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpBeingMade(line) is { } larpRemaining)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpRemaining);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            if (peak > 0)
            {
                int done = Math.Max(0, peak - larpRemaining);
                double pct = Math.Clamp(done * 100.0 / peak, 0, 100);
                string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), done, peak);
                double pipelinePercent = ShaderBandEnd + pct * (99 - ShaderBandEnd) / 100;
                double? shownLarp = GateProgress($"larp-pipeline {done}/{peak}", pipelinePercent);
                Report(caption, shownLarp, pct);
                return;
            }
        }

        // 管线预热是游戏自己打的另一支回执（`1,400 of 74,416 pipelines (1 %) about 85 min left`），
        // ParseProgress 认不出来。不在这里单独处理的话，加载界面会一直停在着色器计数上。
        if (LauncherPrecompile.ParsePipelines(line) is { } pipeline)
        {
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                pipeline.Done, pipeline.Total);
            if (pipeline.MinutesLeft is { } minutes)
                caption += $"（约剩 {minutes} 分钟）";
            double pipelinePercent = ShaderBandEnd + Math.Clamp(pipeline.Percent, 0, 100) * (99 - ShaderBandEnd) / 100;
            double? shownPipeline = GateProgress($"pipeline {pipeline.Done}/{pipeline.Total}", pipelinePercent);
            Report(caption, shownPipeline, LaunchProgressPresentation.StagePercent(pipeline.Done, pipeline.Total));
            return;
        }

        var parsed = LauncherPrecompile.ParseProgress(line);
        var counts = LauncherPrecompile.ParseCounts(line);
        if (parsed is null && counts is null)
            return;

        double percent = parsed is { } progress
            ? ShaderBandEnd + Math.Clamp(progress.Percent, 0, 100) * (99 - ShaderBandEnd) / 100
            : ShaderBandEnd + 1;
        string text = counts is { Total: > 0 } counter
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), counter.Current, counter.Total)
            : _text.Get("launchStarting");
        double? shown = GateProgress(counts is { } gate ? $"{gate.Current}/{gate.Total}" : text, percent);
        Report(text, shown, counts is { } c ? LaunchProgressPresentation.StagePercent(c.Current, c.Total) : null);
    }

    /// <summary>
    /// 目录刷新后记住的版本已经不存在、被面板清掉时重算按钮与副标题：
    /// 否则副标题还写着旧版本，按钮永远停在「更新仓库」。
    /// </summary>
    private void RefreshSelectionAfterCatalog()
    {
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
        PersistSelectedRepository();
    }

    private void RenderRepositorySelection()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        string placeholder = _text.Get("repository");
        if (repo.Length == 0)
            RepositoryPicker.ShowSelection(null, string.Empty, string.Empty, string.Empty, placeholder);
        else if (repo == CustomRepositoryId)
        {
            string file = Path.GetFileName(_settingsSession.Current.Ui.CustomRepositoryExecutable);
            RepositoryPicker.ShowSelection(repo, _text.Get("customRepository"), file, string.Empty, placeholder,
                OnLaunchPage ? null : file);
        }
        else
        {
            string name = RepositoryColors.Label(repo);
            string title = OnLaunchPage ? _text.Get("shellAllVersions") : name;
            string detail = DescribeRepositoryDetail(repo);
            if (OnLaunchPage) detail = $"{name}  ·  {detail}";
            // A published build may not exist in the separate dashboard snapshot.
            string iconPath = LauncherIcons.Resolve(repo);
            // The home wordmark already identifies the port. Retain the full localized
            // build description for the icon tooltip, screen readers and the launch shelf.
            string version = RepositoryPickerPanel.SelectedVersion;
            if (version.Length == 0)
                version = _settingsSession.Current.FindInstalled(repo)?.Version ?? detail;
            RepositoryPicker.ShowSelection(repo, title, detail, iconPath, placeholder, OnLaunchPage ? null : version);
            if (iconPath.Length == 0 && ActiveRepositoryCatalog?.Find(repo) is { } record)
                _selectedIconLoad = LoadSelectedIconAsync(repo, record.Icon);
        }

        // 当前选中的仓库有没有更新的构建：角标跟着选中项走，不看别的仓库。
        string? latest = _settingsSession.Current.Updates.LastResult?.Updates
            .FirstOrDefault(candidate => string.Equals(candidate.Repo, repo, StringComparison.OrdinalIgnoreCase))
            ?.LatestVersion;
        bool newer = latest is { Length: > 0 }
            && _settingsSession.Current.FindInstalled(repo) is { } installed
            && !string.Equals(installed.Version, latest, StringComparison.OrdinalIgnoreCase);
        RepositoryPicker.SetUpdateAvailable(newer);
        ShowHomeRepository(repo, placeholder);
        RefreshSelectedFps();
    }

    /// <summary>
    /// 按钮副标题：选过构建日期就显示「2026-12-03 第1次构建」，
    /// 没有构建日期时退回仓库自己的状态文案。
    /// </summary>
    private string DescribeRepositoryDetail(string repo)
    {
        string version = RepositoryPickerPanel.SelectedVersion;
        return version.Length > 0
            ? LauncherRepositoryPickerPanel.DescribeVersion(_text, version, string.Empty)
            : DescribeRepositoryStatus(repo);
    }

    private string DescribeRepositoryStatus(string repo)
    {
        var installed = _settingsSession.Current.FindInstalled(repo);
        if (installed is not null)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), installed.Version);

        var project = _repositories.Local().Find(repo);
        if (project is { Deployable: true })
            return project.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), project.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        return _text.Get("repositoryRowUnavailable");
    }

    private string? SelectedRepository => RepositoryPicker.SelectedRepository;

    private bool? ContractNeedsGamePath(string repo, string version, LauncherAdapter? adapter) =>
        GamePathRequirements.NeedsGamePath(version.Length == 0 ? null : VersionFor(repo, version), adapter);

    private async Task<bool> PreflightGamePathAsync(LauncherJob job, string repo, LauncherAdapter? adapter,
        string wanted, CancellationToken token)
    {
        string version = wanted.Length > 0 ? wanted : _settingsSession.Current.FindInstalled(repo)?.Version ?? "";
        bool needsPath = ContractNeedsGamePath(repo, version, adapter) == true;
        var problem = await _gamePreflight.CheckAsync(job, needsPath, token);
        token.ThrowIfCancellationRequested();
        if (problem is null) return true;
        if (problem.Hint is { } hint)
        {
            ReportLaunchJobFailure(job, "launch-game-dir", problem.Message, operation: problem.Operation);
            SetLaunchHintSticky(_text.Get(hint));
        }
        else
        {
            ReportLaunchJobFailure(job, "launch-archives", operation: problem.Operation);
            job.Finish(LauncherJobState.Failed, null, problem.Message);
            await FailAsync(_text.Get("launchGameArchivesTitle"), problem.Message);
        }
        return false;
    }

    private async Task<bool> PreflightCacheDirAsync(LauncherJob job, string repo, InstalledPort installed,
        CancellationToken token)
    {
        var error = await _shaderPreflight.ProbeAsync(job, _settingsSession.Current, repo, installed, token);
        token.ThrowIfCancellationRequested();
        if (error is not { } probe) return true;
        string step = _text.Get(probe.Step == LauncherPrecompile.CacheProbeStep.Create
            ? "launchCacheStepCreate"
            : "launchCacheStepWrite");
        string detail = string.Format(CultureInfo.CurrentCulture, _text.Get("launchCacheFailedFormat"),
            probe.Dir, step, probe.Error);
        // 能怎么办：说清可以改「着色器位置」，别让人以为只能去提权（issue #39 建议 2 / #43 建议 2）。
        detail += "\n" + _text.Get("launchCacheHint");
        // 只有真的低完整性 / 日志写不进去时才多这一句；正常环境下弹窗里就是那几行。
        string context = DescribePermissionContext();
        if (context.Length > 0)
            detail += "\n" + context;

        job.Log($"启动前预检未通过：着色器缓存{(probe.Step == LauncherPrecompile.CacheProbeStep.Create ? "创建" : "写入")}"
                + $"失败 —— {probe.Dir}：{probe.Error}", "error");
        ReportLaunchJobFailure(job, "launch-cache", probe.Error, operation: probe.Step.ToString());
        job.Finish(LauncherJobState.Failed, null, detail);
        await FailAsync(_text.Get("launchCacheFailedTitle"), detail).ConfigureAwait(true);
        return false;
    }

    /// <summary>
    /// 权限类失败的额外一句：低完整性 / 日志写不进去时，光说 Access is denied 谁也猜不到原因。
    /// 正常 Medium/High 且日志正常时返回空串（界面不出现任何额外提示）。
    /// </summary>
    private string DescribePermissionContext()
    {
        var lines = new List<string>();
        if (LauncherIntegrity.IsLow)
            lines.Add(_text.Get("launchLowIntegrityHint"));
        if (_diagnostics.Broken)
            lines.Add(string.Format(CultureInfo.CurrentCulture, _text.Get("launchLogUnavailableFormat"),
                LauncherLog.LogFilePath));
        return string.Join("\n", lines);
    }

    // ---------------------------------------------------------------- 状态行与诊断（三段分开）

    /// <summary>主界面副标题：构建版本 / 游戏路径 / 预热状态三段各自取值，谁都不替谁下结论。</summary>
    private string ComposeLaunchStatus()
    {
        _diagnostics.EnsureLaunchDiagnostics();

        // 低完整性有独立的可操作提醒，日志写入问题仍保留原来的诊断提示。
        var warnings = new List<string>();
        if (_diagnostics.Broken)
            warnings.Add(_text.Get("launchStatusLogBroken"));

        // With no selection the CTA already tells the player which step is
        // next. It may still be the game directory, before choosing a project.
        if (SelectedRepository is { Length: > 0 } repo &&
            ComposeRepositoryStatus(repo) is { Length: > 0 } status)
            warnings.Add(status);
        return string.Join("\n", warnings);
    }

    /// <summary>
    /// 启动按钮的副标题。**非必要不显示**：正常情况下返回空串，按钮下面干干净净。
    /// 只有三类内容值得占这行位置：
    /// <list type="bullet">
    /// <item>拦得住启动的问题（没配游戏目录）</item>
    /// <item>用户主动关掉了启动预热（会影响体验，得让他知道）</item>
    /// <item>正在跑任务时的进度/提示 —— 那条走 <see cref="RenderLaunchHint"/> 的 hint 参数，不在这里</item>
    /// </list>
    /// 构建版本号以前一直挂着，但它随时可在「关于」和仓库面板看到，属于"不必要"。
    /// </summary>
    private string ComposeRepositoryStatus(string repo)
    {
        var settings = _settingsSession.Current;
        var installed = _settingsSession.Current.FindInstalled(repo);

        // 没部署：按钮本身就是「部署仓库」，不需要再解释一句。
        if (installed is null)
            return string.Empty;

        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.GameDir))
            notes.Add(_text.Get("launchStatusGameDirMissing"));
        if (!settings.Precompile.OnLaunch)
            notes.Add(_text.Get("launchStatusWarmDisabled"));

        return string.Join(" · ", notes);
    }

    /// <summary>
    /// 预热状态。原先拼在三段状态里，现在只在「启动预热被关掉」时用得上。
    /// 判定顺序：没部署 → 已就绪 → 启动预热已关 → 缺游戏目录被跳过 → 还没预热。
    /// </summary>
    private string DescribeShaderStatus(string repo, InstalledPort? installed)
    {
        if (installed is null)
            return _text.Get("launchStatusWarmNotDeployed");

        var settings = _settingsSession.Current;
        if (_shaderPreflight.ShadersReady(_settingsSession.Current, repo, installed.Version))
            return _text.Get("launchShadersReady");
        if (!settings.Precompile.OnLaunch)
            return _text.Get("launchStatusWarmDisabled");
        // 契约查得到就说实话（不需要游戏路径的端口不受影响），查不到时按"可能就是缺游戏目录"提示：
        // 宁可少说一句「已就绪」，也不能把一句没兑现的完成状态给用户。
        bool? needsGame = ContractNeedsGamePath(repo, installed.Version, _repositories.AdapterFor(repo));
        if (!_gamePaths.GameReady() && needsGame != false)
            return _text.Get("launchStatusWarmSkippedNoGame");
        return _text.Get("launchStatusWarmPending");
    }

    private async void MoveGuideButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || Root.XamlRoot is not { } root) return;
        OnlineStatusFlyout.Hide();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string userFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Keep both paths selectable if a low-integrity process cannot open Explorer.
        string body = $"{_text.Get("homeMoveGuideSteps")}\n\n{AppContext.BaseDirectory}";
        if (!string.IsNullOrEmpty(userFolder))
            body += $"\n→ {userFolder}";
        var dialog = LauncherDialog.Create(root, theme, _text.Get("homeMoveGuide"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get("repoManageOpenFolder"),
            secondaryButtonText: string.IsNullOrEmpty(userFolder) ? null : _text.Get("homeOpenUserFolder"),
            closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.Close);
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "ui");
        if (_closed) return;
        if (result == ContentDialogResult.Primary)
            LauncherPaths.RevealInExplorer(AppContext.BaseDirectory);
        else if (result == ContentDialogResult.Secondary)
            LauncherPaths.RevealInExplorer(userFolder);
    }

    /// <summary>把状态行写进按钮副标题；<paramref name="hint"/> 为 null 时用三段状态。</summary>
    private void RenderLaunchHint(string? hint)
    {
        string text = hint ?? string.Empty;
        if (LaunchHint.Text != text)
            LaunchHint.Text = text;
        LaunchHint.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        // 按钮内容里的 TextBlock 在 UIA 树上不一定单独可读：同一句话挂到按钮的 HelpText 上，
        // 屏幕阅读器与 UI 自动化都能取到（排查问题时也靠它取证）。
        AutomationProperties.SetHelpText(LaunchButton, text);
        // The single-line hint can be trimmed in compact layouts.
        string diagnostics = LaunchDiagnostics.DescribeDiagnostics();
        ToolTipService.SetToolTip(LaunchButton, string.IsNullOrWhiteSpace(text) ? diagnostics : $"{text}\n\n{diagnostics}");
    }

    private async Task CleanMemoryBeforeGameAsync(CancellationToken token, string? nextStageText = null)
    {
        token.ThrowIfCancellationRequested();
        bool enabled = _settingsSession.Current.Launch.CleanMemoryBeforeGame;
        bool started = false;
        var result = await LauncherMemoryCleanup.BeforeGameAsync(enabled, token, onStarting: () =>
        {
            started = true;
            if (_inlineLaunchLoading || _launchLoadingScreenOpen)
                StartStage(_text.Get("memoryCleanupStage"));
        });
        token.ThrowIfCancellationRequested();
        if (!started) return;
        LauncherLog.Write("launch", $"System memory cleanup (working sets + standby list): {result}");
        if (_inlineLaunchLoading || _launchLoadingScreenOpen)
            StartStage(nextStageText ?? _text.Get("launchStarting"));
    }

    /// <summary>
    /// 默认只部署选中的版本和组件。开启一键启动后，部署成功会继续预检、编译和启动。
    /// </summary>
    private async Task LaunchMultiplayerAsync(MultiplayerServer server, string expectedExe)
    {
        if (_closed || _launchInFlight || _waitingForNoticePolicy || RequiredUpdateBlocking) return;
        var repo = SelectedRepository;
        var installed = repo is null ? null : _settingsSession.Current.FindInstalled(repo);
        if (repo is null || installed is null || !MultiplayerServer.SupportsRepository(repo) ||
            !MultiplayerServer.IsValidAddress(server.Address) || !Path.IsPathFullyQualified(expectedExe))
        {
            ShowLauncherNotice("multiplayer.recheck", _text.Get("launchFailedTitle"), MpText("recheck"));
            return;
        }
        var request = new MultiplayerLaunch(server, expectedExe, repo, installed.Version, installed.PortDir);
        await NavigateToAsync(ShellPage.Home);
        if (_closed || _visiblePage != ShellPage.Home) return;
        if (!MultiplayerSelectionMatches(request))
        {
            SetLaunchHintSticky(MpText("recheck"));
            return;
        }
        await RunLaunchFlowAsync(multiplayer: request);
    }

    private bool MultiplayerSelectionMatches(MultiplayerLaunch request) =>
        request.Matches(SelectedRepository, RepositoryPickerPanel.SelectedVersion,
            _settingsSession.Current.FindInstalled(request.Repo));

    private async Task RunLaunchFlowAsync(bool fromButton = false, LaunchTrial? trial = null,
        MultiplayerLaunch? multiplayer = null)
    {
        if (_closed || _updateHandoffInProgress || _closingForExplicitUpdate || _exitRequested || RequiredUpdateBlocking ||
            SkinEditorOpen || _launchInFlight || _waitingForNoticePolicy)
            return;
        if (_clearingShaders)
        {
            SetLaunchHint(_text.Get("precompileClearing"));
            return;
        }
        // Preserve the clicked repository and version across the first online policy check.
        var pendingRepository = SelectedRepository;
        var pendingVersion = RepositoryPickerPanel.SelectedVersion;
        if (pendingRepository is { Length: > 0 } && !await LaunchAllowedByNoticesAsync()) return;
        if (_closed || _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || _launchInFlight ||
            SkinEditorOpen || RequiredUpdateBlocking || _clearingShaders || pendingRepository != SelectedRepository ||
            pendingVersion != RepositoryPickerPanel.SelectedVersion) return;
        using var operation = _portOperation.TryEnter();
        if (operation is null)
        {
            if (!_launchInFlight)
                SetLaunchHint(_text.Get("shaderCleanupBusy"));
            return;
        }
        if (SelectedRepository is not { Length: > 0 } repo)
        {
            OpenRepositoryPicker();
            return;
        }
        // A later catalog refresh must not silently change the version after this point.
        string requestedVersion = pendingVersion;
        if (trial is not null)
        {
            if (!trial.Matches(_settingsSession.Current.FindInstalled(repo)) ||
                (requestedVersion.Length > 0 && !LauncherRepositoryInstall.Same(requestedVersion, trial.Version)))
            {
                SetLaunchHintSticky(_text.Get("recoverySelectionChanged"));
                return;
            }
            requestedVersion = trial.Version;
        }

        var settings = _settingsSession.Current;
        // 适配器只用来补启动契约（参数模板 / 预编译命令）。本站仓库直接下载安装，
        // 没有适配器条目也照常部署启动，不再在这里拦下来。
        var adapter = _repositories.AdapterFor(repo);
        if (multiplayer is not null && (!MultiplayerSelectionMatches(multiplayer) || trial is not null))
        {
            SetLaunchHintSticky(MpText("recheck"));
            return;
        }
        if ((settings.Launch.SingleInstance || multiplayer is not null) && LauncherProcess.IsRunningNoPump(_gameProcess))
        {
            SetLaunchHint(_text.Get("launchAlreadyRunning"));
            return;
        }

        int launchGeneration = ++_launchFlowGeneration;
        if (repo == CustomRepositoryId)
        {
            await LaunchCustomRepositoryAsync(fromButton, operation);
            return;
        }

        var installedBefore = _settingsSession.Current.FindInstalled(repo);
        string? installAction = RepositoryInstallAction(installedBefore, requestedVersion);
        var requiredExtras = new RequiredExtraPolicy();
        _forceStoppedByUser = false;
        _launchHintSticky = false;   // 新的一次启动尝试：上一次的预检提示不再有效
        _launchHintOverride = null;
        Interlocked.Exchange(ref _larpPipelinePeak, 0);
        var job = _jobs.Start("launch", repo, repo);
        // Multiplayer, like a recovery trial, must not redeploy a different build midway.
        var stages = multiplayer is null
            ? new LaunchStages(settings.Launch.OneClickLaunch, trial is not null, installAction is not null,
                _text.Get("recoverySelectionChanged"))
            : new LaunchStages(true, true, false, MpText("recheck"));
        var flow = new GameLaunchFlow(_preparation, _modules.GameLaunch, job, stages);
        var destination = LaunchStep.Ready;
        GameRunSampling? sampling = null;
        LaunchSessions.Attempt? attempt = null;
        try
        {
            var interrupted = await flow.RunAsync(LaunchAsync,
                failure => ReportLaunchJobFailure(job, failure.Stage, error: failure.Error, operation: failure.Operation),
                () => EnsureStartupWatcher(attempt, sampling));
            if (interrupted is not { } stop) return;
            if (_closed || _exitRequested) return;
            if (stop.Error is { } error)
                await FailAsync(_text.Get("launchFailedTitle"), error.Message);
            else
            {
                await ReturnFromLaunchLoadingAsync();
                if (!_closed) SetLaunchHint(_text.Get(_forceStoppedByUser ? "launchForceStopped" : "launchCancelled"));
            }
        }
        finally
        {
            _forceStoppedByUser = false;
            await FinishLaunchUiAsync(job, repo, destination);
        }

        async Task LaunchAsync(CancellationToken token)
        {
            var memory = new LaunchMemory(job, _text, CleanMemoryBeforeGameAsync, detail =>
                _modules.GameLaunch.TryRun("launch.memory.notice", () => ShowLauncherNotice("memory.low", _text.Get("memoryLowNoticeTitle"), detail)));
            RefreshContinueSaveCard();
            // Measure before the stop action takes part of the button's width.
            if (fromButton && installAction is null) ExpandLaunchButton();
            UpdateForceStopButton();
            await BeginGameLaunchLoadingAsync(installAction);
            if (fromButton && installAction is null) await AwaitLaunchPaintAsync();
            token.ThrowIfCancellationRequested();
            // 每次启动前轻量对比云端契约（If-None-Match + 短超时）：有变更立刻更新，404/断网优雅沿用本地。
            await LaunchCatalog.RefreshAsync(_repositories.Catalog, job, token, installAction is null).ConfigureAwait(true);
            if (BlockedLaunchVersion(repo, requestedVersion) is { } blocked)
            {
                string reason = blocked.LauncherRequirementLabel(_text.Language);
                SetLaunchHint(reason);
                job.Finish(LauncherJobState.Failed, null, reason);
                return;
            }
            _diagnostics.Record(job, repo, requestedVersion, _settingsSession.Current, _gamePaths);

            using var cacheBatch = DownloadPackageCache.BeginBatch();
            InstalledPort installed = null!;
            bool compiled = false;
            ShaderPreflight.Check shaderCheck = default;
            var step = await stages.PrepareAsync(
                missing: () => RepositoryInstallAction(_settingsSession.Current.FindInstalled(repo), requestedVersion) is not null,
                pathReady: async afterDeploy =>
                {
                    if (afterDeploy && _inlineLaunchLoading) SetLaunchButtonState(starting: true);
                    bool ready = await PreflightGamePathAsync(job, repo, adapter,
                        afterDeploy ? installed.Version : requestedVersion, token);
                    if (afterDeploy && ready) StartStage(_text.Get("launchStarting"));
                    return ready;
                },
                install: async onDeployment =>
                {
                    var port = await EnsureInstalledAsync(job, repo, requestedVersion, requiredExtras, token, onDeployment);
                    if (port is null) return false;
                    installed = port;
                    settings = _settingsSession.Current;
                    return true;
                },
                deployed: RenderRepositorySelection,
                cacheReady: () =>
                {
                    shaderCheck = _shaderPreflight.BeforeExtras(job, settings, installed, adapter, _settingsSession, _launchWrites);
                    return PreflightCacheDirAsync(job, repo, installed, token);
                },
                extrasReady: () => EnsureExtrasAsync(job, installed, repo, requiredExtras, token),
                compile: async () =>
                {
                    if (!_shaderPreflight.AfterExtras(shaderCheck, job, settings, installed, _launchWrites))
                        return (PrecompileOutcome.Skipped, shaderCheck.Translated);
                    compiled = true;
                    await memory.PrepareAsync("precompile", _text.Get("launchPrecompiling"), token);
                    return (await CompileShadersAsync(job, adapter, settings, installed, token), shaderCheck.Translated);
                }, token);
            switch (step)
            {
                case LaunchStep.Aborted:
                    return;
                case LaunchStep.PathFailed:
                    job.Finish(LauncherJobState.Failed, null, _launchHintOverride);
                    return;
                case LaunchStep.ExtrasCancelled:
                    job.Finish(LauncherJobState.Cancelled);
                    SetLaunchHint(null);
                    UpdateLaunchAvailability();
                    return;
                case LaunchStep.Deployed:
                    job.Finish(LauncherJobState.Done, installed);
                    await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                    UpdateLaunchAvailability();
                    bool needsCompileAfterDeploy = ShaderPreflight.SupportsLaunchPrecompile(VersionFor(repo, installed.Version), adapter,
                        settings, repo, installed.Version) && settings.Precompile.OnLaunch && !_shaderPreflight.ShadersReady(_settingsSession.Current, repo, installed.Version);
                    string deployNextText = needsCompileAfterDeploy
                        ? TextOrFallback("launchDeployCompleteCompileHint", "部署完成，请再次点击「编译着色器」")
                        : TextOrFallback("launchDeployCompleteLaunchHint", "部署完成，请再次点击「启动游戏」");
                    SetLaunchHintSticky(deployNextText);
                    ShowLauncherNotice("launch.nextStep", _text.Get("launchDeployNow"), deployNextText);
                    return;
                case LaunchStep.Compiled:
                    job.Finish(LauncherJobState.Done);
                    await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                    // 编译完不写死一句「着色器已就绪」：构建 / 游戏路径 / 预热三段一起给，
                    // 缺游戏路径导致预热被跳过时，这里就不会再冒出「已就绪」（issue #43 第 4 条）。
                    UpdateLaunchHint();
                    UpdateLaunchAvailability();
                    string compileNextText = TextOrFallback("launchCompileCompleteLaunchHint", "着色器预编译完成，请再次点击「启动游戏」");
                    SetLaunchHintSticky(compileNextText);
                    ShowLauncherNotice("launch.nextStep", _text.Get("launchCompileShaders"), compileNextText);
                    return;
            }

            stages.FailureStage = "launch-plan";
            RepositoryVersion? contractVersion = VersionFor(repo, installed.Version);
            RepositoryRecord? repoRecord = ActiveRepositoryCatalog?.Find(repo);
            PortLaunchProfile? portProfile = LauncherPortProfiles.ResolveForRepo(
                repo, contractVersion, repoRecord, installed.PortDir);

            destination = await stages.ConfirmProfileAsync(compiled,
                prompt: null,
                () => !ReferenceEquals(shaderCheck.Contract, VersionFor(repo, installed.Version)),
                () => EnsureExtrasAsync(job, installed, repo, requiredExtras, token), token);
            if (destination != LaunchStep.Ready)
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                if (destination == LaunchStep.ExtrasCancelled) UpdateLaunchAvailability();
                return;
            }

            token.ThrowIfCancellationRequested();
            StartStage(_text.Get("launchStarting"));

            // 有适配器才按它的取值修正参数；本站仓库没有适配器，参数保持原样。
            var prepared = GameLaunchPlanner.Prepare(job, repo, settings, installed, adapter, contractVersion,
                portProfile, trial, _repositories.Current, _settingsSession, out var failure, out var contractError);
            if (prepared is null)
            {
                if (failure == PlanFailure.SelectionChanged)
                    throw new InvalidOperationException(_text.Get("recoverySelectionChanged"));
                if (failure == PlanFailure.Contract) ReportLaunchJobFailure(job, "launch-plan", contractError);
                else ReportLaunchJobFailure(job, "launch-executable", operation: failure.ToString());
                string detail = failure switch
                {
                    PlanFailure.Missing => string.Format(CultureInfo.CurrentCulture,
                        _text.Get("launchMissingExeFormat"), installed.PortDir),
                    PlanFailure.XboxTitle => _text.Get("launchXboxTitleAsPort"),
                    _ => contractError.Length > 0 ? contractError : _text.Get("launchNoLaunchContract")
                };
                await FailAsync(_text.Get("launchFailedTitle"), detail).ConfigureAwait(true);
                return;
            }
            var (plan, planSettings, nerrNative, isLarpFamily, larpGpu) = prepared;
            if (multiplayer is not null && (!multiplayer.MatchesExecutable(plan.Exe) || nerrNative ||
                !multiplayer.Matches(repo, requestedVersion, installed)))
                throw new InvalidOperationException(MpText("recheck"));
            var activeParams = planSettings.EffectiveParamsFor(repo);
            var larpOutput = isLarpFamily ? new LauncherLarpLaunch.Output() : null;
            var mode = isLarpFamily ? await ChooseLarpModeAsync(plan, token) : LarpSafeMode.Choice.Automatic;
            if (mode == LarpSafeMode.Choice.Cancel)
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(_text.Get("launchCancelled"));
                return;
            }
            token.ThrowIfCancellationRequested();
            var checkedPlan = await RunSmartPreflightAsync(job, repo, installed, plan, mode, token);
            token.ThrowIfCancellationRequested();
            if (checkedPlan is null)
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(_text.Get("launchCancelled"));
                return;
            }
            plan = checkedPlan;
            if (trial?.Conflict(portProfile, activeParams, plan) is { } conflict)
            {
                string option = portProfile?.FindOption(conflict)?.Label(_text.Language) ?? RecoveryLabel(conflict);
                string reason = string.Format(_text.Get("recoveryTrialConflict"), option);
                job.Finish(LauncherJobState.Cancelled, null, reason);
                await FailAsync(_text.Get("launchFailedTitle"), reason);
                return;
            }
            if (larpOutput is not null || LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
                await PrepareLarpShaderHeapAsync(plan, larpGpu, token, repo, job, interactive: true).ConfigureAwait(true);

            token.ThrowIfCancellationRequested();
            prepared.SyncMenu(job, repo, plan, trial, portProfile);

            stages.FailureStage = "launch-save";
            var save = LaunchSavePreparation.Apply(settings, repo, plan.Env, plan.Exe,
                () => _settingsSession.PersistSaveSelection(settings, false), line => job.Log(line), token);
            if (save.ProfileUnavailable)
            {
                await FailAsync(_text.Get("launchFailedTitle"), _text.Get("savesProfileUnavailable"));
                return;
            }
            if (save.Failure is { } pendingSave)
            {
                if (!string.IsNullOrEmpty(pendingSave.DiagnosticReason))
                    job.Log($"存档同步被拦截（{pendingSave.FailureOperation ?? "unknown"} / {pendingSave.DiagnosticReason}）", "warn");
                ReportLaunchJobFailure(job, "launch-save", operation: pendingSave.FailureOperation);
                string guidance = SaveFailureGuidance(pendingSave.FailureOperation, pendingSave.Error);
                if (save.CanSkip)
                {
                    bool skipped = await HandleRecoverableSaveFailureAsync(job, settings, repo, guidance, token)
                        .ConfigureAwait(true);
                    if (!skipped)
                        return;
                }
                else
                {
                    await FailAsync(_text.Get("launchFailedTitle"), guidance).ConfigureAwait(true);
                    return;
                }
            }

            var (cloud, stopForSave) = await PrepareCloudSaveAsync(repo, plan, operation, token);
            token.ThrowIfCancellationRequested();
            if (stopForSave)
            {
                await FailAsync(_text.Get("launchFailedTitle"), _text.Get("savesCloudReplaceFailed"));
                return;
            }
            await memory.PrepareAsync("launch", _text.Get("launchStarting"), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            // Capture the port's output so a refusal ("invalid value for --res", a missing
            // DLL) shows up in the console and the log instead of vanishing.
            stages.FailureStage = "launch-process";
            var gameJob = job;
            var recoveryCapture = multiplayer is null
                ? prepared.CaptureAsync(_recovery, plan, trial, mode, installed, portProfile) : null;

            // 插件 Mod 与会话记账统一走 MainWindow.PluginSession：
            // ApplyMods → NotifyLaunching 在这里，NotifyStarted 在进程起来之后，NotifyExited 在退出监视里。
            attempt = await BeginPluginLaunchAsync(plan, repo, installed.Version, note => job.Log(note));
            if (!attempt.IsVisible || RequiredUpdateBlocking) throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();

            if (multiplayer is not null)
            {
                // Recheck after plugin contributions and asynchronous preflight. No await
                // separates this selection check from process creation.
                bool ready = await multiplayer.CheckFilesAsync(plan.Exe, token);
                token.ThrowIfCancellationRequested();
                if (!attempt.IsVisible || RequiredUpdateBlocking || _closed || _exitRequested)
                    throw new OperationCanceledException();
                if (!ready || !MultiplayerSelectionMatches(multiplayer))
                    throw new InvalidOperationException(MpText("recheck"));
            }

            PreparedLaunch.LogPlan(job, plan);
            // 日志模式：输出照样回显到这里，同时多开一个命令行窗口显示同一份内容。
            bool showConsole = settings.Ui.LogMode;
            if (showConsole)
                job.Log("日志模式：命令行窗口已打开，输出会同时显示在那里");
            int scoutEpoch = Volatile.Read(ref _scoutEpoch);
            var scoutDispatcher = DispatcherQueue;
            bool CanSampleRun() => scoutEpoch == Volatile.Read(ref _scoutEpoch)
                && string.Equals(_settingsSession.Current.Telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase);
            var benchmarkFpsObserver = new FallbackFpsCollector();
            // stdout may arrive synchronously before TrackGameRunAsync installs the real gate.
            benchmarkFpsObserver.AttachActivityGate(static () => false);
            string runVersion = installed.Version;
            string runPortDir = installed.PortDir;
            var reportAttempt = attempt;
            var windowObservation = StartupWindowObservation.Unknown;
            // Only the notices share a turn. Sampling and uploads stay independent.
            var pairedScout = cloud != null && CanSampleRun() ? new StarScoutReportHost { WaitForBackup = true } : null;
            var run = new GameRunSampling(reportAttempt, _modules.GameLaunch, owner =>
                WatchGameExitAsync(reportAttempt, plan, repo, larpOutput, larpGpu, sampling: owner,
                    benchmarkFpsObserver: benchmarkFpsObserver,
                    exitedBeforeWindow: windowObservation == StartupWindowObservation.ExitedBeforeWindow,
                    runVersion: runVersion, runContract: contractVersion, runPortDir: runPortDir,
                    multiplayer: multiplayer is not null,
                    recoveryCapture: windowObservation == StartupWindowObservation.Seen ? recoveryCapture : null,
                    cloud: cloud, pairedScout: pairedScout));
            sampling = run;
            int gameGeneration = _stageGeneration;
            var settingsRun = attempt.Settings;
            var processEnvironment = LarpSafeMode.EnvironmentFor(plan, mode);
            if (multiplayer is not null)
                processEnvironment = LauncherLarpLaunch.MultiplayerEnvironmentFor(plan.Exe, processEnvironment,
                    multiplayer.Server.Address, multiplayer.Server.IsOfficial);
            Process StartProcess() => LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir,
                processEnvironment,
                line =>
                {
                    if (larpOutput is not null && LarpSafeMode.IsBanner(line))
                        scoutDispatcher.TryEnqueue(() => ConfirmGameSafeMode(settingsRun));
                    larpOutput?.Observe(line);
                    if (CanSampleRun()) benchmarkFpsObserver.ObserveText(line);
                    gameJob.LogGameOutput(line);
                    // 游戏自己在启动阶段也会打进度（着色器缓存、管线预热），一起塞进加载动画。
                    ApplyGameStartupLine(line, gameGeneration);
                }, showConsole);
            Task<Process?> ObserveChildAsync(Process wrapper, CancellationToken cancellation)
            {
                UpdateForceStopButton();
                return GameWindowObserver.ObserveNerrGameAsync(wrapper, runPortDir, cancellation);
            }
            var started = await GameProcessHandoff.StartAsync(attempt, StartProcess,
                nerrNative ? ObserveChildAsync : null,
                wrapper => _forceStoppedByUser || !ReferenceEquals(_gameProcess, wrapper) || _closeRequests.Requested(wrapper),
                token, TimeProvider.System);
            if (started is not { } game)
                throw new IOException(_text.Language switch
                {
                    "en" => "No game window was detected. Check Nerr's preparation log before retrying.",
                    "ja" => "ゲーム画面を確認できません。Nerr の準備ログを確認してから再試行してください。",
                    "zh-TW" or "zh-Hant" => "未偵測到遊戲視窗。請檢查 Nerr 的準備記錄後再試。",
                    _ => "未检测到游戏窗口，请检查 Nerr 的准备日志后重试。"
                });
            var (startedProcess, runStartedAt) = game;
            if (multiplayer is not null)
                _modules.GameLaunch.TryRun("multiplayer.history", () => RecordMultiplayerLaunch(multiplayer.Server));
            if (nerrNative) job.Log("已识别 Nerr Native 游戏窗口。");
            // 采样与退出观察共用同一次启动的版本和结局，准备任务取消不代表游戏已退出。
            var sampler = LauncherBenchmarkCollector.TrackGameRunAsync(
                startedProcess,
                repo,
                runVersion,
                LauncherLaunch.DescribeArgv(plan.Args),
                CanSampleRun,
                _modules.Token,
                benchmarkFpsObserver,
                plan.Env,
                activeParams,
                runStartedAt,
                run.Outcome,
                feedback => scoutDispatcher.TryEnqueue(() =>
                    ShowScoutCaptureFeedback(feedback, launchGeneration, scoutEpoch)),
                payload => run.QueueMetricsAsync(action => scoutDispatcher.TryEnqueue(action.Invoke),
                    () => RecordPersonalMetricsAsync(reportAttempt, payload, CanSampleRun)), pairedScout);
            _ = run.ObserveSamplerAsync(sampler);
            UpdateForceStopButton();
            if (!_launchWrites.TryRecordLaunch())
                LauncherLog.Write("launch", "游戏已启动，本次启动统计未保存。");
            _ = _modules.GameLaunch.RunAsync("launch.telemetry", () =>
                LauncherTelemetryClient.ReportGameLaunchAsync(repo, LauncherBuildInfo.DisplayVersion, CancellationToken.None));
            job.SetProgress(100, "started", plan.Exe);
            job.Finish();

            // 等游戏自己的窗口出来再收起动画；进程提前退出或超时就照常收尾。
            windowObservation = await GameWindowObserver.ObserveStartupWindowAsync(startedProcess, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            bool exitedBeforeWindow = windowObservation == StartupWindowObservation.ExitedBeforeWindow;
            if (CanSampleRun()) benchmarkFpsObserver.StartupWindow = windowObservation;
            if (!ReferenceEquals(_gameProcess, startedProcess)) return;
            if (!exitedBeforeWindow && !_forceStoppedByUser)
                _launchWrites.RecordLaunchedDirectory(repo, runPortDir);
            await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (!_closeRequests.Requested(startedProcess))
            {
                SetLaunchHint(_text.Get("launchRunning"));
                MinimizeToTaskbarForGame();
            }
            _ = run.ObserveExitAsync(preparationCompleted: true);
        }
    }

    private async Task FinishLaunchUiAsync(LauncherJob job, string repo, LaunchStep destination)
    {
        _modules.Repository.TryRun("launch.resume-content", ResumeDeferredContentCheck);
        if (_resumeSilentUpdate) _modules.Update.TryRun("launch.resume-update", ResumeSilentUpdate);
        if (_closed || _exitRequested) return;
        _modules.GameLaunch.TryRun("launch.stop-stage", StopStage);
        await _modules.GameLaunch.RunAsync("launch.restore", () => ReturnFromLaunchLoadingAsync());
        if (_closed || _exitRequested) return;
        _modules.GameLaunch.TryRun("launch.availability", UpdateLaunchAvailability);
        _modules.GameLaunch.TryRun("launch.stop-button", UpdateForceStopButton);
        OpenPreflightDestination(job);
        if (destination == LaunchStep.OpenFullSettings)
            OpenLaunchParamsSettingsForRepo(repo);
        else if (destination == LaunchStep.AskAi && LauncherAuth.IsSignedIn)
        {
            FlushToolPalette();
            AiChatDrawer.OpenGraphicsQuestion(repo, _text.Language, LaunchButton, _reduceMotion);
        }
    }

    /// <summary>收起主页浮层并直接打开「设置 → 启动参数」到指定仓库的专项配置页。</summary>
    private void OpenLaunchParamsSettingsForRepo(string repo)
    {
        if (_closed)
            return;

        var settings = _settingsSession.Current;
        if (!string.Equals(settings.Ui.SelectedRepo, repo, StringComparison.OrdinalIgnoreCase))
        {
            if (!_settingsSession.Edit(target => target.Ui.SelectedRepo = repo))
            {
                ShowLauncherNotice("settings.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed"));
                return;
            }
        }
        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        try
        {
            PreferencesPane.Open(LaunchButton, SuppressPageMotion, _text.Get, "launchParams");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("ui", $"打开专项启动参数设置页失败：{error.Message}");
            RefreshMainInteractive();
            UpdateFocusTargets();
        }
    }

    /// <summary>打开仓库面板（没选仓库时点击启动按钮就是这一步）。</summary>
    private void OpenRepositoryPicker()
    {
        RepositoryPicker.FocusTargetButton.Focus(FocusState.Keyboard);
        SuppressNextRepositoryPickerOpenSound();
        RepositoryPickerPanel.Show(SelectedRepository);
    }

    /// <summary>
    /// 部署段：把选中仓库的（选中或最新）版本下到一个按仓库 / 版本 / 构建隔离的目录，
    /// 校验通过后登记，同时补一条旧版启动路径需要的 InstalledPort。
    /// </summary>
    private async Task<InstalledPort?> EnsureInstalledAsync(LauncherJob job, string repo,
        string wanted, RequiredExtraPolicy requiredExtras, CancellationToken token, Action onDeployment)
    {
        var settings = _settingsSession.Current;
        var installed = _settingsSession.Current.FindInstalled(repo);
        string targetVersion = wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty;
        var download = new RepositoryDownloadTrace(VersionFor(repo, targetVersion)?.Name);
        bool needsInstall = RepositoryInstallAction(installed, wanted) is not null;
        if (!needsInstall)
        {
            bool retired = VersionFor(repo, targetVersion) is { Retired: true };
            if (!retired && !installed!.IsAdopted) return installed;
            using var check = _updateCoordinator.Track("verify", _text.Get("launchVerifying"),
                $"{repo} {targetVersion}", isUpdate: false, canCancel: false, parent: token);
            var verified = await _repositories.Registration.VerifyCurrentAsync(
                ActiveRepositoryCatalog, installed!, repo, targetVersion, token);
            check.Complete(verified is not null, verified is null ? _text.Get("taskCenterVerifyFailed") : null);
            if (verified is not null) return verified;
            if (retired)
            {
                const string localInvalid = "已下架版本的本地文件未通过校验，无法启动。请重新选择仓库版本或重新安装。";
                ReportLaunchJobFailure(job, "deploy-install", localInvalid, operation: "NoVersion", download: download);
                job.Log(localInvalid, "error");
                await FailAsync(_text.Get("launchDeployFailedTitle"), localInvalid).ConfigureAwait(true);
                return null;
            }
            // A damaged imported executable may still be repaired from the catalog.
            wanted = targetVersion;
        }

        // A same-version repair also follows the deployment / one-click setting.
        onDeployment();
        // A repair can be discovered after the initial launch checks.
        if (_inlineLaunchLoading && _buttonInstallAction is null)
            SetLaunchButtonState(starting: true, "launchDeployNow");
        string action = _text.Get(RepositoryInstallAction(installed, wanted) ?? "launchDeployNow");
        StartStage(action);
        int downloadGeneration = _stageGeneration;
        var progress = new RepositoryProgress(value =>
        {
            if (downloadGeneration != _stageGeneration || _closed || token.IsCancellationRequested ||
                !ReferenceEquals(_preparation.Job, job) || job.State != LauncherJobState.Running)
                return;
            double? stagePercent = LaunchProgressPresentation.StagePercent(value.Received, value.Total);
            string text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchDownloadingFormat"),
                LauncherPaths.FormatBytes(value.Received), LauncherPaths.FormatBytes(value.Total));
            text = LauncherConnectionText.WithTransfer(_text.Language, text, value);
            job.SetProgress((stagePercent ?? 0) / 100 * DeployBandEnd, action, text);
            UpdateStageCaption(text, stagePercent);
        });

        var deployment = await LaunchDeployment.InstallAsync(job, repo, wanted, settings, _settingsSession,
            _repositories, _updateCoordinator, _text, download, progress, () => LauncherAuth.AccessToken,
            BeginUnifiedDownloadBatch, id => _buttonDownloadId = id, async error =>
            {
                ReportLaunchJobFailure(job, "deploy-catalog", error: error,
                    operation: error is OperationCanceledException ? "Timeout" : null, download: download);
                await FailAsync(_text.Get("launchDeployFailedTitle"), error.Message).ConfigureAwait(true);
            }, error => ReportLaunchJobFailure(job, "deploy-download", error: error, operation: "Timeout",
                download: download), token);
        if (deployment is null) return null;
        var (result, registered, local, deploymentCancelled) = deployment;
        if (!result.Ok)
        {
            if (result.Failure != RepositoryInstallFailure.Settings) token.ThrowIfCancellationRequested();
            string stage = result.Failure is RepositoryInstallFailure.Network or RepositoryInstallFailure.Quota
                or RepositoryInstallFailure.Authorization ? "deploy-download" : "deploy-install";
            if (result.Failure != RepositoryInstallFailure.MirrorQuota)
                ReportLaunchJobFailure(job, stage, result.Message, error: result.Cause, operation: result.Failure.ToString(), download: download);
            job.Log(result.Message, "error");
            await FailAsync(_text.Get("launchDeployFailedTitle"), DescribeInstallFailure(result), result.PublicDownload404)
                .ConfigureAwait(true);
            return null;
        }

        if (local) token.ThrowIfCancellationRequested();
        if (!token.IsCancellationRequested && !deploymentCancelled && !_closed)
        {
            _buttonDownloadId = null;
            ShowInstallProgress(_text.Get("launchVerifying"), 100);
            StartStage(_text.Get("launchVerifying"));
            job.SetProgress(VerifyBandEnd, "校验通过", result.Build?.Directory ?? string.Empty);
        }

        var port = registered ?? throw new IOException("仓库安装登记未完成");
        settings = _settingsSession.Current;
        // 更新版本后按契约与本地已有缓存判断是否可直接复用，避免无谓提示重跑着色器。
        bool unsupported = VersionFor(repo, port.Version) is { ShaderCache.Supported: false };
        if (unsupported || (settings.Precompile.CacheMode != "perPort" && _shaderPreflight.HasReusableLocalCache(settings, repo)))
        {
            if (!_repositories.Registration.TryMarkCache(port, settings, unsupported))
                job.Log("仓库已安装，着色器状态未保存，下次启动时重新检查", "warn");
            else if (!unsupported)
                job.Log($"本地缓存已有可复用的着色器产物（{_shaderPreflight.PrecompileDirectories(settings, repo).Cache}），升级版本后无需重跑着色器预编译");
        }
        token.ThrowIfCancellationRequested();

        // 装完立刻对齐选择并落盘：即使后续用户取消可选组件安装，主按钮与副标题也与磁盘实际装好的版本保持一致。
        RepositoryPickerPanel.AdoptSelection(repo, port.Version);
        NotifyModBridgeChanged();
        _pluginHost?.Events.RaiseRepositoryChanged(repo, repo);
        UpdateLaunchAvailability();

        // 部署登记已完成。取消补装只结束本次启动，保留已安装的端口供下次修复。
        if (deploymentCancelled)
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }
        if (!await EnsureExtrasAsync(job, port, repo, requiredExtras, token, local ? null : result.Build).ConfigureAwait(true))
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }

        return port;
    }

    private string DescribeInstallFailure(RepositoryInstallResult result) => result.Failure switch
    {
        RepositoryInstallFailure.Quota => LauncherAuth.IsSignedIn
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)
            : $"{string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)} {_text.Get("repositoryQuotaGuestHint")}",
        RepositoryInstallFailure.Authorization => _text.Get("repositoryAuthExpired"),
        RepositoryInstallFailure.NoBuild => _text.Get("repositoryBuildNoMatch"),
        _ => result.Message.Length > 0 ? result.Message : _text.Get("launchNoDeploySource"),
    };

    /// <summary>
    /// 着色器段：进度来自预编译进程的控制台回执（文件 12 / 345 这类计数），
    /// 汇总到按钮进度的 30–95 之间。
    /// </summary>
    private async Task<PrecompileOutcome> CompileShadersAsync(LauncherJob job, LauncherAdapter? adapter, LauncherSettings settings,
        InstalledPort installed, CancellationToken token)
    {
        string repo = installed.Repo;
        StartStage(_text.Get("launchPrecompiling"));
        job.SetProgress(VerifyBandEnd, "编译着色器");

        var warmup = ShaderWarmup.Prepare(job, adapter, settings, installed, VersionFor(repo, installed.Version),
            _repositories.Current, _gamePaths, _launchWrites, out string? caption);
        if (warmup is null)
        {
            if (caption is not null) UpdateStageCaption(caption);
            return PrecompileOutcome.Skipped;
        }
        var contract = warmup.Contract;
        double band = ShaderBandEnd - VerifyBandEnd;
        var stageStartedAt = DateTime.UtcNow;
        int shaderGeneration = _stageGeneration;
        using var shaderTask = _updateCoordinator.Track("shader", _text.Get("launchPrecompiling"),
            $"{repo} {installed.Version}", isUpdate: false, parent: token);
        using var shaderCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, shaderTask.Token);
        token = shaderCancellation.Token;
        var progress = new Progress<PrecompileProgress>(value =>
        {
            if (shaderGeneration != _stageGeneration || _closed || token.IsCancellationRequested ||
                !ReferenceEquals(_preparation.Job, job) || job.State != LauncherJobState.Running)
                return;
            double percent = VerifyBandEnd + band * Math.Clamp(value.Percent, 0, 100) / 100;
            // 着色器计数（N shaders in the cache）优先：它才是端口真正在推进的那个数。
            // 管线阶段优先：着色器翻译完之后，才是这段几万条管线的活。
            string text;
            if (value.PipelineTotal > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                    value.Pipelines, value.PipelineTotal);
                if (value.MinutesLeft is { } minutes)
                    text += " · " + string.Format(CultureInfo.CurrentCulture, _text.Get("launchMinutesLeft"), minutes);
            }
            else if (value.Shaders > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderCountFormat"), value.Shaders);
            }
            else if (value.Total > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Total);
            }
            else
            {
                text = value.Current > 0
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Current)
                    : _text.Get("launchPrecompiling");
            }
            // 没有数字的行不能把已经显示的计数冲掉。
            // 端口一分多钟才跳一次计数；没有数字的行（"Preloading shaders…" 之类）不能把已经显示的
            // 「已完成 N」冲掉，否则看起来像退回了「正在启动预编译进程」。
            if (value.PipelineTotal > 0 || value.Pipelines > 0 || value.Shaders > 0 || value.Total > 0 || value.Current > 0)
            {
                double? shown = value.PipelineTotal > 0
                    ? LaunchProgressPresentation.StagePercent(value.Pipelines, value.PipelineTotal)
                    : value.Shaders > 0 ? null : LaunchProgressPresentation.StagePercent(value.Current, value.Total);
                UpdateStageCaption(text, shown);
            }
            shaderTask.ReportStatus(text, value.Percent);
            job.SetProgress(percent, "编译着色器", text);

        });

        if (contract is not null && LauncherLarpLaunch.IsPackage(contract.Exe))
        {
            var larpGpu = LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect());
            await PrepareLarpShaderHeapAsync(contract.Exe, contract.Args, contract.Workdir, larpGpu, token)
                .ConfigureAwait(true);
        }

        // 日志模式：预编译进程自己开命令行窗口，输出直接给它，不再拉到启动器面板里。
        var precompileResult = await warmup.RunAsync(job, adapter, settings, installed, stageStartedAt,
            _gamePaths, _launchWrites, progress, token).ConfigureAwait(true);
        var outcome = ShaderOutcome.Resolve(precompileResult.Ok, contract?.RequireBeforeLaunch == true, token);
        if (!precompileResult.Ok)
        {
            string error = precompileResult.Error;
            shaderTask.Complete(false, error);
            if (token.IsCancellationRequested)
                return PrecompileOutcome.Aborted;
            // 预编译是优化而不是启动前置条件：默认记 warn 并继续启动游戏，不把「已预热」写进状态；
            // 只有契约显式声明 requireBeforeLaunch=true 时才拦住启动。
            if (outcome == PrecompileOutcome.Aborted)
            {
                ReportLaunchJobFailure(job, "precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, operation: "Required");
                await FailAsync(_text.Get("launchFailedTitle"), error).ConfigureAwait(true);
                return PrecompileOutcome.Aborted;
            }
            // An optional compiler failure does not consume a subsequent launch failure.
            if (ReferenceEquals(_preparation.Job, job) && !_closed && !_forceStoppedByUser && job.State != LauncherJobState.Cancelled)
                OperationReports.ReportLaunchFailure("precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, repo: repo,
                    operation: "Optional",
                    elapsedSeconds: (DateTime.UtcNow - stageStartedAt).TotalSeconds);
            job.Log($"预编译未完成（{error}），本次跳过预编译并继续启动游戏（下次启动会自动重试）", "warn");
        }
        else shaderTask.Complete();
        return outcome;
    }

    private RepositoryVersion? VersionFor(string repo, string version) =>
        ActiveRepositoryCatalog?.Find(repo)?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));

    /// <summary>展开契约用的路径上下文：安装目录、游戏目录、缓存、数据目录、仓库 slug 与设置参数。</summary>
    private VersionContractContext BuildContractContext(InstalledPort installed, RepositoryVersion? version = null) =>
        LauncherLaunch.BuildContractContext(installed, _settingsSession.Current, version);

    // ---------------------------------------------------------------- 端口的可选组件（extras）

    private readonly LaunchExtraChoices _extraChoices;

    private async Task<bool> EnsureExtrasAsync(LauncherJob job, InstalledPort installed, string repo,
        RequiredExtraPolicy requiredExtras, CancellationToken token, InstalledBuild? deployment = null)
    {
        if (VersionFor(repo, installed.Version) is not { } version)
            return true;
        if (deployment is null && version.Extras.Count == 0 && !version.InvalidRequiredExtras)
            return true;
        var context = BuildContractContext(installed, version);
        var required = new LaunchRequiredExtras(_updateCoordinator, _extraChoices, _settingsSession.Read,
            _text, Localized, () => _closed, async (title, detail) =>
            {
                using (EnterPreLaunchDialogScope()) await ShowErrorDialogAsync(title, detail);
            }, AskAdoptedMissingExtrasAsync, AskRequiredExtraAsync, StartStage,
            caption => SetGameLaunchLoadingStatus(caption, null), StopStage);
        return await required.EnsureAsync(job, installed, repo, requiredExtras, token, version,
            context, deployment is not null, (resolved, environment) => EnsureOptionalExtrasAsync(
                job, installed, repo, version, context, resolved, environment, token, deployment));
    }

    private async Task<bool> AskAdoptedMissingExtrasAsync(string missingList, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || Root.XamlRoot is not { } root)
            return false;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = string.Format(CultureInfo.CurrentCulture, _text.Get("adoptedExtraMissingBody"), missingList);
        var dialog = LauncherDialog.Create(root, theme, _text.Get("adoptedExtraMissingTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get("requiredExtraOnce"),
            closeButtonText: _text.Get("cancel"));
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (token.IsCancellationRequested || _closed) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "extras");
        token.ThrowIfCancellationRequested();
        return !_closed && result == ContentDialogResult.Primary;
    }

    private async Task<RequiredExtraChoice> AskRequiredExtraAsync(string name, RequiredExtraPrompt prompt,
        CancellationToken token, bool mirrorQuota)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || Root.XamlRoot is not { } root)
            return RequiredExtraChoice.Cancel;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = string.Format(CultureInfo.CurrentCulture, _text.Get(prompt switch
        {
            RequiredExtraPrompt.Install => "requiredExtraInstall",
            RequiredExtraPrompt.Retry => "requiredExtraFailed",
            _ => "requiredExtraIntegrity",
        }), name);
        if (mirrorQuota)
            body += "\n\n" + LauncherConnectionText.Get(_text.Language, "quotaRefused");
        var dialog = LauncherDialog.Create(root, theme, _text.Get("requiredExtraTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get(prompt == RequiredExtraPrompt.Install ? "updateInstall" : "themeStoreRetry"),
            secondaryButtonText: prompt == RequiredExtraPrompt.Retry ? _text.Get("requiredExtraOnce") : null,
            closeButtonText: _text.Get("cancel"));
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (token.IsCancellationRequested || _closed) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "extras");
        token.ThrowIfCancellationRequested();
        if (_closed) return RequiredExtraChoice.Cancel;
        return result switch
        {
            ContentDialogResult.Primary => RequiredExtraChoice.Install,
            ContentDialogResult.Secondary when prompt == RequiredExtraPrompt.Retry => RequiredExtraChoice.ContinueOnce,
            _ => RequiredExtraChoice.Cancel,
        };
    }

    private async Task<bool> EnsureOptionalExtrasAsync(LauncherJob job, InstalledPort installed, string repo,
        RepositoryVersion version, VersionContractContext context, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyDictionary<string, string> contractEnvironment, CancellationToken token, InstalledBuild? deployment)
    {
        _extraChoices.Begin(_launchFlowGeneration);

        var settings = _settingsSession.Current;
        string exe = Path.Combine(installed.PortDir, installed.Exe);

        var detectedDone = new List<(string Id, string State)>();
        var staleLegacySkips = new List<string>();
        var pending = new List<PendingRepositoryExtra>();
        var gpus = LauncherGpuInventory.Detect();

        foreach (RepositoryExtra extra in version.Extras)
        {
            token.ThrowIfCancellationRequested();
            if (extra.Required) continue;
            // An offline repository snapshot may still advertise the former Workshop component.
            if (extra.Id.Equals(LauncherWorkshopStore.EmotesExtra, StringComparison.OrdinalIgnoreCase)) continue;

            // 契约说这个档位用不着（dlss = off、fgType = off 之类），那就别下。
            if (extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (RepositoryExtras.ShouldSkipForGpu(extra, resolved, gpus, out string gpuSkipReason))
            {
                job.Log($"可选文件 {extra.Id}：{gpuSkipReason}", "debug");
                continue;
            }

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
            {
                job.Log($"可选文件 {extra.Id}：契约的 target 展开为空（{extra.Target}），跳过", "warn");
                continue;
            }

            string state = _extraChoices.ExtraState(settings, repo, extra.Id);
            bool isSeedExtra = RepositoryExtras.IsPipelineSeedExtra(extra);
            if (await RepositoryExtras.IsOptionalInstalledForLaunchAsync(state, target, extra, installed.PortDir, token))
            {
                job.Log($"可选文件 {extra.Id}：已就绪（{target}）", "debug");
                if (!isSeedExtra && extra.Source is not { Files.Count: > 0 }
                    && !RepositoryExtras.IsSettledState(state, target, extra.Marker))
                    detectedDone.Add((extra.Id, RepositoryExtras.DoneState));
                continue;
            }

            // 兼容旧版：旧版点过「不再提示」会留下 extra.<id>=skip，旧版下载偶发失败会留下 failed@ 30 分钟退避；
            // 自动清掉这些历史标记，允许玩家重新点击启动时立刻重试补全必选/可选组件。
            if (RepositoryExtras.IsSkipState(state)
                || state.StartsWith("failed@", StringComparison.OrdinalIgnoreCase))
            {
                staleLegacySkips.Add(extra.Id);
                job.Log($"可选文件 {extra.Id}：已清除旧版跳过/失败退避标记，重新加入本次组件勾选清单", "info");
            }

            if (_extraChoices.Skipped(repo, extra.Id))
            {
                job.Log($"可选文件 {extra.Id}：本次启动已暂时跳过或刚尝试失败，不再重复提示", "debug");
                continue;
            }

            string extraTitle = Localized(extra.Titles, extra.Id);
            string extraBody = Localized(extra.Bodies, string.Empty);
            long extraBytes = RepositoryExtras.ExtraSizeBytes(extra);
            if (extra.Source is { } source && DownloadPackageCache.Contains(source.Sha256, source.SizeBytes))
            {
                extraBody = _text.Get("modsFromCache") + " · " + extraBody;
                extraBytes = 0;
            }
            pending.Add(new PendingRepositoryExtra(extra, target, isSeedExtra, extraTitle, extraBody, extraBytes));
        }

        if (staleLegacySkips.Count > 0)
            _extraChoices.ClearExtraStates(repo, staleLegacySkips);
        if (detectedDone.Count > 0)
            _extraChoices.MarkExtraStates(repo, detectedDone);

        var mods = deployment == null ? null :
            await DeploymentMods.AddChoicesAsync(_updateCoordinator, _settingsSession.Current, deployment, _text, pending, token);
        if (pending.Count == 0)
            return true;

        if (_closed)
            return false;

        IReadOnlyList<PendingRepositoryExtra>? selectedMods = null;
        IReadOnlyList<PendingRepositoryExtra> toInstall = [];
        IReadOnlyList<PendingRepositoryExtra>? rememberSelected = null;
        IReadOnlyList<PendingRepositoryExtra>? rememberUnselected = null;
        bool rememberChoice = string.Equals(_extraChoices.ProfileValue(settings, repo, RepositoryExtras.RememberKey), "1",
            StringComparison.OrdinalIgnoreCase);
        if (rememberChoice)
        {
            // 记住过就直接沿用上次的勾选，不再弹清单：明确勾过的装，明确取消的跳过，
            // 契约后来新增的条目按类别默认（组件装、Mod 不装）。
            HashSet<string> chosen = RepositoryExtras.ParseIdList(_extraChoices.ProfileValue(settings, repo, RepositoryExtras.ChosenKey));
            HashSet<string> unchosen = RepositoryExtras.ParseIdList(_extraChoices.ProfileValue(settings, repo, RepositoryExtras.UnchosenKey));
            var remembered = new List<PendingRepositoryExtra>(pending.Count);
            foreach (PendingRepositoryExtra item in pending)
            {
                bool install = chosen.Contains(item.Extra.Id)
                               || (!unchosen.Contains(item.Extra.Id) && (!item.Extra.IsMod || item.DefaultMigration));
                if (install)
                    remembered.Add(item);
                else
                    _extraChoices.Skip(repo, item.Extra.Id);
            }
            toInstall = remembered;
            job.Log($"可选组件：沿用记住的勾选（装 {remembered.Count} / 跳过 {pending.Count - remembered.Count}），不再弹窗", "info");
        }
        else if (Root.XamlRoot is { } xamlRoot)
        {
            // 保持游戏载入动画与内联加载态在后台持续运行，不收起也不重建 ThemePlayback：
            // WinUI 3 WebView2 走 DirectComposition 合成，PopupRoot 里的 ContentDialog 自然浮在加载层上方。
            StartStage(TextOrFallback("extraBatchWaitingStatus", "等待选择可选组件"));

            RepositoryExtrasSelection selection;
            using (EnterPreLaunchDialogScope())
            {
                try
                {
                    var theme = LauncherDialogTheme.FromPalette(_palette,
                        _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                    selection = await RepositoryExtrasDialog.ShowAsync(
                        xamlRoot, pending, _text, theme, DispatcherQueue, token).ConfigureAwait(true);
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException
                                                  or InvalidOperationException)
                {
                    if (_closed)
                        return false;
                    token.ThrowIfCancellationRequested();
                    LauncherLog.Write("extras", $"可选组件弹窗未能打开：{error.Message}");
                    job.Log($"可选组件弹窗未能打开（{error.Message}），本次暂时跳过安装", "warn");
                    foreach (PendingRepositoryExtra item in pending)
                        _extraChoices.Skip(repo, item.Extra.Id);
                    return true;
                }
            }

            if (_closed)
                return false;
            token.ThrowIfCancellationRequested();

            if (selection.Action == RepositoryExtrasDialogAction.SkipAllTemporary)
            {
                foreach (PendingRepositoryExtra item in pending)
                {
                    _extraChoices.Skip(repo, item.Extra.Id);
                    job.Log($"可选文件 {item.Extra.Id}：用户选择暂时跳过，本次继续启动", "info");
                }
                return true;
            }

            if (selection.Unselected.Count > 0)
            {
                foreach (PendingRepositoryExtra item in selection.Unselected)
                {
                    _extraChoices.Skip(repo, item.Extra.Id);
                    job.Log($"可选文件 {item.Extra.Id}：用户取消勾选，本次跳过安装", "info");
                }
            }

            toInstall = selection.Selected;

            if (selection.RememberChoice)
            {
                rememberSelected = selection.Selected;
                rememberUnselected = selection.Unselected;
            }
        }

        if (mods != null)
        {
            var selected = toInstall;
            toInstall = selected.Where(p => p.ModId == null).ToList();
            if (selected.Any(p => p.ModId != null))
            {
                // Install repository runtimes before adding workshop files (especially SDL).
                selectedMods = selected;
            }
        }
        if (toInstall.Count == 0 && selectedMods == null)
        {
            if (rememberSelected is not null && rememberUnselected is not null)
            {
                if (_extraChoices.RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                    job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
                else
                    job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
            }
            return true;
        }

        if (toInstall.Count > 0)
        {
            var requiredTargets = version.Extras.Where(item => item.Required)
                .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context)))
                .ToArray();
            var optionalFileTargets = toInstall
                .Where(item => item.Extra.Source is { Files.Count: > 0 })
                .Select(item => (Extra: item.Extra, Target: item.Target))
                .ToArray();
            if (optionalFileTargets.Length > 0
                && !await RepositoryExtras.FileTargetsValidAsync(requiredTargets, optionalFileTargets,
                    installed.PortDir, token))
            {
                job.Log("可选文件目标与必需文件目标冲突，已停止安装以避免覆盖文件", "error");
                if (rememberChoice)
                {
                    bool cleared = _extraChoices.ClearRememberedExtraChoice(repo);
                    job.Log(cleared
                        ? "已清除这组记住的勾选，下次启动会重新询问可选组件"
                        : "当前会话已清除这组记住的勾选，但无法保存清除结果；请在设置里恢复询问后重试",
                        "warn");
                }
                return false;
            }
        }

        if (rememberSelected is not null && rememberUnselected is not null)
        {
            if (_extraChoices.RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
            else
                job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
        }

        using var unifiedBatch = BeginUnifiedDownloadBatch();
        var downloads = new LaunchExtraDownloads(_updateCoordinator, _extraChoices, _text, _settingsSession.Read);
        string? hint = await downloads.InstallAsync(job, repo, installed, exe,
            toInstall.Select(item => (item.Extra, item.Target, Localized(item.Extra.Titles, item.Extra.Id))),
            contractEnvironment, token);
        if (hint is not null) SetLaunchHint(hint);


        if (mods != null && selectedMods != null)
        {
            try
            {
                var warnings = await mods.ApplyAsync(selectedMods, message =>
                {
                    StartStage(message);
                    SetGameLaunchLoadingStatus(message, null);
                    job.Log(message);
                }, token);
                if (warnings != null && !_closed)
                {
                    job.Log(warnings, "warn");
                    using (EnterPreLaunchDialogScope()) await ShowErrorDialogAsync(_text.Get("settingsWorkshop"), warnings);
                }
            }
            finally
            {
                StopStage();
                ReportModTransfers(job, repo, mods.Transfers);
            }
        }
        StopStage();
        return true;
    }

    /// <summary>四语文案：按当前语言，退回简中，再退回给定兜底。</summary>
    private string Localized(IReadOnlyDictionary<string, string> map, string fallback)
    {
        foreach (string key in new[] { _text.Language, "zh-CN", "en", "ja", "zh-Hant", "zh-TW" })
        {
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return fallback;
    }

    private string TextOrFallback(string key, string fallback)
    {
        string value = _text.Get(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    /// <summary>
    /// 存档冲突 / 来源缺失时允许用户显式跳过本次待同步请求并直接启动（不覆盖任何现有存档），
    /// 避免待同步状态卡死后无法进入游戏。
    /// </summary>
    private async Task<bool> HandleRecoverableSaveFailureAsync(LauncherJob job, LauncherSettings settings, string repo,
        string detail, CancellationToken token)
    {
        string title = _text.Get("launchFailedTitle");
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        if (_closed || Root.XamlRoot is not { } xamlRoot)
        {
            SetLaunchHint(null);
            UpdateLaunchAvailability();
            return false;
        }

        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        LauncherVI.Ai.AiErrorContext? askAiContext = null;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(LauncherDialog.Scroll(LauncherDialog.Text(detail, theme, monospace: true)));
        var askAiButton = AskAiButton.ForDialog(_text, theme, _reduceMotion);
        content.Children.Add(askAiButton);

        string skipLabel = _text.Get("launchSaveSkipSyncAction");
        if (string.IsNullOrWhiteSpace(skipLabel) || string.Equals(skipLabel, "launchSaveSkipSyncAction", StringComparison.Ordinal))
            skipLabel = "跳过同步并直接启动";

        var dialog = LauncherDialog.Create(xamlRoot, theme, title, content,
            primaryButtonText: skipLabel,
            secondaryButtonText: _text.Get("errorDialogCopy"),
            closeButtonText: _text.Get("errorDialogClose"),
            defaultButton: ContentDialogButton.Close);
        askAiButton.Click += (_, _) =>
        {
            askAiContext = new LauncherVI.Ai.AiErrorContext(
                Title: title,
                Summary: detail,
                Stage: "launcher_error",
                RepoId: repo);
            dialog.Hide();
        };
        AttachDialogBackSound(dialog);

        ContentDialogResult answer = ContentDialogResult.None;
        _errorDialogOpen = true;
        try
        {
            answer = await LauncherDialog.ShowSerializedAsync(dialog, "ui");
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ui", $"存档失败弹窗异常：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
        }

        if (askAiContext is not null)
        {
            SetLaunchHint(null);
            UpdateLaunchAvailability();
            _ = AiChatDrawer.OpenWithErrorContextAsync(askAiContext, LaunchButton, _reduceMotion);
            return false;
        }

        if (answer == ContentDialogResult.Primary && !_closed && !token.IsCancellationRequested)
        {
            bool cleared = LauncherSaves.ClearPendingSlot(settings, repo, () => _settingsSession.PersistSaveSelection(settings, false));
            job.Log(cleared
                ? "用户已跳过冲突的待同步存档并直接启动游戏（未覆盖任何存档文件）"
                : "用户选择跳过本次待同步存档直接启动（设置保存未完成，已按当前存档继续）", "warn");
            await BeginGameLaunchLoadingAsync().ConfigureAwait(true);
            StartStage(_text.Get("launchStarting"));
            return true;
        }

        if (answer == ContentDialogResult.Secondary)
            CopyToClipboard($"{title}\n{detail}");
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        LaunchButton.Focus(FocusState.Keyboard);
        return false;
    }

    /// <summary>失败收尾：先收回加载动画，再弹应用内错误框（复制 / 关闭），最后回到默认按钮状态。</summary>
    private async Task FailAsync(string title, string detail, (string Repo, string Version)? publicDownload404 = null)
    {
        // 失败必须落盘（issue #39 建议 5 / #43 建议 5）：预编译退出、缓存不可写、启动计划缺失
        // 这些以前只活在弹窗里，用户把窗口一关就什么都不剩。日志写不进去时
        // LauncherLog 会把状态挂在 WriteBroken 上，界面照样会提示（ComposeLaunchStatus）。
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        if (!_closed)
            await ShowErrorDialogAsync(title, detail, publicDownload404: publicDownload404).ConfigureAwait(true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    private const int SwShowMinNoActive = 7;
    private const int SwRestore = 9;

    /// <summary>游戏窗口拉起后自动将启动器最小化到任务栏，把前台和渲染资源让给游戏。</summary>
    private void MinimizeToTaskbarForGame()
    {
        if (_closed || !AppWindow.IsVisible)
            return;

        // 延后到 Low 优先级再用 Win32 ShowWindow(SW_SHOWMINNOACTIVE) 最小化：
        // 避免在 ReturnFromLaunchLoadingAsync 刚切焦点/收加载页的同一帧里调用
        // OverlappedPresenter.Minimize() 触发 WinUI CoreMessagingXP 0xC000027B (E_INVALIDARG) 崩溃，
        // 同时不抢占刚拉起的游戏前台焦点。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || !AppWindow.IsVisible || !LauncherProcess.IsRunningNoPump(_gameProcess))
                return;
            try
            {
                nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
                if (hwnd == 0 || IsIconic(hwnd))
                    return;
                _minimizedForGame = true;
                ShowWindow(hwnd, SwShowMinNoActive);
                LauncherLog.Write("launch", "游戏已启动，启动器自动最小化到任务栏");
            }
            catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                _minimizedForGame = false;
                LauncherLog.Write("launch", $"自动最小化到任务栏失败（已忽略）：{error.Message}");
            }
        });
    }

    /// <summary>游戏退出后把因游戏启动而最小化的启动器窗口从任务栏恢复回来。</summary>
    private void RestoreFromGameMinimize()
    {
        bool shouldRestore = _minimizedForGame;
        _minimizedForGame = false;
        if (!shouldRestore || _closed || !AppWindow.IsVisible)
            return;
        try
        {
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            if (hwnd != 0 && IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
                Activate();
                LauncherLog.Write("launch", "游戏已退出，启动器从任务栏恢复");
            }
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            LauncherLog.Write("launch", $"从任务栏恢复窗口失败（已忽略）：{error.Message}");
        }
    }

    private bool CanContinueGameExit(int generation) => !_closed && !_exitRequested && !_updateHandoffInProgress &&
        !_closingForExplicitUpdate && !_modules.Token.IsCancellationRequested && generation == _launchFlowGeneration;

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(LaunchSessions.Attempt attempt, LaunchPlan? plan, string repo,
        LauncherLarpLaunch.Output? larpOutput = null, GpuAdapter? larpGpu = null, bool retried = false,
        GameRunSampling? sampling = null,
        FallbackFpsCollector? benchmarkFpsObserver = null, bool exitedBeforeWindow = false, string? runVersion = null,
        RepositoryVersion? runContract = null, string? runPortDir = null,
        Task<KnownGoodRun?>? recoveryCapture = null, CloudBackupSession? cloud = null,
        StarScoutReportHost? pairedScout = null, bool multiplayer = false)
    {
        var lifetime = _modules.GameLaunch;
        int generation = _launchFlowGeneration;
        void PublishSample(int? exitCode, bool forced, string? summary)
        {
            if (sampling is null) return;
            if (summary is null && exitCode is int failure && failure != 0 && !forced)
                lifetime.TryRun("game.sample-summary", () => summary = LaunchCrashDiagnostics.BuildTelemetryCrashSummary(
                    failure, larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None, larpOutput?.LastPipelineHash,
                    null, null, null, benchmarkFpsObserver?.DetectedErrorSummary));
            sampling.Publish(exitCode, forced, summary);
        }

        bool custom = repo == CustomRepositoryId;
        using var flow = new GameExitFlow(attempt, lifetime, _deferredExit,
            () => CanContinueGameExit(generation), PublishSample, retried, sampling?.PreparationCompleted ?? true);
        GameExitResult result;
        try
        {
            var observed = await flow.ObserveAsync(plan?.Exe, custom, exitedBeforeWindow, () => benchmarkFpsObserver?.EnteredWorld,
                run =>
                {
                    runVersion ??= _settingsSession.Current.FindInstalled(repo)?.Version;
                    return RecordPersonalRun(attempt, repo, runVersion, run.Evidence.Code, run.Evidence.Seconds,
                        run.Evidence.Ended, run.Forced, exitedBeforeWindow, plan);
                },
                run => LaunchRecovery.CompleteAsync(recoveryCapture, run.Evidence.Code, run.Evidence.Seconds,
                    run.Forced, attempt.Settings.SafeMode),
                ReleaseGameProcess);
            if (observed is null) return;
            result = observed.Value;
            bool normalExit = result.PreparationCompleted && !result.Forced && result.Evidence.Code == 0 && !exitedBeforeWindow;
            // Recovery launches skip the normal window wait. Keep the original build even on deferred quit.
            if (normalExit && runPortDir != null) _launchWrites.RecordLaunchedDirectory(repo, runPortDir);
            if (!flow.CanPresent) return;
            if (!result.Crashed)
            {
                SetLaunchHint(result.Forced ? _text.Get("launchForceStopped") : null);
                RestoreFromGameMinimize();
                if (cloud is not null && normalExit)
                    await _modules.Save.RunAsync("saves.exit-backup", () => BackupAfterGameAsync(cloud, pairedScout));
                return;
            }
        }
        finally { _infoWindowClient.ReleaseScout(pairedScout); }

        var outcome = result.Evidence;
        int code = outcome.Code;
        var nativeExit = LaunchCrashDiagnostics.NativeFault(outcome);
        bool startupReported = false;
        void ReportStartupExit(string? detail)
        {
            if (startupReported || !result.StartupFailure || !flow.CanPresent) return;
            startupReported = true;
            lifetime.TryRun("game.failure-report", () => OperationReports.ReportLaunchFailure(
                "launch-early-exit", custom ? null : detail, exitCode: code, repo: repo,
                operation: custom ? "Custom" : exitedBeforeWindow ? "BeforeWindow" : "EarlyExit",
                elapsedSeconds: outcome.Seconds, nativeExit: nativeExit, runVersion: runVersion));
        }

        // Generic retries lack the server selection and file checks for a multiplayer launch.
        if (!multiplayer && result.CanRetry && plan is not null)
        {
            GameExitRetry? retry = null;
            await lifetime.RunAsync("game.retry-plan", async () =>
            {
                bool seriesEnabled = repo.Length > 0 && _settingsSession.Current.Launch.AutoRetrySeriesS;
                var adapter = larpOutput is null ? _repositories.AdapterFor(repo) : null;
                retry = await Task.Run(() => GameExitRetry.Select(result, plan, larpOutput, larpGpu,
                    seriesEnabled, adapter), lifetime.Token);
            });
            if (retry is not null && await flow.TryRestartAsync(() => retry.Kind == GameRetryKind.Larp
                ? TryRestartLarpAsync(retry.Plan, repo, larpGpu, runPortDir, runVersion, runContract, cloud)
                : RetryWithSeriesSAsync(retry.Plan, repo, runPortDir, runVersion, runContract, cloud))) return;
        }

        if (!flow.CanPresent) return;
        RestoreFromGameMinimize();
        SetLaunchHint(null);
        GameCrashAnalysis? analysis = null;
        if (plan is not null)
            await lifetime.RunAsync("game.crash-analysis", async () =>
                analysis = await GameCrashAnalysis.CollectAsync(outcome, plan, repo, result.StartupFailure, larpOutput,
                    larpGpu, runContract, runPortDir, benchmarkFpsObserver?.DetectedErrorSummary, _text.Get,
                    flow.PublishSample, ReportStartupExit, lifetime.Token));
        if (!flow.CanPresent) return;
        if (analysis is null || plan is null)
        {
            flow.PublishSample();
            ReportStartupExit(benchmarkFpsObserver?.DetectedErrorSummary);
            string summary = $"0x{code:X8}";
            string report = LaunchCrashDiagnostics.BuildCrashDiagnosticReport(_settingsSession.Current, repo, code, summary, null);
            await ShowErrorDialogAsync(_text.Get("launchExitTitle"), summary, report, canShow: () => flow.CanPresent);
            return;
        }

        lifetime.TryRun("game.crash-cleanup", () => ScheduleAutoCleanCrashDumps("crash-collect"));
        var (reason, detail, offerUpscalerFix, dialogEvidence) = analysis;
        Rdna4UpscalerCrashFix? rdna4Fix = offerUpscalerFix
            ? new(repo, LauncherPortProfiles.ResolveForRepo(repo, portDir: _settingsSession.Current.FindInstalled(repo)?.PortDir))
            : null;
        string diagnosticReport = LaunchCrashDiagnostics.BuildCrashDiagnosticReport(
            _settingsSession.Current, repo, code, detail, custom ? null : plan);
        NvidiaProfileCrashFix? nvFix = null;
        if (LauncherNvidiaProfile.IsDeviceRemovedCrash(code, larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None, detail)
            && LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
        {
            await lifetime.RunAsync("game.nvidia-probe", async () =>
            {
                var probe = await LauncherNvidiaProfile.ProbeAsync(repo, plan.Exe, plan.Workdir, adapters: null, lifetime.Token);
                if (probe.Status == NvidiaProfileStatus.NeedsApply)
                    nvFix = new NvidiaProfileCrashFix(repo, plan.Exe, plan.Workdir, probe.Protocol, probe.TargetMiB);
            });
        }
        if (!flow.CanPresent) return;
        // Defer Event 1000 lookup until an authorized check matches this exact process exit.
        if (nativeExit is { } identity)
            LauncherVI.Mcp.McpRunEvidence.RememberNative(repo, runVersion, new DateTimeOffset(identity.ExitedUtc), code,
                async token =>
                {
                    var reading = await identity.InspectAsync(token).ConfigureAwait(false);
                    return new LauncherVI.Mcp.McpRunEvidence.NativeReading(reading.Status,
                        reading.Fault?.Module, reading.Fault?.Offset);
                },
                processId: identity.ProcessId);
        if (!await flow.WaitForReportAsync()) return;
        await ShowGameCrashDialogAsync(reason, code, diagnosticReport,
            nvidiaProfileFix: nvFix, rdna4UpscalerFix: rdna4Fix,
            runRepo: repo, runVersion: runVersion, runtimeSeconds: outcome.Seconds,
            occurredAt: outcome.Ended, dialogEvidence: outcome.Ended is null ? null : dialogEvidence,
            canShow: () => flow.CanPresent);
    }

    /// <summary>取消部署或预编译。游戏已启动时先请求正常关闭，再由用户决定是否强停。</summary>
    private void ForceStopCurrentLaunch()
    {
        if (_closed || _exitRequested)
            return;
        bool hadPending = _launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen;
        bool hadProcess = LauncherProcess.IsRunningNoPump(_gameProcess);
        if (!hadPending && !hadProcess)
            return;

        PlayThemeSound("back");
        Process? target = hadProcess && !CancellingDeployment ? _gameProcess : null;
        if (target is not null)
        {
            switch (_closeRequests.ActionFor(target, Environment.TickCount64))
            {
                case GameSettingsSession.StopAction.Close:
                    RequestGameClose(target);
                    return;
                case GameSettingsSession.StopAction.Wait:
                    SetLaunchHint(WaitingForGameExit);
                    return;
            }
        }
        _forceStoppedByUser = target is not null;
        // The watcher owns the terminal notification even if Kill fails or exit is delayed.
        CancelLaunchPreparation();
        if (target is not null)
            KillTrackedPortProcesses(target, "强行停止");
        if (hadPending)
        {
            _ = ReturnFromLaunchLoadingAsync();
        }
        else
        {
            UpdateLaunchAvailability();
        }
        UpdateForceStopButton();
    }

    /// <summary>根据启动状态与跟踪进程是否存活，决定是否在主按钮槽位内显示「强行停止」。</summary>
    private void UpdateForceStopButton()
    {
        if (ForceStopButton is null)
            return;

        UpdateGameStopLabel();
        bool show = !_closed && (_launchInFlight || _inlineLaunchLoading || LauncherProcess.IsRunningNoPump(_gameProcess));
        var target = show ? Visibility.Visible : Visibility.Collapsed;
        if (ForceStopButton.Visibility == target)
            return;

        _forceStopStoryboard?.Stop();
        _forceStopStoryboard = null;
        bool hadFocus = !show && ForceStopButton.FocusState != FocusState.Unfocused;
        ForceStopButton.Visibility = target;
        ForceStopButton.IsEnabled = show;
        if (show)
        {
            if (_reduceMotion)
            {
                ForceStopButton.Opacity = 1;
            }
            else
            {
                ForceStopButton.Opacity = 0;
                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, ForceStopButton);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Completed += (_, _) =>
                {
                    // 只有"自己还是当前动画"时才把透明度钉到 1：隐藏/重开时旧动画的
                    // Completed 也可能晚一步到达，否则会把新一次的显示状态改掉。
                    if (ReferenceEquals(_forceStopStoryboard, storyboard))
                        ForceStopButton.Opacity = 1;
                };
                _forceStopStoryboard = storyboard;
                storyboard.Begin();
            }
            DispatcherQueue.TryEnqueue(UpdateFocusTargets);
        }
        else
        {
            ForceStopButton.Opacity = 1;
            if (hadFocus && !PreferencesPane.IsOpen && LaunchButton.IsEnabled)
                LaunchButton.Focus(FocusState.Programmatic);
            UpdateFocusTargets();
        }
    }

    // Only preparation jobs own cancellable child tools. A running game is never
    // attached to this job and may be killed only by the explicit Force action.
    private void CancelLaunchPreparation()
    {
        _preparation.Cancel();
    }

    private void KillTrackedPortProcesses(Process process, string reason)
    {
        try
        {
            if (!ReferenceEquals(process, _gameProcess) || !LauncherProcess.IsRunningNoPump(process))
                return;
            LauncherLog.Write("launch", $"{reason}：结束端口进程树（pid {process.Id}）");
            Sessions.Active!.Forced = true;
            process.Kill(entireProcessTree: true);
            // Do not dispose or forget a process until its watcher observes the exit.
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException or AggregateException)
        {
            if (LauncherProcess.IsRunningNoPump(process))
            {
                if (Sessions.Active is { } active && active.Process == process) active.Forced = false;
                if (!_closed) SetLaunchHint(GameText("游戏仍在运行，请重试", "遊戲仍在執行，請重試",
                    "The game is still running. Try again.", "ゲームはまだ実行中です。もう一度お試しください。"));
            }
            LauncherLog.Write("launch", $"{reason}：结束端口进程失败：{error.Message}");
        }
    }

    private static string? RepositoryInstallAction(InstalledPort? installed, string wanted) =>
        installed is null ? "launchDeployNow" :
        wanted.Length > 0 && !LauncherRepositoryInstall.Same(installed.Version, wanted) ? "launchSwitchVersion" : null;

    // ShadersReady also returns true for repositories that never need precompilation.
    // Only a supported contract or an adapter fallback can warrant a lightning icon.
    private bool LaunchButtonNeedsGameDirectory()
    {
        if (_settingsSession.Current.HasGameDirectory)
            return false;

        var settings = _settingsSession.Current;
        string? repo = SelectedRepository;
        if (repo is null)
            return true;
        if (repo == CustomRepositoryId)
        {
            // An explicit custom command may be independent of the Xbox title.
            // Standalone LMB's generated run command always needs the game executable.
            string exe = settings.Ui.CustomRepositoryExecutable;
            return LauncherLocalRepository.NormalizeArguments(settings.Ui.CustomRepositoryArguments).Length == 0
                && IsCustomExecutable(exe) && LauncherLocalRepository.IsStandaloneLmb(exe);
        }

        var installed = _settingsSession.Current.FindInstalled(repo);
        string wanted = RepositoryPickerPanel.SelectedVersion;
        bool hasDeployRoot = !string.IsNullOrWhiteSpace(settings.EffectivePortsDir);
        if (RepositoryInstallAction(installed, wanted) is not null)
        {
            // 未配游戏目录但用户已显式配置了「仓库位置」时，允许先部署/切换版本，不提前卡死。
            return !hasDeployRoot;
        }

        string version = wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty;
        bool? needsGame = ContractNeedsGamePath(repo, version, _repositories.AdapterFor(repo));
        return needsGame != false;
    }

    private void SetLaunchSymbol(string? glyph)
    {
        LaunchGlyph.Glyph = glyph ?? LaunchProgressPresentation.LaunchGlyph;
        FitLaunchCaption(LaunchButton.ActualWidth, LaunchLabel.ActualWidth);
    }

    private void LaunchButton_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        LaunchLabel.FontSize = LaunchGlyph.FontSize = width < 220 ? 16 : width < 280 ? 18 : 20;
        FitLaunchCaption(width, LaunchLabel.ActualWidth);
    }

    private void LaunchLabel_SizeChanged(object sender, SizeChangedEventArgs args) =>
        FitLaunchCaption(LaunchButton.ActualWidth, args.NewSize.Width);

    private void FitLaunchCaption(double width, double textWidth)
    {
        if (width <= 0) return;
        // A Viewbox measures its child at natural width. Hide the icon if
        // retaining it would shrink a localized action below 16 effective DIPs.
        // FocusFrost moves the button's 9-DIP padding into its presenter.
        double room = Math.Max(0, width - 2 * 9 -
            LaunchButton.BorderThickness.Left - LaunchButton.BorderThickness.Right - 2);
        LaunchWording.MaxWidth = room;
        double mark = LaunchGlyph.Width + LaunchGlyph.Margin.Right;
        bool withMark = LaunchGlyph.Glyph.Length > 0 && textWidth * 16 / LaunchLabel.FontSize <= room - mark;
        LaunchGlyph.Visibility = withMark ? Visibility.Visible : Visibility.Collapsed;
        LaunchCaption.MaxWidth = withMark ? room - mark : room;
    }

    private RepositoryVersion? BlockedLaunchVersion(string? repo, string requested)
    {
        if (string.IsNullOrEmpty(repo) || repo == CustomRepositoryId) return null;
        var record = ActiveRepositoryCatalog?.Find(repo);
        if (record is null) return null;
        string? target = string.IsNullOrEmpty(requested) ? _settingsSession.Current.FindInstalled(repo)?.Version : requested;
        if (!string.IsNullOrEmpty(target))
            return record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible &&
                string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase));
        return record.LatestCompatible is null ? record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible) : null;
    }

    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null || RepositoryPickerPanel is null)
            return;
        RefreshContinueSaveCard();
        // 启动流程进行中时按钮文案由加载态接管（「启动游戏中」），
        // 这里再刷一次会把「编译着色器」之类的中间态写回去，看起来像流程断了。
        if (_launchInFlight)
            return;

        if (BlockedLaunchVersion(SelectedRepository, RepositoryPickerPanel.SelectedVersion) is { } blocked)
        {
            LaunchButton.IsEnabled = false;
            LaunchLabel.Text = _text.Get("repositoryNeedsLauncherUpdate");
            SetLaunchSymbol(string.Empty);
            AutomationProperties.SetName(LaunchButton, blocked.LauncherRequirementLabel(_text.Language));
            return;
        }

        // 仅在当前动作需要游戏目录时把按钮切为「选择游戏目录」；无需游戏路径的端口或已配置独立仓库目录时的部署动作不被全局劫持。
        if (LaunchButtonNeedsGameDirectory())
        {
            LaunchButton.IsEnabled = true;
            LaunchLabel.Text = _text.Get("launchChooseGameDir");
            SetLaunchSymbol(FolderGlyph);
            AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
            return;
        }

        string? repo = SelectedRepository;
        var settings = _settingsSession.Current;
        string labelKey;
        string? glyph = null;

        if (repo is null)
        {
            labelKey = "chooseRepository";
            glyph = "\uE8F1";
        }
        else if (repo == CustomRepositoryId)
        {
            labelKey = IsCustomExecutable(_settingsSession.Current.Ui.CustomRepositoryExecutable) ? "launch" : "customRepositoryChoose";
            if (labelKey != "launch") glyph = FolderGlyph;
        }
        else
        {
            var installed = _settingsSession.Current.FindInstalled(repo);
            string wanted = RepositoryPickerPanel.SelectedVersion;
            if (RepositoryInstallAction(installed, wanted) is { } installAction)
            {
                labelKey = installAction;
                glyph = DownloadGlyph;
            }
            else
            {
                string version = installed!.Version;
                bool supported = ShaderPreflight.SupportsLaunchPrecompile(VersionFor(repo, version), _repositories.AdapterFor(repo),
                    settings, repo, version);
                bool ready = supported && _shaderPreflight.ShadersReady(_settingsSession.Current, repo, version);
                labelKey = supported && settings.Precompile.OnLaunch && !ready ? "launchCompileShaders" : "launch";
                if (labelKey == "launchCompileShaders") glyph = FlashGlyph;
            }
        }

        LaunchButton.IsEnabled = true;
        LaunchLabel.Text = _text.Get(labelKey);
        bool running = GameSettingsSession.IsRunning && string.Equals(GameSettingsSession.Repo, repo, StringComparison.OrdinalIgnoreCase);
        SetLaunchSymbol(running && labelKey == "launch" ? "\uE7FC" : glyph);
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
    }

    // ---------------------------------------------------------------- 阶段计时

    /// <summary>开始一个阶段：记下起始时间，并起一个每秒刷新的秒表（不受端口日志频率影响）。</summary>
    private void StartStage(string caption)
    {
        ++_stageGeneration;
        _stageCaption = caption;
        _stageStartedAt = DateTime.UtcNow;
        ResetInlineLaunchStageProgress();
        _stageTimer ??= DispatcherQueue.CreateTimer();
        if (_stageTimer is not { } timer)
            return;
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick -= StageTick;
        timer.Tick += StageTick;
        if (!timer.IsRunning)
            timer.Start();
        // 主题加载页：先推一次起始文案（之后只在内容变化时推，避免重置标题扫光）。
        if (_launchLoadingScreenOpen)
            SetGameLaunchLoadingStatus(caption, null);
        else
            RenderStage();
    }

    /// <summary>阶段内的文案更新（不动起始时间）。</summary>
    private void UpdateStageCaption(string caption, double? percentage = null)
    {
        _stageCaption = caption;
        // 主题页沿用自己的加载进度，只有无主题进度卡显示当前阶段的实测比例。
        SetGameLaunchLoadingStatus(caption, _inlineLaunchLoading ? percentage : null);
    }

    private void StageTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => RenderStage();

    private void RenderStage()
    {
        if (_stageCaption.Length == 0)
            return;
        // 主题包的加载页每收到一次状态就重绘整块 DOM，标题上的扫光会被重置。
        // 所以走主题加载页时不逐秒推送（内容变化由 UpdateStageCaption 负责）；
        // 秒表只给启动器自己的内联加载态用。
        if (_launchLoadingScreenOpen)
            return;
        TimeSpan elapsed = DateTime.UtcNow - _stageStartedAt;
        if (_inlineLaunchLoading)
        {
            UpdateInlineLaunchProgress(_stageCaption, percentage: null, preservePercentWhenNull: true, elapsed: elapsed);
            return;
        }
        string text = $"{_stageCaption} · {(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
        SetGameLaunchLoadingStatus(text, null);
    }

    private void StopStage()
    {
        ++_stageGeneration;
        _stageCaption = string.Empty;
        _stageTimer?.Stop();
    }
}
