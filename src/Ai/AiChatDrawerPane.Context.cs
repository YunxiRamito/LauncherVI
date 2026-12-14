using LauncherVI.Ai;
using System.Text.Json.Nodes;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    internal void BindLauncherContext(Func<AiLauncherContext?> capture) =>
        _orchestrator.CaptureLauncherContext = capture;

    internal void BindLiveState(Func<JsonObject?> read)
    {
        _orchestrator.ReadUiState = async token =>
        {
            var result = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
                try
                {
                    JsonObject? ui = read();
                    if (ui is not null && _settings.Mode == AiServiceMode.Official && _lastQuota is { HasQuotaDetails: true } q)
                    {
                        ui["officialUsage"] = new JsonObject
                        {
                            ["unlimited"] = q.IsUnlimited, ["fiveHourRemainingPercent"] = q.FiveHourPercent,
                            ["weeklyRemainingPercent"] = q.WeeklyPercent, ["fiveHourRecovery"] = q.FiveHourResetAt?.ToString("O"),
                            ["weeklyRecovery"] = q.WeeklyResetAt?.ToString("O"), ["unit"] = "tokens_not_messages",
                            ["contextWindow"] = Math.Min(q.ContextWindow ?? AiConversationLimits.OfficialTokens, AiConversationLimits.OfficialTokens),
                            ["lastPromptTokens"] = _promptTokens
                        };
                    }
                    result.TrySetResult(ui);
                }
                catch (Exception) { result.TrySetResult(null); }
            })) return null;
            try { return await result.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        };
    }
}
