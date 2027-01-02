using System.Text.RegularExpressions;
using System.Xml.Linq;
using LauncherVI.Shared;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException("Assertion failed: " + message);
}

var receiptStreamClock = new StartupClock();
var receiptStream = new LauncherVI.GameStartupProgress(95, receiptStreamClock);
const string receipt = "file 1 of 4";
Assert(receiptStream.Read(receipt) is { Overall: 96, Measured: 25 }, "stage counters");
receiptStreamClock.Now = 4000;
Assert(receiptStream.Read(receipt)?.Overall == 96, "four seconds still determinate");
receiptStreamClock.Now++;
Assert(receiptStream.Read(receipt) is { Overall: null, Measured: 25 }, "stalled overall progress");
var nextStartup = new LauncherVI.GameStartupProgress(95, receiptStreamClock);
Assert(nextStartup.Read(receipt)?.Overall == 96, "new launch resets heartbeat");
Assert(receiptStream.Read("error: file 2 of 4") is { Highlight: "error: file 2 of 4", Measured: null }, "highlight priority");
Assert(receiptStream.Read("pipelines: listed=100 queued=80") is { Pipeline: true, Total: 80 }, "queue peak");
Assert(receiptStream.Read("dropped per frame: 0 without a host pipeline (20 being made)") is { Current: 60, Measured: 75 }, "measured remaining");
Assert(nextStartup.Read("dropped per frame: 0 without a host pipeline (20 being made)") is { Current: 0, Total: 20 }, "independent peaks");
Assert(receiptStream.Read("unknown") == null, "ignore unknown receipts");
DarnerProgressChecks.Run(Assert);

var warmup = new LauncherVI.GameStartupProgress(95, receiptStreamClock, "SavageCore/EngineHook");
Assert(warmup.Read("INFO [boot] settings 99 / 100") == null, "no synthetic ratios before prewarm");
foreach (var (language, prefix) in new[] { ("en", "Stage"), ("ja", "ステージ"), ("zh-Hant", "階段"), ("zh-CN", "阶段") })
{
    var localized = new LauncherVI.GameStartupProgress(95, receiptStreamClock, "owner/EngineHook", language);
    Assert(localized.Read("textures store walk: 3 / 4") is { Highlight: { } note, Measured: 52.5 } &&
        note.StartsWith(prefix + " 2/4"), "localized startup receipt " + language);
}
Assert(warmup.Read("pieces update.rpf (2/12): 600 / 1200") is { Highlight: { } archive, Measured: 1.875 } &&
    archive.Contains("1/4"), "archive count must use the weighted stage, not the file ratio");
Assert(warmup.Read("textures store walk: 100 / 200") is { Highlight: { } texture, Measured: 40, Overall: 96.6 } &&
    texture.Contains("2/4"), "texture stage drives both in-card and theme progress");
Assert(warmup.Read("INFO [boot] " + new string('x', 4096) + " 99/100") == null &&
    warmup.Read("INFO [boot] options: error: previous run failed") == null &&
    warmup.Read("pieces checking old.rpf (1/12)") == null, "trace and delayed receipts cannot replace the current stage");
Assert(warmup.Read("shaders pixel forms: 500 / 1000") is { Measured: 75 } &&
    warmup.Read("pipelines 10 / 20") is { Measured: 92 } &&
    warmup.Read("prewarm done in 2 s") is { Measured: 99.5 }, "four weighted EngineHook stages");
Assert(nextStartup.Read(receipt)?.Measured == 25 &&
    new LauncherVI.GameStartupProgress(95, receiptStreamClock, "owner/EngineHook").Read("prewarm device on AMD") is { Measured: 0.5 },
    "a second run and a non-EngineHook port have independent progress");

// 1. 0.4.0 截图原痛点用例：拆分长副文案、独立计时与真进度百分比
var dl = LaunchProgressPresentation.Build("极速下载中 (13.6 MB / 27.1 MB) · 0:12", 50.2, "启动游戏中");
Assert(dl.StageTitle == "启动游戏中", $"unexpected StageTitle: {dl.StageTitle}");
Assert(dl.DetailText == "极速下载中 (13.6 MB / 27.1 MB)", $"unexpected DetailText: {dl.DetailText}");
Assert(dl.ElapsedText == "0:12", $"unexpected ElapsedText: {dl.ElapsedText}");
Assert(dl.PercentText == "50%", $"unexpected PercentText: {dl.PercentText}");
Assert(!dl.IsIndeterminate && dl.Percentage is >= 50.1 and <= 50.3, "expected determinate 50.2%");
Assert(dl.StageGlyph == LaunchProgressPresentation.DownloadGlyph, "expected DownloadGlyph");
Assert(dl.AccessibleSummary.Contains("极速下载中 (13.6 MB / 27.1 MB)") && dl.AccessibleSummary.Contains("50%") && dl.AccessibleSummary.Contains("0:12"),
    $"unexpected summary: {dl.AccessibleSummary}");

