using System.ComponentModel;
using System.Diagnostics;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private string GameText(string zh, string hant, string en, string ja) =>
        _text.Language switch { "zh-Hant" => hant, "en" => en, "ja" => ja, _ => zh };

    private async Task<LarpSafeMode.Choice> ChooseLarpModeAsync(LaunchPlan plan, CancellationToken token)
    {
        if (!await Task.Run(() => LarpSafeMode.HasMatchingMarker(plan), token))
            return LarpSafeMode.Choice.Automatic;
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
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (token.IsCancellationRequested || _closed) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "launch");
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
    private readonly GameSettingsSession.StopRequests _closeRequests = new();
    private bool CancellingDeployment => _launchInFlight && ReferenceEquals(_gameProcess, _watchedGameProcess);
    private string WaitingForGameExit => GameText("等待退出", "等待結束", "Closing…", "終了待ち");
    private string GameStopLabel => CancellingDeployment || _gameProcess is not { } process || !LauncherProcess.IsRunningNoPump(process)
        ? GameText("取消启动", "取消啟動", "Cancel launch", "起動を中止")
        : _closeRequests.ActionFor(process, Environment.TickCount64) switch
        {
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

    private static bool TryRequestGameClose(Process process)
    {
        try
        {
            process.Refresh();
            return LauncherProcess.IsRunningNoPump(process) && process.CloseMainWindow();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private void RequestGameClose(Process process)
    {
        bool sent = TryRequestGameClose(process);
        if (!ReferenceEquals(process, _gameProcess) || !LauncherProcess.IsRunningNoPump(process)) return;
        _closeRequests.Record(process, sent, Environment.TickCount64);
        UpdateForceStopButton();
        if (sent) _ = RefreshStopAfterGraceAsync(process);
        string title = sent
            ? GameText("已请求游戏退出", "已要求遊戲結束", "Asked the game to close", "ゲームに終了を要求しました")
            : GameText("游戏暂时无法正常关闭", "遊戲暫時無法正常關閉", "Unable to request a normal exit", "現在、通常終了できません");
        string detail = GameText("若游戏仍在运行，再次点击可强行停止。未保存的进度可能丢失。",
            "若遊戲仍在執行，再次點擊可強制停止。未儲存的進度可能遺失。",
            "If the game stays open, press again to force stop it. Unsaved progress may be lost.",
            "ゲームが終了しない場合は、もう一度押すと強制終了します。未保存の進行状況は失われることがあります。");
        SetLaunchHint(title);
        ShowLauncherNotice("game.closeRequested", title, detail);
    }

    private async Task RefreshStopAfterGraceAsync(Process process)
    {
        await Task.Delay(GameSettingsSession.CloseGraceMs);
        if (!_closed && ReferenceEquals(_gameProcess, process) && LauncherProcess.IsRunningNoPump(process))
            UpdateForceStopButton();
    }

    // If a launch is cancelled or fails after Process.Start, the usual watcher below the
    // splash may never be installed. Keep the same owner until the process really exits.
    private void EnsureStartupWatcher(Process? process, string repo, LaunchSessionInfo? session)
    {
        // A failed Process.Start has no watcher. A preparation-only wrapper
        // still needs reaping, but never became a running game for plugins.
        if (process is null || session is { ProcessId: 0 })
            EndPluginSession(session);
        if (process is null || !ReferenceEquals(process, _gameProcess) || ReferenceEquals(process, _watchedGameProcess))
            return;
        _watchedGameProcess = process;
        _ = WatchGameExitAsync(process, session, null, repo);
    }

    private void ReleaseGameProcess(Process process)
    {
        _closeRequests.Clear(process);
        GameSettingsSession.Ended(process);
        if (ReferenceEquals(_watchedGameProcess, process))
            _watchedGameProcess = null;
        if (ReferenceEquals(_gameProcess, process))
            _gameProcess = _watchedGameProcess = GameSettingsSession.ActiveProcess;
        process.Dispose();
        if (!_closed) UpdateForceStopButton();
    }
}
