using LauncherVI.Ai;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private ContentDialog? _fileApprovalDialog;

    private void CancelPendingFileApproval() => _fileApprovalDialog?.Hide();

    private ValueTask<McpFileApprovalDecision> RequestFileApprovalAsync(McpFileApprovalRequest request, CancellationToken cancellation)
    {
        var result = new TaskCompletionSource<McpFileApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            ContentDialog? dialog = null;
            int generation = _conversationGeneration;
            bool Active()
            {
                if (_turnCts?.Token != cancellation || cancellation.IsCancellationRequested || !IsLoaded ||
                    generation != _conversationGeneration || _turnDrawerGeneration != _animationGeneration ||
                    !_isOpen || _isClosing || NeedsAcknowledgement || _isResettingConversation ||
                    !_settings.AllowLauncherTools || ConversationScopeChanged(_settings)) return false;
                var live = LauncherAiSettingsStore.Load();
                return live.AllowLauncherTools && live.FileAccessMode == _settings.FileAccessMode &&
                    !ConversationScopeChanged(live);
            }

            try
            {
                if (!Active() || _importing || _managedActionBusy || _visibleAiDialog is not null ||
                    _fileApprovalDialog is not null || XamlRoot is not { } root) return;
                dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = request.Kind == McpFileApprovalKind.Destructive
                        ? T("aiFileDestructive", "确认删除或覆盖") : T("aiFileApprove", "允许访问外部目录？"),
                    Content = BuildFileApprovalContent(request),
                    PrimaryButtonText = T("aiFileOnce", "仅允许本次"),
                    CloseButtonText = T("aiFileDeny", "拒绝"),
                    DefaultButton = ContentDialogButton.Close
                };
                if (request.CanAllowForSession)
                    dialog.SecondaryButtonText = T("aiFileSession", "本会话允许");
                using var cancelDialog = cancellation.Register(() => DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_fileApprovalDialog, dialog)) dialog.Hide();
                }));
                if (!Active()) return;
                _fileApprovalDialog = dialog;
                var choice = await ShowAiDialogAsync(dialog);
                if (Active()) result.TrySetResult(choice switch
                {
                    ContentDialogResult.Primary => McpFileApprovalDecision.AllowOnce,
                    ContentDialogResult.Secondary when request.CanAllowForSession => McpFileApprovalDecision.AllowForSession,
                    _ => McpFileApprovalDecision.Deny
                });
            }
            catch (Exception) { /* No usable confirmation means no access. */ }
            finally
            {
                if (ReferenceEquals(_fileApprovalDialog, dialog)) _fileApprovalDialog = null;
                result.TrySetResult(McpFileApprovalDecision.Deny);
            }
        }))
            return ValueTask.FromResult(McpFileApprovalDecision.Deny);
        return new ValueTask<McpFileApprovalDecision>(result.Task.WaitAsync(cancellation));
    }

    private ScrollViewer BuildFileApprovalContent(McpFileApprovalRequest request)
    {
        var prompt = new StackPanel { Spacing = 8 };
        string action = request.DestructiveAction == McpFileDestructiveAction.Overwrite
            ? T("aiFileOpOverwrite", "覆盖文件")
            : request.Operation switch
            {
                McpFileOperation.List => T("aiFileOpList", "列出目录"),
                McpFileOperation.Read => T("aiFileOpRead", "读取文件"),
                McpFileOperation.Write => T("aiFileOpWrite", "写入文件"),
                McpFileOperation.CreateDirectory => T("aiFileOpMkdir", "创建目录"),
                McpFileOperation.Copy => T("aiFileOpCopy", "复制文件"),
                McpFileOperation.Move => T("aiFileOpMove", "移动文件"),
                _ => T("aiFileOpDelete", "删除文件")
            };
        prompt.Children.Add(new TextBlock { Text = action, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        foreach (var target in request.Targets)
        {
            string role = target.Role switch
            {
                McpFileTargetRole.Source => T("aiFileSource", "来源"),
                McpFileTargetRole.Destination => T("aiFileDestination", "目标"),
                _ => T("aiFilePath", "路径")
            };
            prompt.Children.Add(new TextBlock { Text = role + " · " + target.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }
        if (request.CanAllowForSession)
        {
            prompt.Children.Add(new TextBlock { Text = T("aiFileScope", "会话授权仅适用于以下目录及本次操作类型"), TextWrapping = TextWrapping.Wrap });
            foreach (var scope in request.RequestedScopes.Select(s => s.ScopeDirectory).Distinct(StringComparer.OrdinalIgnoreCase))
                prompt.Children.Add(new TextBlock { Text = scope, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }
        if (_settings.Mode == LauncherVI.Ai.AiServiceMode.Official && request.Operation is McpFileOperation.List or McpFileOperation.Read)
            prompt.Children.Add(new TextBlock { Text = T("aiFileOfficialRead", "读取结果可能作为本次对话的一部分发送给官方 AI。"), TextWrapping = TextWrapping.Wrap });
        return new ScrollViewer { MaxHeight = 300, Content = prompt, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