// 2. 独立 fallbackElapsed 计时（RenderStage 路径）与四语图标识别
var shader = LaunchProgressPresentation.Build("正在编译着色器 1,400 / 74,416（约剩 85 分钟）", 68.7, "Launching game...", TimeSpan.FromSeconds(75));
Assert(shader.ElapsedText == "1:15", $"expected 1:15, got {shader.ElapsedText}");
Assert(shader.PercentText == "69%", $"expected 69%, got {shader.PercentText}");
Assert(shader.StageGlyph == LaunchProgressPresentation.ShaderGlyph, "expected ShaderGlyph");

var verifyJa = LaunchProgressPresentation.Build("ファイルを検証中...", null, "ゲームを起動中");
Assert(verifyJa.IsIndeterminate && verifyJa.PercentText == string.Empty, "null percent must be indeterminate");
Assert(verifyJa.StageGlyph == LaunchProgressPresentation.VerifyGlyph, "expected VerifyGlyph for ja");

var dlTw = LaunchProgressPresentation.Build("極速下載中 (20 MB / 40 MB)", 120, "正在啟動遊戲");
Assert(dlTw.Percentage == 100 && dlTw.PercentText == "100%", "percent > 100 must clamp to 100");
Assert(dlTw.StageGlyph == LaunchProgressPresentation.DownloadGlyph, "expected DownloadGlyph for zh-Hant");

// 3. 异常浮点与空文案安全兜底
var nan = LaunchProgressPresentation.Build(null, double.NaN, "启动游戏中");
Assert(nan.IsIndeterminate && nan.Percentage is null && nan.DetailText == string.Empty, "NaN must fall back to indeterminate");

var neg = LaunchProgressPresentation.Build("Starting the game", -5, "Starting game");
Assert(neg.Percentage == 0 && neg.PercentText == "0%" && neg.StageGlyph == LaunchProgressPresentation.LaunchGlyph, "negative percent must clamp to 0");

// 4. 卡片使用当前阶段真实分母，不使用任务进度条预留的区间。
Assert(LaunchProgressPresentation.StagePercent(136, 271) is > 50 and < 51, "download stage uses transferred bytes");
Assert(LaunchProgressPresentation.StagePercent(18, 24) == 75, "pipeline stage uses pipeline total");
Assert(LaunchProgressPresentation.StagePercent(1, 0) is null &&
    LaunchProgressPresentation.StagePercent(0, -1) is null, "unknown total remains indeterminate");
Assert(LaunchProgressPresentation.StagePercent(100, 99) == 100 &&
    LaunchProgressPresentation.StagePercent(-1, 10) == 0, "stage percentage must stay in range");

// CC reports every 150 ms, sooner than the old 220 ms storyboard could finish.
// Include duplicate status updates and a timer tick while the bar is moving.
double bar = 12;
double goal = LaunchProgressPresentation.StagePercent(129, 480)!.Value;
foreach (int frameMs in new[] { 8, 16, 33 })
{
    bar = 12;
    for (int ms = 0; ms < 1500; ms += frameMs)
    {
        double measured = Math.Min(goal, 12 + 2 * (1 + ms / 150));
        string detail = ms % 100 < 50 ? "CC · 1.3 MB/s" : "CC · 1.4 MB/s";
        var report = LaunchProgressPresentation.Build(detail, measured, "部署仓库", TimeSpan.FromMilliseconds(ms));
        double next = LaunchProgressPresentation.AdvanceBar(bar, report.Percentage!.Value,
            TimeSpan.FromMilliseconds(frameMs), false);
        Assert(next >= bar && next <= measured, $"bar jumped at {ms} ms: {bar} -> {next}");
        if (ms >= 120 && ms < 150)
            Assert(next > 13.8, "bar must move before the next download report");
        bar = next;
    }
    Assert(bar == goal && LaunchProgressPresentation.Build(null, bar, "部署仓库").PercentText == "27%",
        "12.9 / 48 MB must settle at the correct fraction without another report");
}
Assert(LaunchProgressPresentation.AdvanceBar(12, 27, TimeSpan.Zero, false) == 12 &&
    LaunchProgressPresentation.AdvanceBar(12, 27, TimeSpan.Zero, true) == 27 &&
    LaunchProgressPresentation.AdvanceBar(27, 0, TimeSpan.FromMilliseconds(1), false) == 0 &&
    LaunchProgressPresentation.AdvanceBar(27, 100, TimeSpan.FromSeconds(1), false) == 100,
    "same-frame refresh, reduced motion, true restart and resume after a stall");

