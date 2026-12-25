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
    private bool _dataMigrationPendingRestart;
    private Button? _restartLauncherButton;

    private void AttachDataMigrationRestartIfPending(Panel actionStack)
    {
        if (!_dataMigrationPendingRestart) return;
        if (_restartLauncherButton is { Parent: Panel oldParent })
            oldParent.Children.Remove(_restartLauncherButton);
        string label = T("aiRestartNow", "立即重启启动器");
        var button = new Button
        {
            Content = new TextBlock { Text = label, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
            MinHeight = 30, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(10, 4, 10, 4),
            Background = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentBrush"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentTextBrush"],
            CornerRadius = ComposerBar.CornerRadius,
            BorderThickness = new Thickness(0)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "AiRestartLauncherButton");
        button.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "selected");
            RestartLauncherRequested?.Invoke(this, EventArgs.Empty);
        };
        _restartLauncherButton = button;
        actionStack.Children.Add(button);
        AnimateMessageEntry(button);
    }

    private Task<(bool Ok, string ResultJson, string Summary)> RequestDataMigrationAsync(JsonObject args, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            bool partialCopyPossible = false;
            void Fail(string error) => result.TrySetResult((false,
                JsonSerializer.Serialize(new { ok = false, error, page = "settings/directories", doNotRetry = true, partialCopyPossible }),
                error == "cancelled" ? T("cancel", "取消") : T("aiDataMoveStopped", "未完成数据目录切换")));
            if (_managedActionBusy || _fileApprovalDialog is not null || _issueDialogOpen || _deleteConversationDialog is not null ||
                XamlRoot is not { } root) { Fail("busy"); return; }
            if (!AiDataMigration.Parse(args, out bool rollback)) { Fail("invalid_arguments"); return; }
            string session = _orchestrator.SessionId;
            bool Active() => _turnCts?.Token == ct && !ct.IsCancellationRequested && session == _orchestrator.SessionId &&
                _turnDrawerGeneration == _animationGeneration && _isOpen && !_isClosing && IsLoaded && !NeedsAcknowledgement &&
                !ConversationScopeChanged(_settings) && AiManagedAction.Allowed(_settings) &&
                AiManagedAction.Allowed(LauncherAiSettingsStore.Load());
            bool Idle() => _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning != true &&
                LauncherRuntime.Jobs.Active().Count == 0 && !McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running;
            try
            {
                _managedActionBusy = true;
                if (!Active()) { Fail("cancelled"); return; }
                if (!Idle()) { Fail("busy"); return; }
                if (LauncherPaths.Origin == LauncherPaths.DataDirOrigin.Environment || !string.IsNullOrEmpty(LauncherPaths.DataDirWarning))
                { Fail("data_root_override"); return; }
                string source = LauncherPaths.DataDir;
                string? destination = null;
                if (!rollback)
                {
                    destination = LauncherPluginFileDialog.Show(App.MainWindowHandle(), PluginPathKind.Folder,
                        T("gameDirDataLabel", "启动器数据位置"), "", [], privateSelection: true);
                    if (string.IsNullOrWhiteSpace(destination) || !Active()) { Fail("cancelled"); return; }
                    var (_, payload, _) = await AiStorageTools.ExecuteAsync("preview_data_migration", new() { ["targetDir"] = destination }, ct);
                    var check = JsonNode.Parse(payload);
                    if (check?["suitableForReview"]?.GetValue<bool>() != true)
                    { Fail(check?["reasons"]?[0]?.ToString() ?? "cannot_verify_target"); return; }
                    LauncherPaths.EnsureDataOutsideInstallation(destination);
                }
                var plan = await Task.Run(() =>
                {
                    using var anchor = AiDataMigration.PinAnchor(LauncherPaths.DefaultDataDir, source);
                    return AiDataMigration.Prepare(source, destination, rollback, McpLauncherFilePolicy.Load(), ct);
                }, ct);
                if (!Active() || source != LauncherPaths.DataDir) { Fail("cancelled"); return; }
                string detail = T("aiFileSource", "来源") + "\n" + plan.Source.Path + "\n\n" +
                    T("aiFileDestination", "目标") + "\n" + plan.Target.Path + "\n\n" + (rollback
                    ? T("aiDataUndoDetail", "切回迁移时保留的原件。新位置的更改不会同步，两个目录都会保留。请手动重启启动器。")
                    : string.Format(T("aiDataMoveDetail", "共 {0} 个文件，预计复制 {1}，目标可用 {2}。\n保留原件。副本中的存档、仓库和 Mod 路径会随数据目录调整，外部路径不变。重启后生效，可请助手切回。两边的更改不会自动同步。"),
                        plan.Files, LauncherPaths.FormatBytes(plan.Bytes), LauncherPaths.FormatBytes(plan.Free)));
                var dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = rollback ? T("aiDataUndoTitle", "切回迁移前的数据目录？") : T("aiDataMoveTitle", "确认复制并切换启动器数据目录？"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                    },
                    PrimaryButtonText = rollback
                        ? T("aiDataUndoConfirm", "切回并重启")
                        : T("aiDataMoveConfirm", "迁移并重启"),
                    CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
                };
                _fileApprovalDialog = dialog;
                using var cancellation = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                if (!Active() || await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !Active())
                { Fail("cancelled"); return; }
                _fileApprovalDialog = null;
                using var lease = LauncherRuntime.PortOperation.TryEnter();
                if (lease is null || !Idle()) { Fail("busy"); return; }
                var settings = LauncherRuntime.Settings;
                bool Current() => !ct.IsCancellationRequested && session == _orchestrator.SessionId &&
                    _turnDrawerGeneration == _animationGeneration && _isOpen && !_isClosing &&
                    source == LauncherPaths.DataDir && LauncherRuntime.Settings == settings &&
                    LauncherRuntime.Jobs.Active().Count == 0;
                void Switch(string target)
                {
                    if (!Current() || !AiManagedAction.Allowed(LauncherAiSettingsStore.Load()) ||
                        McpToolHelpers.DetectRunningGameProcesses(settings).Running) throw new AiDataMigration.Refused("busy");
                    string[] forbidden = rollback ? [] : [settings.GameDir, settings.EffectivePortsDir, settings.ShaderRoot,
                        settings.Saves.Dir, settings.Saves.BackupDir, .. settings.Installed.Values.Select(v => v.PortDir)];
                    // Switch only after verification. The generic copyExisting mode permits overwrites.
                    using var anchor = AiDataMigration.PinAnchor(LauncherPaths.DefaultDataDir, source);
                    LauncherPaths.SetDataDir(target, copyExisting: false, forbiddenRoots: forbidden, deferUntilRestart: true);
                    using var verified = AiDataMigration.PinAnchor(LauncherPaths.DefaultDataDir, target);
                    if (!string.Equals(LauncherPaths.DataDir, source, StringComparison.OrdinalIgnoreCase))
                        throw new AiDataMigration.Refused("anchor_verification_failed");
                }
                await Task.Run(() =>
                {
                    using var anchor = AiDataMigration.PinAnchor(LauncherPaths.DefaultDataDir, source);
                    partialCopyPossible = !rollback;
                    AiDataMigration.Execute(plan, McpLauncherFilePolicy.Load(), Current, Switch, ct);
                }, ct);
                _dataMigrationPendingRestart = true;
                ShowErrorInfoBar("data_restart", T("aiDataSwitched", "请立即手动重启以切换数据目录。重启前的更改仍写入当前目录。"), null);
                result.TrySetResult((true, JsonSerializer.Serialize(new
                {
                    ok = true, status = rollback ? "rollback_on_restart" : "copied_switch_on_restart", files = plan.Files, bytes = plan.Bytes,
                    restartRequired = true, activeUntilRestart = "previous_data_directory", originalRetained = true, changesSyncedBack = false, rollbackAvailable = !rollback
                }), T("aiDataSwitched", "请立即手动重启以切换数据目录。重启前的更改仍写入当前目录。")));
            }
            catch (AiDataMigration.Refused error) { Fail(error.Reason); }
            catch (McpFileFault error) { Fail(error.Code); }
            catch (OperationCanceledException) { Fail("cancelled"); }
            catch (Exception) { Fail("migration_failed"); }
            finally
            {
                _fileApprovalDialog = null;
                _managedActionBusy = false;
            }
        })) result.TrySetResult((false, """{"ok":false,"error":"gui_unavailable"}""", "GUI unavailable"));
        return result.Task;
    }
}
