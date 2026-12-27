using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private AiTurnRecovery? _lastOperation;
    private (string OperationId, int AttemptIndex, Task<bool> Receipt)? _completionReceipt;
    private bool _stopRequested;
    private bool _recoverySaveFailed;
    private AiRecoveryStore RecoveryStore => new(Path.Combine(LauncherPaths.DataDir, "ai-conversations"), _activeConversationScope);

    private async Task ConfirmFeedbackAsync(AiTurnRecovery updated)
    {
        var prior = _completionReceipt is { } pending && pending.OperationId == updated.OperationId &&
            pending.AttemptIndex == updated.AttemptIndex ? pending.Receipt : null;
        long revision = _turnRevision;
        if (!await AiProtocolClient.ReportTurnAsync(updated, "feedback", afterCompletion: prior) ||
            revision != _turnRevision || !ReferenceEquals(updated, _lastOperation) ||
            updated.Scope != _activeConversationScope || updated.ConversationId != _activeLocalConversationId ||
            ConversationScopeChanged(_settings)) return;
        _lastOperation = updated with { RetestAcknowledged = true };
        _recoverySaveFailed = !RecoveryStore.Save(_lastOperation);
        if (IsLoaded && !_isClosing) UpdateTurnActions();
    }

    private void UpdateTurnActions()
    {
        TurnActions.Children.Clear();
        TurnActions.Visibility = Visibility.Collapsed;
        if (_settings.Mode != AiServiceMode.Official || NeedsAcknowledgement || _isStreaming ||
            _lastOperation is not { } row || row.Scope != _activeConversationScope ||
            row.ConversationId != _activeLocalConversationId || ConversationScopeChanged(_settings)) return;
        var actions = new Grid { ColumnSpacing = 5 };
        bool canPost = !OfficialPaused && !LauncherOnlineStatus.ManualOffline && LauncherAuth.IsSignedIn;
        void Label(string text)
        {
            TurnActions.Children.Add(new TextBlock
            {
                Text = text, FontSize = 12, Foreground = (Brush)Resources["AiMutedBrush"], TextWrapping = TextWrapping.Wrap
            });
        }
        void ActionButton(string label, string id, bool enabled, Action act, bool selected = false)
        {
            var button = new Button
            {
                Style = (Style)Resources["AiQuickChipStyle"], Padding = new Thickness(5, 6, 5, 6),
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = enabled
            };
            if (selected)
            {
                button.Background = (Brush)Resources["AiAccentSoftBrush"];
                button.Foreground = (Brush)Resources["AiOnAccentSoftBrush"];
            }
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, id);
            button.Click += (_, _) =>
            {
                if (ReferenceEquals(row, _lastOperation) && !_isStreaming && !_isResettingConversation &&
                    !ConversationScopeChanged(_settings) && _isOpen && !_isClosing) act();
            };
            Grid.SetColumn(button, actions.ColumnDefinitions.Count);
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.Children.Add(button);
        }

        // A diagnostic has no persisted transcript. Show a short, scrubbed reminder
        // alongside the restored controls so the player knows which step it refers to.
        if (MessagesPanel.Children.Count == 0)
        {
            string reminder = row.Answer ?? row.Question;
            if (row.Answer is null && row.Diagnostic)
                reminder = string.Join(" · ", row.Question.Split('\n')
                    .Where(line => line.StartsWith("- 错误标题：", StringComparison.Ordinal) ||
                        line.StartsWith("- 退出码：", StringComparison.Ordinal)).Select(line => line[2..].Trim()));
            if (!string.IsNullOrWhiteSpace(reminder)) Label(AiTurnRecovery.Clean(reminder, 180));
        }
        if (row.Pending)
        {
            if (row.Unconfirmed is not null)
                Label(T("aiTurnUnknown", "上一步操作的结果未知。请先核对实际状态，启动器不会重复执行。"));
            else if (row.CanResume)
            {
                Label(T("aiTurnInterrupted", "已保留检查摘要。继续时只生成结论，不会重新执行工具。"));
                ActionButton(T("aiTurnContinue", "继续生成结论"), "AiResumeConclusion",
                    canPost && AiOfficialAccessPolicy.CanSendOfficialRequest(LauncherAuth.IsSignedIn, _lastQuota),
                    () => _ = SendCurrentInputAsync(resume: row));
            }
            else return;
            ActionButton(T("aiTurnDismiss", "放弃续答"), "AiDismissConclusion", true, () =>
            {
                if (!RecoveryStore.Delete(row.ConversationId))
                {
                    string error = T("aiTurnDismissFailed", "无法删除本机的续答记录，请重试。");
                    LiveAnnouncementText.Text = error;
                    if (!TurnActions.Children.OfType<TextBlock>().Any(label => label.Text == error)) Label(error);
                    return;
                }
                _lastOperation = null;
                _ = AiProtocolClient.ReportTurnAsync(row, "cancelled");
                UpdateTurnActions();
            });
        }
        else
        {
            Label(row.Retest is null ? T("aiTurnRetest", "试过这一步后，问题解决了吗？")
                : row.RetestAcknowledged ? T("aiTurnRecorded", "已记录本轮复测结果。你可以继续补充。")
                : T("aiTurnUnconfirmed", "已选择复测结果，服务器尚未确认。你可以继续补充。"));
            void Feedback(string result, string text)
            {
                ActionButton(text, "AiRetest_" + result, canPost && row.Retest is null, () =>
                {
                    if (row.Retest is not null || OfficialPaused || !LauncherAuth.IsSignedIn) return;
                    var updated = row with { Retest = result, Updated = DateTimeOffset.UtcNow };
                    _lastOperation = updated;
                    _recoverySaveFailed = !RecoveryStore.Save(updated);
                    _ = ConfirmFeedbackAsync(updated);
                    UpdateTurnActions();
                    DeferFocus(InputBox.IsEnabled ? InputBox : OpenSettingsButton);
                }, row.Retest == result);
            }
            Feedback("resolved", T("aiTurnResolved", "解决了"));
            Feedback("unresolved", T("aiTurnUnresolved", "还是不行"));
            Feedback("new_issue", T("aiTurnNewIssue", "出现了新问题"));
        }
        if (_recoverySaveFailed) Label(T("aiTurnSaveFailed", "无法保存到本机，关闭后可能无法恢复。"));
        TurnActions.Children.Add(actions);
        TurnActions.Visibility = Visibility.Visible;
        AnimateMessageEntry(actions);
    }
}
