using System.Diagnostics;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private string GameText(string zh, string hant, string en, string ja) =>
        _text.Language switch { "zh-Hant" => hant, "en" => en, "ja" => ja, _ => zh };

    private async Task<LarpSafeMode.Choice> ChooseLarpModeAsync(Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || Root.XamlRoot is not { } root) return LarpSafeMode.Choice.Cancel;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = GameText(
            "Larp 检测到上次游戏未正常退出。安全模式会暂时关闭部分画面功能和模组，保留你的设置。也可以仅本次按原设置启动。",
            "Larp 偵測到上次遊戲未正常結束。安全模式會暫時關閉部分畫面功能和模組，保留你的設定。也可以僅本次依原設定啟動。",
            "The last Larp session ended unexpectedly. Safe mode temporarily disables some graphics features and mods, keeping your settings intact. You can also use your usual settings just this once.",
            "前回のゲームは正常に終了しませんでした。セーフモードでは設定を残したまま、一部の描画機能と Mod を一時的に無効にします。今回だけ通常の設定で起動することもできます。");
        var dialog = LauncherDialog.Create(root, theme,
            GameText("选择启动模式", "選擇啟動模式", "Choose how to start", "起動モードを選択"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: GameText("安全模式（推荐）", "安全模式（建議）", "Safe mode", "セーフモード"),
            secondaryButtonText: GameText("仅本次正常启动", "僅本次正常啟動", "Normal once", "今回のみ通常起動"),
            closeButtonText: _text.Get("cancel"), useNativeTitle: true);
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "launch", current, token);
        token.ThrowIfCancellationRequested();
        if (_closed) return LarpSafeMode.Choice.Cancel;
        return result switch
        {
            ContentDialogResult.Primary => LarpSafeMode.Choice.Safe,
            ContentDialogResult.Secondary => LarpSafeMode.Choice.NormalOnce,
            _ => LarpSafeMode.Choice.Cancel,
        };
    }

    private void ConfirmGameSafeMode(GameSettingsSession.Run run)
    {
        if (_closed || !run.ConfirmSafeMode()) return;
        ShowLauncherNotice("game.safeMode",
            GameText("游戏已进入安全模式", "遊戲已進入安全模式", "Game started in safe mode", "セーフモードで起動しました"),
            GameText("Larp 已暂时关闭部分画面功能和模组。原有设置已保留。",
                "Larp 已暫時關閉部分畫面功能和模組。原有設定已保留。",
                "Larp temporarily disabled some graphics features and mods. Your settings are unchanged.",
                "Larp は一部の描画機能と Mod を一時的に無効にしました。元の設定は保持されます。"));
    }

    // Bind the second click to the exact Process instance, never a name or previously seen PID.
    private bool CancellingDeployment => Sessions.CancellingDeployment(_launchInFlight);
    private bool LoadingInteractionBlocked => _themePreviewCancellation != null || _returningFromLaunchLoading;
    private LaunchSessions.StopPlan? CurrentStopPlan() => Sessions.PlanStop(_closed || _exitRequested || LoadingInteractionBlocked,
        _launchInFlight, _inlineLaunchLoading || _launchLoadingScreenOpen, _preparation.Generation,
        LauncherProcess.IsRunningNoPump, Environment.TickCount64);
    private string WaitingForGameExit => GameText("等待退出", "等待結束", "Closing…", "終了待ち");
    private string GameStopLabel => CurrentStopPlan()?.Action switch
        {
            null => GameText("取消启动", "取消啟動", "Cancel launch", "起動を中止"),
            GameSettingsSession.StopAction.Close when Sessions.Active is { PreparationClose: not null, Settings.Repo: "TrustNo1/Darner" } =>
                GameText("取消预编译", "取消預編譯", "Cancel precompilation", "プリコンパイルを中止"),
            GameSettingsSession.StopAction.Close when Sessions.Active?.PreparationClose is not null =>
                GameText("取消转换", "取消轉換", "Cancel conversion", "変換を中止"),
            GameSettingsSession.StopAction.Wait => WaitingForGameExit,
            GameSettingsSession.StopAction.Force => _text.Get("launchForceStop"),
            _ => GameText("停止游戏", "停止遊戲", "Stop game", "ゲームを終了"),
        };

    private void UpdateGameStopLabel()
    {
        string label = GameStopLabel;
        ForceStopLabel.Text = label;
        AutomationProperties.SetName(ForceStopButton, label);
        ToolTipService.SetToolTip(ForceStopButton, label);
    }

    private async Task RequestGameCloseAsync(Process process)
    {
        var token = _modules.GameLaunch.Token;
        bool preparing = Sessions.Active?.PreparationClose is not null;
        bool sent = await Sessions.RequestCloseAsync(process, token);
        if (_closed || token.IsCancellationRequested || process != _gameProcess || !LauncherProcess.IsRunningNoPump(process)) return;
        UpdateForceStopButton();
        if (preparing)
        {
            if (sent && await Sessions.WaitForGraceAsync(process, token) && !_closed)
                UpdateForceStopButton();
            return;
        }
        string title = sent
            ? GameText("已请求游戏退出", "已要求遊戲結束", "Asked the game to close", "ゲームに終了を要求しました")
            : GameText("游戏暂时无法正常关闭", "遊戲暫時無法正常關閉", "Unable to request a normal exit", "現在、通常終了できません");
        string detail = GameText("若游戏仍在运行，再次点击可强行停止。未保存的进度可能丢失。",
            "若遊戲仍在執行，再次點擊可強制停止。未儲存的進度可能遺失。",
            "If the game stays open, press again to force stop it. Unsaved progress may be lost.",
            "ゲームが終了しない場合は、もう一度押すと強制終了します。未保存の進行状況は失われることがあります。");
        SetLaunchHint(title);
        ShowLauncherNotice("game.closeRequested", title, detail);
        if (sent && await Sessions.WaitForGraceAsync(process, token) && !_closed)
            UpdateForceStopButton();
    }

    private Task WatchInterruptedGameAsync(LaunchSessions.Attempt attempt) =>
        WatchGameExitAsync(attempt, null, attempt.Settings.Repo);

    private void EnsureStartupWatcher(LaunchSessions.Attempt? attempt) =>
        _ = _modules.GameLaunch.CompleteAsync("game.interrupted", () =>
            GameRunSampling.EnsureWatcherAsync(_modules.GameLaunch, attempt, WatchInterruptedGameAsync));

    private void ReleaseGameProcess(LaunchSessions.Attempt attempt, int? code, double? seconds = null) =>
        GameRelease.Complete(attempt, code, seconds, _modules.GameLaunch, _deferredExit, () => _closed,
            () => _exitRequested, () => ScheduleAutoPruneShaders("game-exit"),
            () => ScheduleAutoCleanCrashDumps("game-exit"), ExitFromTray, UpdateLaunchAvailability, UpdateForceStopButton);
}