// 5. 540 DIP 窄窗的排行榜和估帧卡可能分别与启动面板相交。扩宽后两张卡独立恢复。
Assert(LaunchProgressPresentation.OverlapsControls(-56, -90, 324, 58, 384, 234), "compact leaderboard collides");
Assert(LaunchProgressPresentation.OverlapsControls(-56, 70, 324, 206, 384, 234), "compact FPS card collides");
Assert(!LaunchProgressPresentation.OverlapsControls(-439, 70, -59, 206, 384, 234), "clear horizontal space restores widget");
Assert(!LaunchProgressPresentation.OverlapsControls(-56, -158, 324, -10, 384, 234), "clear vertical space restores widget");

// 6. XAML & C# 关键设计契约回归断言
string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!File.Exists(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.xaml")))
    repoRoot = Directory.GetCurrentDirectory();

string xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.xaml"));
string progressCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.LaunchProgress.cs"));
string themesCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.Themes.cs"));
string launchCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.Launch.cs"));

Assert(xaml.Contains("x:Name=\"LaunchProgressCard\""), "LaunchProgressCard missing in XAML");
Assert(xaml.Contains("x:Name=\"LaunchProgressDetailText\"") && xaml.Contains("TextWrapping=\"Wrap\""), "wrappable detail text missing");
Assert(xaml.Contains("x:Name=\"LaunchCardProgressBar\""), "LaunchCardProgressBar missing");
Assert(Regex.IsMatch(xaml, @"x:Name=""Disabled""[\s\S]{0,200}To=""0\.82"""), "LaunchButton Disabled opacity should be >= 0.82");
// Check that the gold presenter preserves the button's shape, content and progress feedback.
var gold = XDocument.Load(Path.Combine(repoRoot, "src", "MainWindow", "GoldLaunch.xaml"));
XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
var presenter = gold.Descendants(ui + "ContentPresenter").Single();
Assert((string?)presenter.Attribute("CornerRadius") == "{TemplateBinding CornerRadius}" &&
    (string?)presenter.Attribute("Content") == "{TemplateBinding Content}",
    "the gold presenter must preserve the shell's corner radius and launch content");
var states = presenter.Descendants(ui + "VisualState").ToDictionary(s => (string)s.Attribute(x + "Name")!);
Assert(new[] { "Normal", "PointerOver", "Pressed", "Disabled" }.All(states.ContainsKey) &&
    states["Disabled"].Descendants(ui + "Setter").Any(s =>
        (string?)s.Attribute("Target") == "ContentPresenter.Opacity" && (string?)s.Attribute("Value") == ".82"),
    "the gold action must retain input feedback and legible disabled progress");
Assert(progressCs.Contains("preservePercentWhenNull") && progressCs.Contains("_reduceMotion"), "LaunchProgress.cs must preserve percent and respect _reduceMotion");
Assert(progressCs.Contains("CompositionTarget.Rendering += RenderLaunchProgress") &&
    progressCs.Contains("CompositionTarget.Rendering -= RenderLaunchProgress") &&
    progressCs.Contains("LaunchProgressPresentation.AdvanceBar(") &&
    !progressCs.Contains("Storyboard.SetTarget(anim, LaunchCardProgressBar)"),
    "progress reports must share a frame clock and release it when idle");
Assert(progressCs.Contains("LayoutUpdated += AvoidLaunchWidgetOverlap") && progressCs.Contains("LayoutUpdated -= AvoidLaunchWidgetOverlap") &&
    progressCs.Contains("_launchWidgetClips.Clear()"), "temporary widget clips and event subscription must be released");
string workshopTransfers = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "WorkshopPane.Transfers.cs"));
string workshopBatch = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "WorkshopPane.Batch.cs"));
string workshopUpdates = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "WorkshopPane.Updates.cs"));
string workshop = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "WorkshopPane.xaml.cs"));
string homeCanvas = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.HomeCanvas.cs"));
string settingsPane = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "SettingsPane.xaml.cs"));
string workshopBindings = File.ReadAllText(Path.Combine(repoRoot, "src", "Settings", "SettingsPane.WorkshopBindings.cs"));
Assert(workshopTransfers.Contains("_transferChanged.Publish(current)") &&
    settingsPane.Contains("BindWorkshopNotifications(receivers)") &&
    workshopBindings.Contains("WorkshopControl.TransferChanged.Subscribe(receivers.Mod,") &&
    workshopBindings.Contains("WorkshopControl.TransferResult.Subscribe(receivers.Mod,") &&
    settingsPane.Contains("WorkshopTransferChanged => WorkshopControl.TransferChanged") &&
    progressCs.Contains("WorkshopTransferChanged.Subscribe(_modules.Workshop,") &&
    homeCanvas.Contains("WorkshopTransferChanged.Subscribe(_modules.Mod,"),
    "Settings and home must subscribe to workshop transfer updates under the owning module lifetimes");
