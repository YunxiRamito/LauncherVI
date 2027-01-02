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
    private Storyboard? _forceStopStoryboard;

    // Late callbacks may only report failures for their own launch.
    private void ReportLaunchJobFailure(LauncherJob job, string stage, string? detail = null,
        Exception? error = null, int? exitCode = null, string? operation = null, RepositoryDownloadTrace? download = null)
    {
        if (_closed || !_preparation.TryReportFailure(job, out double elapsed)) return;
        _operationReports.ReportLaunchFailure(stage, detail, error, exitCode, job.Repo, operation,
            elapsed, download: download);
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
    private const double VerifyBandEnd = ShaderCompilation.VerifyBandEnd;
    private const double ShaderBandEnd = ShaderCompilation.ShaderBandEnd;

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

    private void ApplyGameStartupLine(string line, int gameGeneration, GameStartupProgress progress)
    {
        if (line.Length == 0 || _closed || gameGeneration != Volatile.Read(ref _stageGeneration) ||
            (!_launchInFlight && !_inlineLaunchLoading && !_launchLoadingScreenOpen))
            return;

        if (progress.Read(line) is not { } update) return;
        // Both surfaces show the actual Darner preparation percentage. Other
        // startup events retain the theme's overall 95–99% band.
        void Report(string caption, double? overall, double? measured = null) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                // CNF has its own audio progress source. Darner reports counters
                // on stdout even when its hidden dialog owns the cancel action.
                if (!_closed && gameGeneration == _stageGeneration &&
                    (Sessions.Active?.PreparationClose is null || update.NativePreparation))
                    SetGameLaunchLoadingStatus(caption, _inlineLaunchLoading ? measured : overall);
            });

        string caption = update.Highlight ?? (update.Pipeline || update.Total > 0
            ? string.Format(CultureInfo.CurrentCulture, _text.Get(update.Pipeline ? "launchPipelineFormat" : "launchShaderFormat"),
                update.Current, update.Total)
            : _text.Get("launchStarting"));
        if (update.Minutes is { } minutes) caption += $"（约剩 {minutes} 分钟）";
        Report(caption, update.NativePreparation ? update.Measured : update.Overall, update.Measured);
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
            // The home wordmark already identifies the port. Retain the full localized
            // build description for the icon tooltip, screen readers and the launch shelf.
            string version = RepositoryPickerPanel.SelectedVersion;
            if (version.Length == 0)
                version = _settingsSession.Current.FindInstalled(repo)?.Version ?? detail;
            RepositoryPicker.ShowSelection(repo, title, detail, string.Empty, placeholder, OnLaunchPage ? null : version);
            _selectedIconLoad = _modules.Repository.RunAsync("icons.selection",
                () => LoadSelectedIconAsync(repo, ActiveRepositoryCatalog?.Find(repo)?.Icon));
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
        if (!ShaderPreflight.AutoEnabled(settings, repo, installed.Version, VersionFor(repo, installed.Version)))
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
        if (!ShaderPreflight.AutoEnabled(settings, repo, installed.Version, VersionFor(repo, installed.Version)))
            return _text.Get("launchStatusWarmDisabled");
        // 契约查得到就说实话（不需要游戏路径的端口不受影响），查不到时按"可能就是缺游戏目录"提示：
        // 宁可少说一句「已就绪」，也不能把一句没兑现的完成状态给用户。
        bool? needsGame = ContractNeedsGamePath(repo, installed.Version, _repositories.AdapterFor(repo));
        if (!_gamePaths.GameReady() && needsGame != false)
            return _text.Get("launchStatusWarmSkippedNoGame");
        return _text.Get("launchStatusWarmPending");
    }

    private bool _moveGuideOpen;

    private void MoveGuideButton_Click(object sender, RoutedEventArgs args) =>
        _ = _modules.Connection.RunAsync("MoveGuideButton_Click", async () =>
        {
            if (_moveGuideOpen) return;
            _moveGuideOpen = true;
            try { await MoveGuideButtonAsync(); }
            finally { _moveGuideOpen = false; }
        });

    private async Task MoveGuideButtonAsync()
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

    private Task CleanMemoryBeforeGameAsync(CancellationToken token, string? nextStageText = null)
    {
        void ShowStage(string caption)
        {
            if (_inlineLaunchLoading || _launchLoadingScreenOpen) StartStage(caption);
        }
        return LaunchMemory.CleanAsync(_settingsSession.Current.Launch.MemoryCleanup, token,
            () => ShowStage(_text.Get("memoryCleanupStage")),
            () => ShowStage(nextStageText ?? _text.Get("launchStarting")));
    }

    /// <summary>
    /// 联机只启动已核验的部署，页面交接后再次核对登录与选择。
    /// </summary>
    private async Task LaunchMultiplayerAsync(MultiplayerLaunch request)
    {
        if (_closed || _launchInFlight || _admission.Waiting || RequiredUpdateBlocking) return;
        if (request.RequiresTicketTransport)
        {
            MpError("ticketUnavailable");
            return;
        }
        await NavigateToAsync(ShellPage.Home);
        if (_closed || _visiblePage != ShellPage.Home) return;
        if (!MultiplayerSelectionMatches(request))
        {
            SetLaunchHintSticky(_text.Get("mprecheck"));
            return;
        }
        await RunLaunchFlowAsync(multiplayer: request);
    }

    private bool MultiplayerSelectionMatches(MultiplayerLaunch request) =>
        request.Matches(request.Repo, string.Empty,
            _settingsSession.Current.FindInstalled(request.Repo));

    /// <summary>普通启动默认只部署选中的版本和组件。开启一键启动后继续预检、编译和启动。</summary>
    private async Task RunLaunchFlowAsync(bool fromButton = false, LaunchTrial? trial = null,
        MultiplayerLaunch? multiplayer = null, MultiplayerClientAction? client = null)
    {
        LaunchSelection Selection() => (multiplayer?.Repo ?? client?.Repo) is { } online
            ? new(online, string.Empty) : new(SelectedRepository, RepositoryPickerPanel.SelectedVersion);
        bool Blocked() => _closed || _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress ||
            _launchInFlight || SkinEditorOpen || RequiredUpdateBlocking ||
            client is not null && (!client.Current() || !_multiplayer.ClientCurrent(client.Repo) || AnyGameRunning);
        var result = await LaunchRequest.AdmitAsync(_admission, _portOperation, Selection, _settingsSession.Read,
            trial, Blocked, () => _clearingShaders, RefreshLaunchNoticesAsync,
            () => AnyGameRunning, request => request.DispatchAsync(
                CustomRepositoryId, _preparation.NewAttempt,
                (generation, operation) => LaunchCustomRepositoryAsync(fromButton, operation, generation),
                (generation, selected) => StartSelectedAsync(client is null ? selected : selected.ForClientDownload(),
                    fromButton, generation, multiplayer, client)),
            _modules.GameLaunch.Token, multiplayer is null ? null :
                (selection, port) => multiplayer.Matches(selection.Repo, selection.Version, port));
        if (_closed || _exitRequested || _admission.Waiting) return;
        switch (result)
        {
            case LaunchRequestResult.Blocked:
                if (RequiredUpdateBlocking) ProcessNotices();
                break;
            case LaunchRequestResult.Clearing:
                SetLaunchHint(_text.Get("precompileClearing"));
                break;
            case LaunchRequestResult.Busy when !_launchInFlight:
                SetLaunchHint(_text.Get("shaderCleanupBusy"));
                break;
            case LaunchRequestResult.SelectRepository:
                OpenRepositoryPicker();
                break;
            case LaunchRequestResult.SelectionChanged:
                SetLaunchHintSticky(multiplayer is null ? _text.Get("recoverySelectionChanged") : _text.Get("mprecheck"));
                break;
            case LaunchRequestResult.AlreadyRunning:
                SetLaunchHint(_text.Get("launchAlreadyRunning"));
                break;
        }
    }

    private async Task StartSelectedAsync(LaunchRequest request, bool fromButton, int launchGeneration,
        MultiplayerLaunch? multiplayer, MultiplayerClientAction? client)
    {
        var (repo, requestedVersion, trial, oneClick, installAction) = request;
        var ui = _settingsSession.Current.Ui;
        var guard = new LaunchSelectionGuard(() => multiplayer is not null || client is not null
                ? new(repo, requestedVersion) : new(SelectedRepository, RepositoryPickerPanel.SelectedVersion),
            (ui.SelectedRepo, ui.SelectedVersion));
        var adapter = _repositories.AdapterFor(repo);
        var requiredExtras = new RequiredExtraPolicy();
        _launchHintSticky = false;   // 新的一次启动尝试：上一次的预检提示不再有效
        _launchHintOverride = null;
        var job = _jobs.Start("launch", repo, repo);
        bool LaunchCurrent() => CanContinueGameExit(launchGeneration) && _preparation.Owns(launchGeneration, job) &&
            !RequiredUpdateBlocking &&
            guard.Current() && client?.Current() != false && (multiplayer is null || MultiplayerSelectionMatches(multiplayer));
        var stages = new LaunchStages(oneClick, trial is not null || multiplayer is not null, installAction is not null,
            multiplayer is null ? _text.Get("recoverySelectionChanged") : _text.Get("mprecheck"), LaunchCurrent);
        var flow = new GameLaunchFlow(_preparation, _modules.GameLaunch, job, stages);
        var coordinator = new GameRunCoordinator(_modules.GameLaunch, _launchWrites, _settingsSession, _preparation);
        await flow.RunAttemptAsync(LaunchAsync,
            failure => ReportLaunchJobFailure(job, failure.Stage, error: failure.Error, operation: failure.Operation),
            () => coordinator.EnsureWatcher(WatchInterruptedGameAsync), () => CanContinueGameExit(launchGeneration),
            message => FailAsync(_text.Get("launchFailedTitle"), message), ReturnFromLaunchLoadingAsync,
            key => SetLaunchHint(_text.Get(key)), () => FinishLaunchUiAsync(launchGeneration, repo, job, flow.Destination, guard));

        async Task LaunchAsync(CancellationToken lifetime)
        {
            using var download = client is null ? null :
                CancellationTokenSource.CreateLinkedTokenSource(lifetime, _multiplayer.PageToken, _network.NetworkToken);
            var token = download?.Token ?? lifetime;
            var memory = new LaunchMemory(job, _text, CleanMemoryBeforeGameAsync, detail =>
                _modules.GameLaunch.TryRun("launch.memory.notice", () => ShowLauncherNotice("memory.low", _text.Get("memoryLowNoticeTitle"), detail)),
                LauncherMemoryCleanup.ReadMemoryHeadroom);
            await stages.PresentAsync(_modules.GameLaunch, fromButton && installAction is null,
                () => _modules.Save.TryRun("launch.card", () => RefreshHomeSaves()),
                ExpandLaunchButton, UpdateForceStopButton,
                () => _modules.Theme.RunAsync("launch.loading", () => BeginGameLaunchLoadingAsync(installAction)),
                AwaitLaunchPaintAsync, token);
            Task<bool> CheckPreflight(LaunchPreflightFailure? problem) => flow.CheckPreflightAsync(problem,
                (stage, detail, operation) => ReportLaunchJobFailure(job, stage, detail, operation: operation),
                hint => SetLaunchHintSticky(_text.Get(hint)),
                (title, detail) => FailAsync(_text.Get(title), detail), token);

            var prerequisites = new LaunchPrerequisites(stages, _settingsSession, _shaderPreflight, _launchWrites, VersionFor);
            await prerequisites.RunAsync(flow, job, request, adapter, _repositories, _gamePreflight, memory,
                LaunchCurrent, () => BlockedLaunchVersion(repo, requestedVersion)?.LauncherRequirementLabel(_text.Language),
                reason => SetLaunchHint(reason),
                () => _diagnostics.Record(job, repo, requestedVersion, _settingsSession.Current, _gamePaths),
                key => _text.Get(key), DescribePermissionContext, CheckPreflight,
                () => { if (_inlineLaunchLoading) SetLaunchButtonState(starting: true); },
                () => StartStage(_text.Get("launchStarting")),
                onDeployment => EnsureInstalledAsync(job, repo, requestedVersion, requiredExtras, token, onDeployment,
                    LaunchCurrent, guard, select: client is null), RenderRepositorySelection,
                item => EnsureExtrasAsync(job, item, repo, requiredExtras, token),
                (current, item) => CompileShadersAsync(job, adapter, current, item, token),
                () => _launchHintOverride, ReturnFromLaunchLoadingAsync, PresentStep, LaunchPreparedAsync, token);

            string NextHint(string key) => TextOrFallback(key, key switch
            {
                "launchDeployCompleteCompileHint" => "部署完成，请再次点击「编译着色器」",
                "launchDeployCompleteLaunchHint" => "部署完成，请再次点击「启动游戏」",
                _ => "着色器预编译完成，请再次点击「启动游戏」"
            });

            void PresentStep(LaunchStep step, InstalledPort? port)
            {
                if (client is not null) return;
                flow.PublishStep(step, () => prerequisites.NeedsCompile(repo, port!, adapter), LaunchCurrent,
                    () => SetLaunchHint(null), UpdateLaunchHint, UpdateLaunchAvailability,
                    key => SetLaunchHintSticky(NextHint(key)),
                    (title, key) => ShowLauncherNotice("launch.nextStep", _text.Get(title), NextHint(key)), token);
            }

            async Task LaunchPreparedAsync(InstalledPort installed, RepositoryVersion? contractVersion)
            {
                if (client is not null) throw new LaunchSupersededException(token);
                token.ThrowIfCancellationRequested();
                StartStage(_text.Get("launchStarting"));
                var review = new LaunchPlanView(key => _text.Get(key),
                    (stage, detail, operation) => ReportLaunchJobFailure(job, stage, detail, operation: operation),
                    detail => FailAsync(_text.Get("launchFailedTitle"), detail), ChooseLarpModeAsync,
                    (candidate, choice, ct) => RunSmartPreflightAsync(job, repo, installed, candidate, choice, LaunchCurrent, ct),
                    (candidate, gpu, ct) => PrepareLarpShaderHeapAsync(candidate.Exe, candidate.Args, candidate.Workdir, ct, repo, job, interactive: true),
                    (profile, conflict) => string.Format(_text.Get("recoveryTrialConflict"),
                        profile?.FindOption(conflict)?.Label(_text.Language) ?? RecoveryLabel(conflict)),
                    () => SetLaunchHint(_text.Get("launchCancelled")));
                var saves = new LaunchSaveView(
                    operation => ReportLaunchJobFailure(job, "launch-save", operation: operation),
                    failure => failure == null ? _text.Get("savesProfileUnavailable")
                        : SaveFailureGuidance(failure.FailureOperation, failure.Error),
                    (detail, current) => AskSkipSaveAsync(repo, detail, current, token),
                    detail => FailAsync(_text.Get("launchFailedTitle"), detail),
                    () => BeginGameLaunchLoadingAsync(), () => StartStage(_text.Get("launchStarting")),
                    _cloud.PrepareAsync);

                await coordinator.LaunchAsync(flow, stages, job, request, installed, adapter, contractVersion,
                    _repositories.Current, LaunchCurrent, review, _recovery, saves, memory,
                    (plan, version) => BeginPluginLaunchAsync(plan, repo, version, note => job.Log(note), token: token),
                    Bind,
                    (run, gpu, owner, fps, early, capture, cloud, pairedScout) => WatchGameExitAsync(run.Attempt, run.Plan, run.Repo, run.LarpOutput,
                        gpu, sampling: owner, benchmarkFpsObserver: fps, exitedBeforeWindow: early,
                        runVersion: run.Version, runContract: contractVersion, runPortDir: run.PortDirectory,
                        recoveryCapture: capture, cloud: cloud, pairedScout: pairedScout, multiplayer: multiplayer is not null),
                    () => repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase) ? _text.Language switch
                    {
                        "en" => "Could not detect the native Darner game process. Check Darner’s startup log and try again.",
                        "ja" => "Darner のネイティブゲームプロセスを検出できません。Darner の起動ログを確認してから再試行してください。",
                        "zh-TW" or "zh-Hant" => "未偵測到 Darner 原生遊戲程序。請檢查 Darner 的啟動記錄後再試。",
                        _ => "未检测到 Darner 原生游戏进程。请检查 Darner 的启动日志后重试。"
                    } : _text.Language switch
                    {
                        "en" => "No game window was detected. Check Nerr's preparation log before retrying.",
                        "ja" => "ゲーム画面を確認できません。Nerr の準備ログを確認してから再試行してください。",
                        "zh-TW" or "zh-Hant" => "未偵測到遊戲視窗。請檢查 Nerr 的準備記錄後再試。",
                        _ => "未检测到游戏窗口，请检查 Nerr 的准备日志后重试。"
                    }, token, multiplayer);

                (GameRunView, GameRunReporting) Bind(LaunchSessions.Attempt reportAttempt)
                {
                    var consent = new RunConsent(() => _identity.LoginIdentity, () => _scout.Epoch,
                        () => string.Equals(_settingsSession.Current.Telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase),
                        _modules.GameLaunch.Token);
                    int gameGeneration = _stageGeneration;
                    var startupProgress = new GameStartupProgress(ShaderBandEnd, TimeProvider.System, repo, _text.Language);
                    int? audioPercent = null;
                    bool PresentAudio(int? percent)
                    {
                        if (!CanContinueGameExit(launchGeneration) || gameGeneration != _stageGeneration ||
                            _returningFromLaunchLoading || !Root.IsLoaded) return false;
                        bool visible = !_hiddenInTray && AppWindow.IsVisible && !IsWindowMinimized() &&
                            (_launchLoadingScreenOpen ? ThemePlayback.IsOpen :
                                _inlineLaunchLoading && !PreferencesPane.IsOpen && !_overlayPanelsOpen &&
                                LaunchProgressCard.Visibility == Visibility.Visible &&
                                _buttonInstallAction is null && _unifiedDownloadDepth == 0);
                        if (!visible) percent = null;
                        if (audioPercent == percent) return visible;
                        audioPercent = percent;
                        // CNF reports scanning as 0–900 and conversion as 900–1000.
                        SetGameLaunchLoadingStatus(percent switch
                        {
                            null => _text.Get("launchStarting"),
                            < 90 => GameText("首次启动，正在扫描游戏音频", "首次啟動，正在掃描遊戲音訊",
                                "Scanning game audio for first launch", "初回起動用のゲーム音声を確認中"),
                            _ => GameText("首次启动，正在转换游戏音频", "首次啟動，正在轉換遊戲音訊",
                                "Converting game audio for first launch", "初回起動用のゲーム音声を変換中")
                        }, percent);
                        return visible;
                    }
                    var dispatcher = DispatcherQueue;
                    var view = new GameRunView(
                        () => dispatcher.TryEnqueue(() => ConfirmGameSafeMode(reportAttempt.Settings)),
                        line => ApplyGameStartupLine(line, gameGeneration, startupProgress), UpdateForceStopButton,
                        () => ReturnFromLaunchLoadingAsync(), () =>
                        {
                            SetLaunchHint(_text.Get("launchRunning"));
                            MinimizeToTaskbarForGame();
                        }, PresentAudio);
                    var reporting = new GameRunReporting(consent.Current,
                        feedback => ShowScoutCaptureFeedbackAsync(feedback, launchGeneration, consent),
                        action => dispatcher.TryEnqueue(action.Invoke),
                        metrics => _closed ? Task.CompletedTask : Reports.SampleAsync(reportAttempt, metrics, consent.Current),
                        () => new(_infoWindowClient));
                    return (view, reporting);
                }
            }
        }
    }

    private async Task FinishLaunchUiAsync(int generation, string repo, LauncherJob? job = null,
        LaunchStep destination = LaunchStep.Ready, LaunchSelectionGuard? guard = null)
    {
        LaunchSelection ReadSelection()
        {
            var ui = _settingsSession.Current.Ui;
            return new(ui.SelectedRepo, ui.SelectedVersion);
        }
        var owner = _settingsSession.Current;
        var saved = ReadSelection();
        var navigation = new LaunchNavigation(destination, repo, saved);
        if (!await _preparation.RestoreAsync(generation, _modules.GameLaunch, _modules.Repository, _modules.Update,
            ResumeDeferredContentCheck, () => { if (_startupUpdate.ResumePending) ResumeSilentUpdate(); },
            () => CanContinueGameExit(generation), StopStage, () =>
            {
                if (job == null) _modules.GameLaunch.TryRun("launch.stop-expansion", StopLaunchExpansion);
                return ReturnFromLaunchLoadingAsync();
            }, UpdateLaunchAvailability, UpdateForceStopButton,
            job == null ? null : () => OpenPreflightDestination(job))) return;
        var page = navigation.Resolve(() => CanContinueGameExit(generation) && guard?.Current() == true,
            ReadSelection, id => _settingsSession.SelectRepository(owner, saved.Repo, saved.Version, id, saved.Version),
            () => _identity.SignedIn);
        switch (page)
        {
            case LaunchPage.Settings:
                OpenLaunchParamsSettings();
                break;
            case LaunchPage.Ai:
                FlushToolPalette();
                AiChatDrawer.OpenGraphicsQuestion(repo, _text.Language, LaunchButton, _reduceMotion);
                break;
            case LaunchPage.SaveFailed:
                ShowLauncherNotice("settings.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed"));
                break;
        }
    }

    private void OpenLaunchParamsSettings()
    {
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
        string wanted, RequiredExtraPolicy requiredExtras, CancellationToken token, Action onDeployment,
        Func<bool> current, LaunchSelectionGuard guard, bool select = true)
    {
        var installation = new LaunchInstallation(_settingsSession, _repositories, _updateCoordinator,
            _shaderPreflight, _text, VersionFor, _identity.ForDownload());
        return await installation.EnsureAsync(job, repo, wanted, token, onDeployment, current, guard,
            action => BeginInstallProgress(job, action, token), BeginUnifiedDownloadBatch,
            id => { if (current()) _buttonDownloadId = id; },
            () =>
            {
                _buttonDownloadId = null;
                ShowInstallProgress(_text.Get("launchVerifying"), 100);
                StartStage(_text.Get("launchVerifying"));
            },
            port =>
            {
                RepositoryPickerPanel.AdoptSelection(repo, port.Version);
                _repositoryChanged.Publish(repo);
                UpdateLaunchAvailability();
            },
            (port, build) => EnsureExtrasAsync(job, port, repo, requiredExtras, token, build),
            (stage, detail, error, operation, download) =>
                ReportLaunchJobFailure(job, stage, detail, error, operation: operation, download: download),
            DescribeInstallFailure, (message, missing) => current()
                ? FailAsync(_text.Get("launchDeployFailedTitle"), message, missing) : Task.CompletedTask, select);
    }

    private RepositoryProgress BeginInstallProgress(LauncherJob job, string action, CancellationToken token)
    {
        // A repair can be discovered after the initial launch checks.
        if (_inlineLaunchLoading && _buttonInstallAction is null)
            SetLaunchButtonState(starting: true, "launchDeployNow");
        StartStage(action);
        int downloadGeneration = _stageGeneration;
        return new RepositoryProgress(value =>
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
    }

    private string DescribeInstallFailure(RepositoryInstallResult result) => result.Failure switch
    {
        RepositoryInstallFailure.Quota => _identity.SignedIn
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
        string title = _text.Get("launchPrecompiling");
        StartStage(title);
        int stage = _stageGeneration;
        int generation = _preparation.Generation;
        return await ShaderCompilation.RunAsync(job, _operationReports, adapter, settings, installed, _settingsSession,
            VersionFor(installed.Repo, installed.Version), _repositories.Current, _gamePaths, _launchWrites,
            _updateCoordinator, title, () => stage == _stageGeneration && CanContinueGameExit(generation)
                && _preparation.Owns(generation, job) && job.IsRunning,
            caption => UpdateStageCaption(caption), PresentShaderProgress,
            (plan, gpu, cancellation) => PrepareLarpShaderHeapAsync(plan.Exe, plan.Args, plan.Workdir, cancellation, interactive: false),
            async result =>
            {
                ReportLaunchJobFailure(job, "precompile", result.Error, error: result.Cause,
                    exitCode: result.ExitCode, operation: "Required");
                await FailAsync(_text.Get("launchFailedTitle"), result.Error);
            }, ShowShaderSkip, token);
    }

    private Action? _skipShader;

    private void ShowShaderSkip(Action? skip)
    {
        _skipShader = skip;
        if (_closed) return;
        var button = _launchLoadingScreenOpen ? ThemeSkipShaderButton : SkipShaderButton;
        if (skip != null)
        {
            string label = _text.Get("launchSkipPrecompile");
            button.Content = label;
            AutomationProperties.SetName(button, label);
            button.IsEnabled = true;
            button.Visibility = Visibility.Visible;
            return;
        }
        if (ThemeSkipShaderButton.FocusState != FocusState.Unfocused && _launchLoadingScreenOpen)
            ThemePlayback.Focus(FocusState.Programmatic);
        if (SkipShaderButton.FocusState != FocusState.Unfocused && !MainInteractionBlocked)
            ForceStopButton.Focus(FocusState.Programmatic);
        ThemeSkipShaderButton.Visibility = SkipShaderButton.Visibility = Visibility.Collapsed;
    }

    private void SkipShader_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || sender is not Button button || _skipShader is not { } skip) return;
        button.IsEnabled = false;
        skip();
    }

    private string PresentShaderProgress(PrecompileProgress value)
    {
        if (value.Weighted)
        {
            UpdateStageCaption(value.Note, value.Percent);
            return value.Note;
        }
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
        return text;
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
        RequiredExtraPolicy requiredExtras, CancellationToken token, InstalledBuild? deployment = null, bool portUpdate = false)
    {
        if (VersionFor(repo, installed.Version) is not { } version)
            return true;
        int generation = _preparation.Generation;
        var unchanged = LaunchTarget.Watch(installed, () => _settingsSession.Current);
        var choices = portUpdate ? _extraChoices.ForPortUpdate() : _extraChoices;
        bool Current() => CanContinueGameExit(generation) && !token.IsCancellationRequested &&
            _preparation.CanProcessExtras(generation, job, portUpdate) && unchanged();
        deployment ??= await choices.ResumeAsync(installed, generation, token);
        if (!Current()) return false;
        bool firstUse = LaunchOptionalExtras.FirstUse(_settingsSession.Current, installed);
        if (deployment is null && !firstUse && version.Extras.Count == 0 && !version.InvalidRequiredExtras)
            return true;
        var context = BuildContractContext(installed, version);
        var optional = new LaunchOptionalExtras(_updateCoordinator, choices, _settingsSession.Read,
            _text, Current, ChooseExtrasAsync, BeginUnifiedDownloadBatch, hint => SetLaunchHint(hint),
            message => { StartStage(message); SetGameLaunchLoadingStatus(message, null); }, StopStage,
            async warnings =>
            {
                using (EnterPreLaunchDialogScope()) await ShowErrorDialogAsync(_text.Get("settingsWorkshop"), warnings);
            }, transfers => ReportModTransfers(job, repo, transfers));
        var required = new LaunchRequiredExtras(_updateCoordinator, choices, _settingsSession.Read,
            _text, Localized, () => !Current(), async (title, detail) =>
            {
                using (EnterPreLaunchDialogScope()) await ShowErrorDialogAsync(title, detail);
            }, AskAdoptedMissingExtrasAsync, AskRequiredExtraAsync, StartStage,
            caption => SetGameLaunchLoadingStatus(caption, null), StopStage);
        return await required.EnsureAsync(job, installed, repo, requiredExtras, token, version,
            context, deployment is not null || firstUse, (resolved, environment) => optional.EnsureAsync(generation,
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
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "extras", () => !_closed, token);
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
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "extras", () => !_closed, token);
        token.ThrowIfCancellationRequested();
        if (_closed) return RequiredExtraChoice.Cancel;
        return result switch
        {
            ContentDialogResult.Primary => RequiredExtraChoice.Install,
            ContentDialogResult.Secondary when prompt == RequiredExtraPrompt.Retry => RequiredExtraChoice.ContinueOnce,
            _ => RequiredExtraChoice.Cancel,
        };
    }

    private async Task<RepositoryExtrasSelection?> ChooseExtrasAsync(
        LaunchExtraPrompt prompt, CancellationToken token)
    {
        if (Root.XamlRoot is not { } root) return null;
        StartStage(TextOrFallback("extraBatchWaitingStatus", "等待选择可选组件"));
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        return await RepositoryExtrasDialog.ShowAsync(root, prompt, _text, theme, token);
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
    private async Task<bool> AskSkipSaveAsync(string repo, string detail, Func<bool> current, CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && current();
        string title = _text.Get("launchFailedTitle");
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        if (!Active()) return false;
        if (Root.XamlRoot is not { } xamlRoot)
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
            answer = await LauncherDialog.TryShowSerializedAsync(dialog, "ui", Active) ?? ContentDialogResult.None;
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

        if (!Active()) return false;
        if (askAiContext is not null)
        {
            SetLaunchHint(null);
            UpdateLaunchAvailability();
            _ = _modules.AI.RunAsync("ai.error-context", () => AiChatDrawer.OpenWithErrorContextAsync(askAiContext, LaunchButton, _reduceMotion));
            return false;
        }

        if (answer == ContentDialogResult.Primary) return true;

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

        var game = _gameProcess;
        int restored = _trayLifetime.RestoreEpoch;
        // 延后到 Low 优先级再用 Win32 ShowWindow(SW_SHOWMINNOACTIVE) 最小化：
        // 避免在 ReturnFromLaunchLoadingAsync 刚切焦点/收加载页的同一帧里调用
        // OverlappedPresenter.Minimize() 触发 WinUI CoreMessagingXP 0xC000027B (E_INVALIDARG) 崩溃，
        // 同时不抢占刚拉起的游戏前台焦点。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || _exitRequested || !AppWindow.IsVisible || restored != _trayLifetime.RestoreEpoch ||
                !ReferenceEquals(game, _gameProcess) || !LauncherProcess.IsRunningNoPump(game))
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
        _minimizedForGame = false;
        if (_closed || _exitRequested) return;
        try
        {
            if (_hiddenInTray || !AppWindow.IsVisible)
            {
                ShowFromTray();
                return;
            }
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
        !_closingForExplicitUpdate && !_modules.GameLaunch.Token.IsCancellationRequested && generation == _preparation.Generation;

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(LaunchSessions.Attempt attempt, LaunchPlan? plan, string repo,
        LauncherLarpLaunch.Output? larpOutput = null, GpuAdapter? larpGpu = null, bool retried = false,
        GameRunSampling? sampling = null,
        FallbackFpsCollector? benchmarkFpsObserver = null, bool exitedBeforeWindow = false, string? runVersion = null,
        RepositoryVersion? runContract = null, string? runPortDir = null,
        Task<KnownGoodRun?>? recoveryCapture = null, CloudBackupSession? cloud = null,
        StarScoutReportHost? pairedScout = null, bool multiplayer = false)
    {
        int generation = _preparation.Generation;
        Func<bool>? matchesSaveTarget = null;
        if (plan is not null && repo != CustomRepositoryId)
            _modules.Save.TryRun("saves.capture-exit", () =>
                matchesSaveTarget = ContinueSave.CaptureExitTarget(_settingsSession, repo, runVersion, runPortDir));
        void Release(LaunchSessions.Attempt ended, int? code, double? seconds)
        {
            ReleaseGameProcess(ended, code, seconds);
            if (plan is null || matchesSaveTarget is not { } matches || !CanContinueGameExit(generation)) return;
            _modules.Save.TryRun("saves.exit", () =>
            {
                if (SelectedRepository == repo && matches()) RefreshHomeSaves(plan);
            });
        }
        var exit = new GameExitCoordinator(_operationReports, _modules.GameLaunch, _deferredExit, () => CanContinueGameExit(generation),
            () => _settingsSession.Current, _repositories.AdapterFor, _launchWrites.RecordLaunchedDirectory,
            _text.Get, Release, () => ScheduleAutoCleanCrashDumps("crash-collect"),
            hint => SetLaunchHint(hint), RestoreFromGameMinimize,
            (summary, report, current) => ShowErrorDialogAsync(_text.Get("launchExitTitle"), summary, report, canShow: current),
            (crash, current) => ShowGameCrashDialogAsync(crash.Reason, crash.Code, crash.Report,
                nvidiaProfileFix: crash.Nvidia, rdna4UpscalerFix: crash.Rdna4,
                runRepo: repo, runVersion: crash.Version, runtimeSeconds: crash.Seconds,
                occurredAt: crash.Ended, dialogEvidence: crash.Evidence, canShow: current));
        try
        {
            await exit.WatchAsync(attempt, plan, repo, larpOutput, larpGpu, retried, sampling, benchmarkFpsObserver,
            exitedBeforeWindow, runVersion, runContract, runPortDir, recoveryCapture,
            (run, version) => exitedBeforeWindow && run.Evidence.Code == 0 &&
                plan is not null && CnfStartupObserver.Matches(repo, plan.Exe)
                ? Task.CompletedTask
                : RecordPersonalRun(attempt, repo, version, run.Evidence.Code, run.Evidence.Seconds,
                    run.Evidence.Ended, run.Forced, exitedBeforeWindow),
            multiplayer ? null : (retry, version) => RestartGameAsync(retry, repo, larpGpu, runPortDir, version, runContract, cloud),
            new GameExitActions(() => _settingsSession.Current.Launch.ExitAfterGame, ExitFromTray,
                pairedScout?.Closed ?? Task.CompletedTask,
                cloud is null ? null : retry => BackupAfterGameAsync(cloud, retry, pairedScout),
                () => cloud == null || _cloud.CanFinish(cloud), ConfirmFailedGameBackupAsync));
        }
        finally { _infoWindowClient.ReleaseScout(pairedScout); }
    }

    private async Task<GameBackupOutcome> BackupAfterGameAsync(CloudBackupSession cloud, bool retry, StarScoutReportHost? scout)
    {
        if (retry && !_cloud.CanRetry(cloud)) return new(GameBackupState.Invalidated, Task.CompletedTask);
        if (retry) scout = null;
        Task closed = Task.CompletedTask;
        var result = CloudBackupResult.Invalidated;
        try
        {
            await _modules.Save.RunAsync("saves.exit-backup", async () =>
                result = await _cloud.BackupAsync(cloud, () => _infoWindowClient.BeginCloudBackup(scout, out closed),
                    _modules.GameLaunch.Token));
        }
        finally { _infoWindowClient.ReleaseScout(scout); }
        return new(result switch
        {
            CloudBackupResult.Succeeded or CloudBackupResult.Skipped => GameBackupState.Complete,
            CloudBackupResult.Failed => GameBackupState.Failed,
            CloudBackupResult.Unavailable => GameBackupState.Unavailable,
            _ => GameBackupState.Invalidated,
        }, closed);
    }

    private bool _gameExitPromptOpen;

    private async Task<GameBackupChoice> ConfirmFailedGameBackupAsync(bool canRetry, Func<bool> current)
    {
        if (!current() || _gameExitPromptOpen) return GameBackupChoice.Return;
        _gameExitPromptOpen = true;
        try
        {
            _minimizedForGame = false;
            ShowLauncherWindow();
            var dialog = GameBackupDialog.Create(Content.XamlRoot,
                LauncherDialogTheme.FromPalette(_palette, LauncherCornerStyle.RoundedFor(Root)), _text, canRetry);
            var answer = await LauncherDialog.TryShowSerializedAsync(dialog, "saves", current, _modules.GameLaunch.Token);
            return answer switch
            {
                ContentDialogResult.Primary => GameBackupChoice.Retry,
                ContentDialogResult.Secondary => GameBackupChoice.Exit,
                _ => GameBackupChoice.Return,
            };
        }
        finally { _gameExitPromptOpen = false; }
    }

    /// <summary>取消部署或预编译。游戏已启动时先请求正常关闭，再由用户决定是否强停。</summary>
    private void ForceStopCurrentLaunch()
    {
        if (CurrentStopPlan() is not { } plan) return;
        _modules.Theme.TryRun("launch.stop-sound", () => PlayThemeSound("back"));
        if (CurrentStopPlan() != plan) return;
        var target = plan.Target;
        if (target is not null)
        {
            switch (plan.Action)
            {
                case GameSettingsSession.StopAction.Close:
                    _ = _modules.GameLaunch.RunAsync("game.close", () => RequestGameCloseAsync(target));
                    return;
                case GameSettingsSession.StopAction.Wait:
                    SetLaunchHint(WaitingForGameExit);
                    return;
            }
        }
        if (target is not null) _preparation.MarkForceStopped();
        // The watcher owns the terminal notification even if Kill fails or exit is delayed.
        CancelLaunchPreparation();
        if (target is not null)
            _ = _modules.GameLaunch.RunAsync("launch.force-stop", () => KillTrackedPortProcesses(target, "强行停止"));
        if (plan.Pending)
        {
            _ = _modules.GameLaunch.RunAsync("launch.stop-loading", () => ReturnFromLaunchLoadingAsync());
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
        bool show = CurrentStopPlan() is not null;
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

    private async Task KillTrackedPortProcesses(Process process, string reason)
    {
        if (Sessions.Active is not { } attempt || attempt.Process != process) return;
        LauncherLog.Write("launch", $"{reason}：结束端口进程树（pid {process.Id}）");
        if (await attempt.ForceStopAsync(process, LauncherProcess.IsRunningNoPump) is not { } error) return;
        LauncherLog.Write("launch", $"{reason}：结束端口进程失败：{error.Message}");
        if (!_closed && attempt.CanHandleExit && attempt.Process == process)
            SetLaunchHint(GameText("游戏仍在运行，请重试", "遊戲仍在執行，請重試",
                "The game is still running. Try again.", "ゲームはまだ実行中です。もう一度お試しください。"));
    }

    private bool LaunchButtonNeedsGameDirectory() =>
        LaunchAvailability.NeedsDirectory(_settingsSession.Current, SelectedRepository, RepositoryPickerPanel.SelectedVersion,
            (repo, version) => ContractNeedsGamePath(repo, version, _repositories.AdapterFor(repo)));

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

    private RepositoryVersion? BlockedLaunchVersion(string? repo, string requested) =>
        LaunchAvailability.BlockedVersion(_settingsSession.Current, ActiveRepositoryCatalog, repo, requested);

    private readonly LaunchAvailability.LocalChecks _localChecks = new();

    private LaunchAvailability.Local? CaptureLocalPort() =>
        _closed || _exitRequested || _launchInFlight || SelectedRepository != CustomRepositoryId
            ? null : LaunchAvailability.Local.Capture(_settingsSession.Current);

    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null || RepositoryPickerPanel is null)
            return;
        _localChecks.Refresh(SelectedRepository);
        RefreshHomeSaves();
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
        if (SelectedRepository == CustomRepositoryId)
        {
            _ = _modules.GameLaunch.RunAsync("launch.local.caption", async () =>
            {
                if (await _localChecks.CheckAsync(false, CaptureLocalPort, _modules.GameLaunch.Token) is not { } state) return;
                var (exists, choose) = state;
                LaunchButton.IsEnabled = true;
                LaunchLabel.Text = _text.Get(choose ? "launchChooseGameDir" : exists ? "launch" : "customRepositoryChoose");
                bool active = _settingsSession.Game.IsRunning && _settingsSession.Game.Repo == CustomRepositoryId;
                SetLaunchSymbol(choose || !exists ? FolderGlyph : active ? "\uE7FC" : null);
                AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
            });
            return;
        }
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
        else
        {
            var installed = _settingsSession.Current.FindInstalled(repo);
            string wanted = RepositoryPickerPanel.SelectedVersion;
            if (LaunchRequest.Deployment(installed, wanted) is { } installAction)
            {
                labelKey = installAction;
                glyph = DownloadGlyph;
            }
            else
            {
                string version = installed!.Version;
                var contract = VersionFor(repo, version);
                bool compile = ShaderPreflight.AutoEnabled(settings, repo, version, contract)
                    && ShaderPreflight.SupportsLaunchPrecompile(contract, _repositories.AdapterFor(repo), settings, repo, version)
                    && !_shaderPreflight.ShadersReady(settings, repo, version);
                labelKey = compile ? "launchCompileShaders" : "launch";
                if (labelKey == "launchCompileShaders") glyph = FlashGlyph;
            }
        }

        LaunchButton.IsEnabled = true;
        LaunchLabel.Text = _text.Get(labelKey);
        bool running = _settingsSession.Game.IsRunning && string.Equals(_settingsSession.Game.Repo, repo, StringComparison.OrdinalIgnoreCase);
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
