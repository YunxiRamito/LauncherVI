using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _aiEntryHooksWired;

    private void EnsureAiEntryHooks()
    {
        if (_aiEntryHooksWired) return;
        _aiEntryHooksWired = true;
        AiTitleButton.RegisterPropertyChangedCallback(Control.ForegroundProperty, (_, _) =>
        {
            if (!_closed && AiTitleButton.IsLoaded) UpdateAiEntrySweep();
        });
        AiChatDrawer.OpenConnectionSettingsRequested += (_, _) =>
            OpenSettingsCategory(PreferencesPane.SelectConnectionCategory, AiTitleButton, initialCategory: "connection");
        AiChatDrawer.RestartLauncherRequested += (_, _) => RestartLauncherForDataMigration();
        AiChatDrawer.FollowUpAttentionChanged += (_, _) => UpdateAiEntrySweep();
        if (PreferencesPane.FindName("AiIntegrationControl") is AiIntegrationPane aiPane)
            aiPane.OpenConnectionSettingsRequested += (_, _) => PreferencesPane.SelectConnectionCategory();
        if (PreferencesPane.FindName("WorkshopControl") is WorkshopPane workshopPane)
            workshopPane.OpenAccountSettingsRequested += (_, _) => PreferencesPane.SelectAccountCategory();
    }

    private string AiEntryText(string key, string fallback)
    {
        string value = _text.Get(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private void RestartLauncherForDataMigration()
    {
        if (_closed) return;
        if (LauncherProcess.IsRunningNoPump(_gameProcess) || LauncherRuntime.Jobs.Active().Count > 0 ||
            HasPendingTasks || _taskExitPromptOpen || _closePromptOpen)
        {
            ShowLauncherNotice("data.restart",
                AiEntryText("aiDataRestartTitle", "需要重启启动器"),
                AiEntryText("aiRestartBlockedBusy", "当前有游戏运行或后台任务进行中，请完成后手动重启启动器。"));
            return;
        }
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            ExitFromTray();
            return;
        }
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.Environment["LAUNCHER_VI_RELAUNCH_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            psi.Environment["LAUNCHER_VI_RELAUNCH_EXE"] = exePath;
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("$owner = Get-Process -Id ([int]$env:LAUNCHER_VI_RELAUNCH_PID) -ErrorAction SilentlyContinue; " +
                "if (!$owner -or $owner.WaitForExit(10000)) { Start-Process -FilePath $env:LAUNCHER_VI_RELAUNCH_EXE }");
            Process.Start(psi);
        }
        catch (Exception error)
        {
            LauncherLog.Write("ai", $"Failed to schedule launcher relaunch: {error.GetType().Name}");
        }
        ExitFromTray();
    }

    private void UpdateAiEntrySweep()
    {
        EnsureAiEntryHooks();
        bool busy = AiChatDrawer.IsBusy;
        bool animate = !_reduceMotion && !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        var ink = (SolidColorBrush)Root.Resources["BadgeLabelBrush"];
        string status = busy
            ? _text.Get("aiWorking")
            : AiChatDrawer.HasPendingFollowUp ? _text.Get("aiFollowUpReady") : string.Empty;
        AutomationProperties.SetItemStatus(AiTitleButton, status);
        ToolTipService.SetToolTip(AiTitleButton, (_text.Get("aiAssistantButton") + " " + status).TrimEnd());
        TitleStar.ShowState(AiTitleButton.Foreground as SolidColorBrush ?? ink, busy, animate && !_closed && AiTitleButton.Visibility == Visibility.Visible,
            AiChatDrawer.LastReplySucceeded);
        TitleStar.SetAttention(AiChatDrawer.HasPendingFollowUp,
            animate && !_closed && AiTitleButton.Visibility == Visibility.Visible && !busy);
    }
}