Assert(progressCs.Contains("LaunchProgressCard.UnregisterPropertyChangedCallback") &&
    progressCs.Contains("card.UnregisterPropertyChangedCallback") &&
    progressCs.Contains("LaunchProgressCard.Visibility != Visibility.Visible") &&
    progressCs.Contains("available ? _workshopTransfer : null") &&
    progressCs.Contains("LaunchProgressCard.RegisterPropertyChangedCallback"),
    "Workshop progress must yield to the game or repository and resume on visibility changes");
Assert(Regex.IsMatch(progressCs, @"if \(_buttonInstallAction is not null\)\s*\{\s*LaunchProgressCard.Visibility = Visibility.Collapsed;\s*ShowInstallProgress\([^;]+;\s*return;") &&
    progressCs.Contains("t.Id == _buttonDownloadId && t.IsActive") &&
    progressCs.Contains("if (_buttonInstallAction is not null || _unifiedDownloadDepth > 0) return;"),
    "Deployment must stay in the button before, during and between downloads and use only its own progress");
Assert(workshopTransfers.Contains("TransferHost.Child = _transferCard.Card") &&
    workshopTransfers.Contains("generation == _generation") && workshopTransfers.Contains("owner._transfers.Remove(this)") &&
    workshopTransfers.Contains("_current?.Cancel()") && workshopTransfers.Contains("_bar.Value = 0"),
    "Workshop progress must ignore stale callbacks, support cancellation and reset after a transfer");
Assert(workshop.Contains("state.Activity?.Update(state.Progress)") &&
    workshopBatch.Contains("transfer.StartStep(") && workshopBatch.Contains("offset + index, count") &&
    workshopUpdates.Contains("CreateLinkedTokenSource(transfer.Token, taskHandle.Token)") &&
    workshopUpdates.Contains("batchToken: modCts.Token") && !workshopUpdates.Contains("DialogProgress"),
    "Single installs, multi-build batches and updates must share non-modal progress");
Assert(themesCs.Contains("if (_launchLoadingScreenOpen)") && themesCs.Contains("BeginInlineLaunchProgress()") && themesCs.Contains("EndInlineLaunchProgress()"),
    "Themes.cs must keep theme loading screen separate and wire inline lifecycle");
Assert(launchCs.Contains("preservePercentWhenNull: true") && launchCs.Contains("ResetInlineLaunchStageProgress()"),
    "Launch.cs RenderStage must preserve determinate percent across timer ticks");

Assert(launchCs.Contains("UpdateStageCaption(text, stagePercent)") && launchCs.Contains("UpdateStageCaption(text, shown)") &&
    launchCs.Contains("StartStage(_text.Get(\"launchVerifying\"))"), "stage percentages must reach card and reset on verification");
Assert(launchCs.Contains("gameGeneration == _stageGeneration") && launchCs.Contains("_inlineLaunchLoading ? measured : overall"),
    "game output must remain in the same launch and keep estimated theme percentages off the card");
Assert(launchCs.Contains("downloadGeneration != _stageGeneration"), "late download callback must not overwrite next stage");
string shaderSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "ShaderCompilation.cs"));
Assert(launchCs.Contains("int stage = _stageGeneration;") &&
    launchCs.Contains("() => stage == _stageGeneration && CanContinueGameExit(generation)") &&
    shaderSource.Contains("new ShaderSession(current, token)") &&
    Regex.IsMatch(shaderSource, @"new Progress<PrecompileProgress>\(value =>\s*\{\s*if \(!session.Active\) return;[^{}]*present\(value\)"),
    "late shader callback must not overwrite next stage");

