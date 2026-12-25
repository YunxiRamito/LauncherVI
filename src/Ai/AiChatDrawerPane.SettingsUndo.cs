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

    private void AttachLocalUndoIfAvailable(Panel actionStack)
    {
        if (_localUndoButton is { Parent: Panel oldParent })
            oldParent.Children.Remove(_localUndoButton);
        _localUndoButton = null;
        if (!_orchestrator.SettingsUndo.Available(_orchestrator.SessionId))
            return;
        string label = T("aiUndoSettingsButton", "撤销上次设置修改");
        var button = new Button
        {
            Content = new TextBlock { Text = label, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
            MinHeight = 30, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(9, 4, 9, 4),
            Background = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentSoftBrush"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiOnAccentSoftBrush"],
            CornerRadius = ComposerBar.CornerRadius,
            IsEnabled = !_isStreaming
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "AiLocalUndoSettingsButton");
        button.Click += async (_, _) => await TriggerLocalSettingsUndoAsync();
        _localUndoButton = button;
        actionStack.Children.Add(button);
        AnimateMessageEntry(button);
    }

    private void UpdateLocalUndoButtonState()
    {
        if (_localUndoButton is null) return;
        bool available = _orchestrator.SettingsUndo.Available(_orchestrator.SessionId);
        if (!available)
        {
            if (_localUndoButton.Parent is Panel parent) parent.Children.Remove(_localUndoButton);
            _localUndoButton = null;
            return;
        }
        _localUndoButton.IsEnabled = !_isStreaming && !_managedActionBusy;
    }

    private async Task TriggerLocalSettingsUndoAsync()
    {
        if (_isStreaming || _isResettingConversation || _managedActionBusy ||
            _fileApprovalDialog is not null || _issueDialogOpen || _deleteConversationDialog is not null)
            return;
        if (_orchestrator.SettingsUndo.CurrentPlan(_orchestrator.SessionId) is not { } plan)
        {
            UpdateLocalUndoButtonState();
            return;
        }
        SoundRequested?.Invoke(this, "selected");
        _managedActionBusy = true;
        UpdateLocalUndoButtonState();
        string status;
        try
        {
            status = await ShowSettingsUndoAsync(plan, CancellationToken.None, localTrigger: true);
        }
        catch (OperationCanceledException) { status = "cancelled"; }
        catch (Exception) { status = "restore_failed"; }
        finally
        {
            _fileApprovalDialog = null;
            _managedActionBusy = false;
        }
        if (status is "completed" or "target_changed")
            _orchestrator.SettingsUndo.ClearIfCurrent(plan);
        UpdateLocalUndoButtonState();
        if (status == "cancelled") return;
        string notice = status switch
        {
            "completed" => T("aiUndoSettingsDone", "已备份当前设置并撤销上次修改。"),
            "game_running" => T("aiUndoSettingsGameRunning", "请先关闭正在运行的游戏，再撤销设置修改。"),
            "target_changed" => T("aiUndoSettingsChanged", "相关设置已被手动更改，已取消撤销。"),
            _ => T("aiUndoSettingsFailed", "未能确认撤销结果，请检查设置页。")
        };
        ShowErrorInfoBar("undo_info", notice, null);
    }

    private async Task<string> ShowSettingsUndoAsync(AiSettingsUndo.Plan plan, CancellationToken ct, bool localTrigger = false)
    {
        int generation = _conversationGeneration;
        bool Active()
        {
            var persisted = LauncherAiSettingsStore.Load();
            bool baseOk = !ct.IsCancellationRequested && _orchestrator.SessionId == plan.Session &&
                generation == _conversationGeneration && _orchestrator.SettingsUndo.IsCurrent(plan) &&
                IsLoaded && _isOpen && !_isClosing && !ConversationScopeChanged(_settings) && !ConversationScopeChanged(persisted);
            if (localTrigger)
                return baseOk && !_isStreaming && !_isResettingConversation;
            return baseOk && _turnCts?.Token == ct && !NeedsAcknowledgement && _turnDrawerGeneration == _animationGeneration &&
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
            Content = new ScrollViewer
            {
                MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            },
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
