using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private static JsonObject ReadUndoSettings(bool appearance, bool backup)
    {
        if (appearance && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR")))
            throw new InvalidDataException();
        string file = appearance ? "appearance.json" : "settings.json";
        return ReadManagedJson(backup ? LauncherSettingsPaths.Backup(file) : LauncherSettingsPaths.Current(file), !appearance);
    }

    private Task<string> ConfirmSettingsUndoAsync(AiSettingsUndo.Plan plan, CancellationToken ct)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_managedActionBusy || _fileApprovalDialog is not null || _issueDialogOpen || _deleteConversationDialog is not null)
            {
                result.TrySetResult("busy");
                return;
            }
            try
            {
                _managedActionBusy = true;
                result.TrySetResult(await ShowSettingsUndoAsync(plan, ct));
            }
            catch (OperationCanceledException) { result.TrySetResult("cancelled"); }
            catch (Exception) { result.TrySetResult("restore_failed"); }
            finally
            {
                _fileApprovalDialog = null;
                _managedActionBusy = false;
            }
        })) result.TrySetResult("gui_unavailable");
        return result.Task;
    }

    private async Task<string> ShowSettingsUndoAsync(AiSettingsUndo.Plan plan, CancellationToken ct)
    {
        int generation = _conversationGeneration;
        bool Active()
        {
            var persisted = LauncherAiSettingsStore.Load();
            return _turnCts?.Token == ct && !ct.IsCancellationRequested && _orchestrator.SessionId == plan.Session &&
                generation == _conversationGeneration && _orchestrator.SettingsUndo.IsCurrent(plan) &&
                IsLoaded && _isOpen && !_isClosing && !NeedsAcknowledgement && _turnDrawerGeneration == _animationGeneration &&
                !ConversationScopeChanged(_settings) && !ConversationScopeChanged(persisted) &&
                (persisted.Mode != AiServiceMode.Official || _officialConversationUid is > 0 && LauncherAuth.IsSignedIn) &&
                AiManagedAction.Allowed(_settings) && AiManagedAction.Allowed(persisted);
        }
        bool Running() => _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning == true ||
            McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running;
        if (!Active() || XamlRoot is not { } root) return "cancelled";
        if (Running()) return "game_running";
        if (!plan.Matches(ReadUndoSettings(plan.Appearance, false))) return "target_changed";
        string scope = plan.Appearance ? "" : (plan.PerRepo ? plan.Repo : T("aiUndoSettingsGlobal", "全局画面参数")) + "\n";
        string detail = T("aiUndoSettingsNote", "仅恢复以下选项。撤销前会备份当前设置。如果选项已变化，操作将取消。") +
            "\n\n" + scope + string.Join("\n", plan.Previous.Select(field =>
                $"• {T(AiSettingsBackup.Label(field.Key), field.Key)}   {plan.Applied[field.Key]} → {field.Value}"));
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("aiUndoSettingsTitle", "撤销本次对话中鲸鲸上次的设置修改？"),
            Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = T("aiUndoSettingsApply", "备份并撤销"),
            CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
        };
        _fileApprovalDialog = dialog;
        using (ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide())))
            if (!Active() || await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !Active()) return "cancelled";
        if (Running()) return "game_running";
        bool Commit() => ReplaceUndoSettings(plan, Active);
        bool saved = plan.Appearance ? Commit() : LauncherSettingsStore.TryReplaceSettings(Commit);
        if (!saved) return "target_changed";
        return AiSettingsUndo.Fingerprint(ReadUndoSettings(plan.Appearance, false)) == plan.Original &&
            plan.Matches(ReadUndoSettings(plan.Appearance, true)) ? "completed" : "restore_failed";
    }

    private static bool ReplaceUndoSettings(AiSettingsUndo.Plan plan, Func<bool> active)
    {
        if (plan.Restore(ReadUndoSettings(plan.Appearance, false)) is not { } restored) return false;
        string file = plan.Appearance ? "appearance.json" : "settings.json";
        string target = LauncherSettingsPaths.Current(file);
        string backup = LauncherSettingsPaths.Backup(file);
        string temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        bool created = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(output, restored, new JsonSerializerOptions { WriteIndented = true });
                if (output.Length > (plan.Appearance ? 4096 : 4 * 1024 * 1024)) return false;
                output.Flush(flushToDisk: true);
            }
            // Backup and replacement are one operation. Never overwrite directly if either fails.
            if (AiSettingsUndo.Fingerprint(ReadUndoSettings(plan.Appearance, true)) != plan.Original ||
                !plan.Appearance && (JsonSerializer.SerializeToNode(LauncherRuntime.Settings,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { MaxDepth = 32 }) is not JsonObject current ||
                    !plan.Matches(current)) ||
                !active() || !plan.Matches(ReadUndoSettings(plan.Appearance, false))) return false;
            File.Replace(temporary, target, backup);
            created = false;
            return true;
        }
        finally { if (created) File.Delete(temporary); }
    }
}