// Required and optional extra callbacks now belong to individual download tasks.
string coordinator = File.ReadAllText(Path.Combine(repoRoot, "src", "Engine", "LauncherUpdateCoordinator.cs"));
string requiredSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchRequiredExtras.cs"));
string optionalSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchExtraDownloads.cs"));
Assert(requiredSource.Contains("extraTask.ReportStatus(RepositoryExtras.LocalizeProgress") &&
    optionalSource.Contains("extraTask.ReportStatus(localized, percent)") &&
    Regex.IsMatch(coordinator, @"internal void ReportStatus\(string status, double\? percent = null\)\s*\{\s*lock \(_gate\)\s*\{\s*if \(!_isActive\) return;"),
    "late extra callbacks must only target the original task and ignore completed tasks");

// 7. WinUI 接线约束。目前测试项目不加载 Windows App SDK，按方法限定检查范围。
static string MethodBody(string source, string signature)
{
    int start = source.IndexOf(signature, StringComparison.Ordinal);
    Assert(start >= 0, "missing " + signature);
    int end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
    Assert(end > start, "missing method body for " + signature);
    return source[start..end];
}

string back = MethodBody(themesCs, "void InlineLaunch_PreviewKeyDown(");
Assert(back.Contains("VirtualKey.Escape or VirtualKey.Back") &&
    Regex.IsMatch(back, @"if \(args\.KeyStatus\.WasKeyDown \|\| _returningFromLaunchLoading\)\s*return;"),
    "Esc and Backspace must ignore key repeat and the entire dismissal animation");
Assert(Regex.IsMatch(back, @"if \(_themePreviewCancellation is null && _launchInFlight\)\s*\{\s*ForceStopCurrentLaunch\(\);\s*return;\s*\}") &&
    !back.Contains("CancelLaunchPreparation(") && !back.Contains("KillTrackedPortProcesses(") && back.Contains("ReturnFromLaunchLoadingAsync()"),
    "only a real, pending launch may enter the normal stop flow from the loading screen");
string stop = MethodBody(launchCs, "void ForceStopCurrentLaunch(");
Assert(Regex.IsMatch(stop, @"case GameSettingsSession.StopAction.Close:\s*_ = _modules\.GameLaunch\.RunAsync\(""game\.close"", \(\) => RequestGameCloseAsync\(target\)\);\s*return;") &&
    Regex.IsMatch(stop, @"case GameSettingsSession.StopAction.Wait:\s*SetLaunchHint\(WaitingForGameExit\);\s*return;") &&
    stop.IndexOf("CancelLaunchPreparation()", StringComparison.Ordinal) > stop.IndexOf("GameSettingsSession.StopAction.Wait", StringComparison.Ordinal) &&
    stop.IndexOf("KillTrackedPortProcesses(target,", StringComparison.Ordinal) > stop.IndexOf("CancelLaunchPreparation()", StringComparison.Ordinal),
    "requesting a normal close and waiting for exit must both return before forced cancellation");
string trayCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.Tray.cs"));
string windowCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.xaml.cs"));
string sessionCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.GameSettings.cs"));
string closeRequest = MethodBody(sessionCs, "Task RequestGameCloseAsync(");
Assert(closeRequest.Contains("await Sessions.RequestCloseAsync(process, token)") &&
    closeRequest.IndexOf("process != _gameProcess", StringComparison.Ordinal) >
    closeRequest.IndexOf("await Sessions.RequestCloseAsync", StringComparison.Ordinal),
    "late close acknowledgements must still belong to the tracked game");
string runCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "GameRunCoordinator.cs"));
string samplingCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "GameRunSampling.cs"));
Assert(!launchCs.Contains("TaskCompletionSource<GameRunExitOutcome>") &&
    launchCs.Contains("coordinator.EnsureWatcher(WatchInterruptedGameAsync)") &&
    runCs.Contains("GameRunSampling.EnsureWatcherAsync(lifetime, _attempt, fallback, _sampling)") &&
    sessionCs.Contains("GameRunSampling.EnsureWatcherAsync(_modules.GameLaunch, attempt, WatchInterruptedGameAsync)") &&
    samplingCs.Contains("await sample.ObserveExitAsync(preparationCompleted: false)") &&
    !launchCs.Contains("selected.HandoffAsync(") && !launchCs.Contains("coordinator.StartAsync(") &&
    Regex.Matches(launchCs, "await coordinator[.]LaunchAsync").Count == 1 &&
    Regex.Matches(runCs, "await StartAsync").Count == 1 &&
    runCs.Contains("await selected.HandoffAsync(") &&
    runCs.Contains("observation == StartupWindowObservation.Seen ? ready.Capture : null") &&
    runCs.Contains("run.CompleteStartupAsync(") && samplingCs.Contains("ObserveExitAsync(preparationCompleted: true)") &&
    runCs.Contains("run.Outcome,") && runCs.Contains("run.QueueMetricsAsync("),
    "normal and interrupted launches must share the exit observer and cancellable metrics delivery");
