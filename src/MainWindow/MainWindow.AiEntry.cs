using LauncherVI.Ai;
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
        AiChatDrawer.RestartLauncherRequested += (_, _) =>
            _ = _modules.AI.RunAsync("ai.migration.restart", RestartLauncherForDataMigrationAsync);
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

    private readonly MigrationRestart _migrationRestart = new();

    private async Task RestartLauncherForDataMigrationAsync()
    {
        var result = await _migrationRestart.RunAsync(
            () => AnyGameRunning || _jobs.Active().Count > 0 ||
                HasPendingTasks || _taskExitPromptOpen || _closePromptOpen || _updateHandoffInProgress,
            () => _closed || _exitRequested, _modules.AI.Token);
        if (_closed || _exitRequested || result == MigrationRestart.Result.Ignored) return;
        if (result == MigrationRestart.Result.Ready)
        {
            ExitFromTray();
            return;
        }
        ShowLauncherNotice("data.restart", AiEntryText("aiDataRestartTitle", "需要重启启动器"),
            result == MigrationRestart.Result.Busy
                ? AiEntryText("aiRestartBlockedBusy", "当前有游戏运行或后台任务进行中，请完成后手动重启启动器。")
                : AiEntryText("aiRestartFailed", "无法自动重启，请手动重启启动器。"));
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
