using LauncherVI.Ai;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private Task<string?> PickSaveFolderAsync(CancellationToken ct)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_managedActionBusy || _fileApprovalDialog is not null || _deleteConversationDialog is not null || _issueDialogOpen)
            {
                result.TrySetResult(null);
                return;
            }

            int generation = _conversationGeneration;
            bool Active() => generation == _conversationGeneration && _turnCts?.Token == ct &&
                !ct.IsCancellationRequested && IsLoaded && _isOpen && !_isClosing && !NeedsAcknowledgement &&
                _turnDrawerGeneration == _animationGeneration && !ConversationScopeChanged(_settings) &&
                _settings.AllowLauncherTools && LauncherAiSettingsStore.Load().AllowLauncherTools;
            try
            {
                _managedActionBusy = true;
                if (!Active()) return;
                string? selected = LauncherPluginFileDialog.Show(App.MainWindowHandle(), PluginPathKind.Folder,
                    T("savesFolderAction", "从文件夹导入"), "", [], privateSelection: true);
                if (Active()) result.TrySetResult(selected);
            }
            catch (Exception) { result.TrySetResult(null); }
            finally
            {
                _managedActionBusy = false;
                result.TrySetResult(null);
            }
        })) result.TrySetResult(null);
        return result.Task;
    }
}