Assert(Regex.IsMatch(trayCs, @"void ExitFromTray\(\)\s*=>\s*RequestExit\(warnedAboutTasks:\s*false\);"),
    "tray Exit must enter the shared exit path without skipping the active-task prompt");
string trayExit = MethodBody(trayCs, "void RequestExit(");
string taskPrompt = MethodBody(trayCs, "Task ConfirmTaskExitAsync(");
Assert(trayExit.Contains("_deferredExit.Decide(Environment.HasShutdownStarted, warnedAboutTasks, () => HasPendingTasks)") &&
    Regex.IsMatch(trayExit, @"if \(decision == GameSettingsSession\.DeferredExit\.Decision\.Confirm\)\s*\{\s*_ = _modules\.Core\.RunAsync\(""ConfirmTaskExit"", \(\) => ConfirmTaskExitAsync\(\)\);\s*return;") &&
    trayExit.IndexOf("ConfirmTaskExitAsync()", StringComparison.Ordinal) < trayExit.IndexOf("decision == GameSettingsSession.DeferredExit.Decision.WaitForGame", StringComparison.Ordinal) &&
    taskPrompt.Contains("defaultButton: ContentDialogButton.Close") &&
    Regex.IsMatch(taskPrompt, @"== ContentDialogResult\.Primary\)\s*RequestExit\(warnedAboutTasks:\s*true\);") &&
    !taskPrompt.Contains("_modules.RequestStop()") && !taskPrompt.Contains("_exitRequested = true"),
    "only an explicit confirmation can dismiss active tasks when no game is running");
Assert(Regex.IsMatch(taskPrompt, @"if \(_taskExitPromptOpen\)\s*\{\s*ShowFromTray\(\);\s*return;") &&
    taskPrompt.Contains("IsWindowMinimized()) ShowFromTray()") &&
    taskPrompt.Contains("finally { _taskExitPromptOpen = false; }"),
    "restore the minimized window and focus an existing exit prompt on repeated requests");
string prepareCancel = MethodBody(launchCs, "void CancelLaunchPreparation(");
Assert(!trayCs.Contains("KillTrackedPortProcesses(") && !trayCs.Contains("TryRequestGameClose(") &&
    !windowCs.Contains("KillTrackedPortProcesses(") && !prepareCancel.Contains("Kill") && !prepareCancel.Contains("_gameProcess") &&
    trayExit.Contains("decision == GameSettingsSession.DeferredExit.Decision.WaitForGame") && trayExit.Contains("MinimizeToTaskbarForGame()") &&
    trayExit.IndexOf("_modules.RequestStop()", StringComparison.Ordinal) > trayExit.IndexOf("decision == GameSettingsSession.DeferredExit.Decision.WaitForGame", StringComparison.Ordinal) &&
    MethodBody(trayCs, "void ShowFromTray(").Contains("_deferredExit.Cancel()") &&
    sessionCs.Contains("GameRelease.Complete(attempt, code, seconds, _modules.GameLaunch, _deferredExit") &&
    File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "GameRelease.cs")).Contains("deferred.TryComplete()"),
    "closing the launcher must keep tracked games and their pipe readers alive until the last game exits");
string preview = MethodBody(themesCs, "Task ShowGameLoadingPreviewAsync(");
string previewSession = MethodBody(File.ReadAllText(Path.Combine(repoRoot, "src", "Theme", "LauncherSceneSync.cs")), "Task PreviewAsync(");
Assert(preview.Contains("LauncherSceneSync.PreviewAsync(") && preview.Contains("}, ReturnFromLaunchLoadingAsync,") &&
    previewSession.Contains("if (!token.IsCancellationRequested && current()) await close();") && !preview.Contains("CancelLaunchPreparation(") && !preview.Contains("KillTrackedPortProcesses(") &&
    !preview.Contains("ForceStopCurrentLaunch("),
    "preview timeout must only dismiss playback");

string playback = File.ReadAllText(Path.Combine(repoRoot, "src", "Theme", "LauncherThemePlayback.xaml.cs"));
string show = MethodBody(playback, "Task<bool> ShowGameLaunchAsync(");
Assert(!show.Contains("Task.Delay(") && Regex.Matches(show, @"OpenSurfaceAsync\(run\)").Count == 1,
    "text fallback must return without polling for media or reopening the surface");
