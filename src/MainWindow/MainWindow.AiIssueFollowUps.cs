using LauncherVI.Ai;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// Checks only explicitly enabled Issue watches. A disabled watch remains a
    /// local read/unread record and never creates a network request or assistant turn.
    /// </summary>
    private async Task RefreshAiIssueFollowUpsAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await AiIssueFollowUpStore.CheckAsync(timeout.Token).ConfigureAwait(true);
            if (_closed) return;
            var pending = AiIssueFollowUpStore.List()
                .Where(watch => watch.Unread && watch.FollowUpEnabled)
                .OrderByDescending(watch => watch.LastCommentAt ?? watch.SubmittedAt)
                .FirstOrDefault();
            AiChatDrawer.SetFollowUpAttention(pending is not null, pending?.ConversationId);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            // A slow public endpoint must not delay the first frame.
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            Engine.LauncherLog.Write("ai-issue-followup", error.GetType().Name);
        }
    }
}