string first = MethodBody(playback, "void MarkFirstFrame(");
Assert(first.Contains("PublishLoadingStatus(run)") && first.Contains("run.FirstFrame.TrySetResult()"),
    "the renderer must receive the current status at first frame");
Assert(MethodBody(playback, "bool TryStartFrames(").Contains("first.ImageOpened += (_, _) => MarkFirstFrame(run)") &&
    first.Contains("!IsActive(run)") && Regex.Matches(first, @"_renderClock\.Start\(").Count == 1 &&
    Regex.IsMatch(first, @"if \(_frames\.Length > 1 \|\| \(_frames\.Length == 1 && run\.IsIntro\)\)\s*_renderClock\.Start\(suspended: _surfaceSuspended && !run\.IsIntro\);") &&
    MethodBody(playback, "void SetSurfaceSuspended(").Contains("_renderClock.SetSuspended(suspended);") &&
    MethodBody(playback, "void ClearFrames(").Contains("_renderClock.Stop()"),
    "only decoded animation frames and timed intros start the clock, never a still loading screen");
RenderClockChecks.Run(Assert);

string startup = MethodBody(playback, "Task StartWebRendererAsync(");
Assert(startup.Contains("Task.WhenAny(") && startup.Contains("!run.FirstFrame.Task.IsCompleted") &&
    Regex.IsMatch(startup, @"ShowStatusPanel\(\);[\s\S]*if \(!run.IsIntro && !isPreview\)\s*return;") &&
    first.Contains("HideStatusPanel();") &&
    MethodBody(playback, "void ShowStatusPanel(").Contains("themeLoadingProgressUnknown"),
    "a slow WebView must not block the game launch or leave an empty intro");
Assert(preview.Contains("isPreview: true") && show.Contains("await StartWebRendererAsync(run, theme, isPreview)") &&
    startup.Contains("await startup;"), "preview duration must start after renderer startup, even during a slow launch");
string initialize = MethodBody(playback, "Task InitializeRendererAsync(");
Assert(initialize.Contains("CreateLinkedTokenSource(run.Token)") && initialize.Contains("startup.CancelAfter(WebStartupTimeout)") &&
    initialize.Contains("if (IsActive(run) && !run.Token.IsCancellationRequested)") && initialize.Contains("ReportWebFailure(run,"),
    "late WebView initialization must honor playback cancellation and report failures only to its own run");
string failed = MethodBody(playback, "void ReportGameFailure(");
Assert(failed.Contains("run.FailureReported") && failed.Contains("ReleaseSoundtrack(run);") &&
    failed.Contains("ClearFrames();") && failed.Contains("ShowStatusPanel();") &&
    Regex.IsMatch(failed, @"DispatcherQueue.TryEnqueue[\s\S]*if \(!IsActive\(run\)\) return;\s*ReleaseWebRenderer\(run\);\s*PlaybackFailed\?\.Invoke\(key\);"),
    "failed game playback keeps progress, cleans up once outside WebView callbacks, and notifies only the active window");
string intro = MethodBody(playback, "Task PlayLauncherIntroAsync(");
Assert(!playback.Contains("LauncherThemePreview.Open(") && !playback.Contains("StaticScene") &&
    intro.Contains("reduceMotion || _highContrast") && intro.Contains("themePlaybackWebFailed") &&
    intro.Contains("themePlaybackMediaFailed") && intro.Contains("await ClosePlaybackAsync(run);"),
    "intro playback skips reduced motion, reports failures and never substitutes cover art");

string installation = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchInstallation.cs"));
string deployment = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchDeployment.cs"));
Assert(installation.Contains("bool select = true") &&
    Regex.IsMatch(installation, @"if \(select\)\s*\{\s*guard.Adopt\(port.Version\);\s*adopt\(port\);") &&
    deployment.Contains("Registration.Commit(build, select: select") &&
    deployment.Contains("RegisteredTarget(live) != priorTarget") &&
    deployment.Contains(".InstallAsync(ReadForPublication,") &&
    deployment.Contains("Task.Factory.StartNew(current,"),
    "background client deployment rechecks the session and registered target without adopting the picker");
string launchFlow = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "GameLaunchFlow.cs"));
string stages = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchStages.cs"));
string prerequisiteCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Launch", "LaunchPrerequisites.cs"));
Assert(launchCs.Contains("onDeployment => EnsureInstalledAsync(job, repo, requestedVersion, requiredExtras, token, onDeployment,") &&
    launchCs.Contains("selected.ForClientDownload()") && !launchCs.Contains("guard.Adopt(") &&
    installation.Contains("guard.Adopt(port.Version)") && installation.Contains("guard.Saved") &&
    launchCs.Contains("new LaunchStages(oneClick, trial is not null || multiplayer is not null, installAction is not null") &&
    Regex.IsMatch(stages, @"await install\(\(\) =>\s*\{\s*if \(trial\) throw new InvalidOperationException\(trialError\);\s*deploy = true;") &&
    Regex.IsMatch(installation, @"InstallPolicy.For\([\s\S]*?installed\?\.IsAdopted == true[\s\S]*?VerifyCurrentAsync\([\s\S]*?if \(verified is not null\) return verified;[\s\S]*?if \(decision == InstallDecision.VerifyOnly\)[\s\S]*?return null;[\s\S]*?wanted = targetVersion;[\s\S]*?onDeployment\(\);[\s\S]*?beginProgress\(") &&
    launchCs.Contains("action => BeginInstallProgress(job, action, token)") &&
    MethodBody(launchCs, "private RepositoryProgress BeginInstallProgress(").Contains("StartStage(action);") &&
    Regex.IsMatch(stages, @"if \(deploy\)\s*\{\s*deployed\(\);\s*EnsureCurrent\(token\);\s*if \(!oneClick && !trial\) return LaunchStep.Deployed;") &&
    launchCs.Contains("LaunchCurrent, guard, select: client is null), RenderRepositorySelection,") &&
    launchCs.Contains("await prerequisites.RunAsync(flow, job, request,") &&
    prerequisiteCs.Contains("return flow.RunStagesAsync<InstalledPort, RepositoryVersion>") &&
    launchFlow.Contains("await CompletePreparationAsync(step, port,") &&
    launchCs.Contains("flow.PublishStep(step, () => prerequisites.NeedsCompile(") &&
    launchFlow.Contains("bool deployed = step == LaunchStep.Deployed;") && launchFlow.Contains("key = needsCompile() ?"),
    "Repairing a damaged import must pin the chosen version and stop after deployment by default");
string join = MethodBody(launchCs, "Task LaunchMultiplayerAsync(");
int gate = join.IndexOf("request.RequiresTicketTransport", StringComparison.Ordinal);
int processGate = runCs.IndexOf("RequiresTicketTransport: true", StringComparison.Ordinal);
Assert(gate >= 0 && gate < join.IndexOf("await NavigateToAsync(", StringComparison.Ordinal) &&
    join.Contains("MpError(\"ticketUnavailable\")") &&
    processGate >= 0 && processGate < runCs.IndexOf("await multiplayer.ResolveAsync(", StringComparison.Ordinal),
    "Do not leave the lobby or issue a directory ticket until the game can forward it");
Assert(runCs.Contains("captureRecovery: multiplayer is null") &&
    runCs.IndexOf("await multiplayer.ResolveAsync(", StringComparison.Ordinal) >
        runCs.IndexOf("await selected.HandoffAsync(", StringComparison.Ordinal) &&
    runCs.Contains("LauncherLarpLaunch.MultiplayerEnvironmentFor(plan.Exe, environment,") &&
    runCs.Contains("MultiplayerLaunch.Fresh(connection)") &&
    runCs.IndexOf("multiplayer.RecordAsync", StringComparison.Ordinal) >
        runCs.IndexOf("if (started is not { } game) return false;", StringComparison.Ordinal) &&
    launchCs.Contains("multiplayer ? null : (retry, version) => RestartGameAsync(") &&
    launchCs.Contains("new GameExitActions(() => _settingsSession.Current.Launch.ExitAfterGame, ExitFromTray,") &&
    launchCs.Contains("BackupAfterGameAsync(cloud, retry, pairedScout)"),
    "multiplayer resolves after plugins, only records a started game and never captures or retries as single player");
string registration = File.ReadAllText(Path.Combine(repoRoot, "src", "Engine", "LauncherRepositoryRegistration.cs"));
string verifyCurrent = MethodBody(registration, "VerifyCurrentAsync(");
Assert(verifyCurrent.Contains("Same(current.Source, verified.Source)") &&
    verifyCurrent.Contains("? current : Commit(verified, resetShaders: false)"),
    "adopted and retired installs must recheck the source without resetting shaders during verification");
Console.WriteLine("LaunchProgressChecks: ALL PASSED");

sealed class StartupClock : TimeProvider
{
    internal long Now;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Now;
}
