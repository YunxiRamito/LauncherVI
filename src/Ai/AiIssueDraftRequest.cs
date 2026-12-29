namespace LauncherVI.Ai;

// A draft is a single, stateless text request. It must never run the normal chat tool loop.
internal static class AiIssueDraftRequest
{
    internal static async Task<IReadOnlyList<AiIssueDraft>> GenerateAsync(
        LauncherAiSettings settings, string userText, string answer, string version, string language,
        Action<AiQuotaStatus> quota, Action<AiModerationEvent> moderation, CancellationToken ct,
        string evidence = "", AiIssueDraft.IssueQuote? quote = null)
    {
        ct.ThrowIfCancellationRequested();
        bool official = settings.Mode == AiServiceMode.Official;
        string key = official ? "" : settings.GetDecryptedApiKey();
        string context = AiIssueDraft.Context(userText, answer, key, evidence, quote);
        if (context.Length == 0) return [];
        string instructions = AiIssueDraft.Instructions(language);
        var message = new AiChatMessage
        {
            Role = "user",
            Content = official ? instructions + "\n\n" + context : context
        };
        var output = new AiReplyPresentation.ReplyBuffer();
        bool done = false, moderated = false;
        void Receive(AiStreamEvent frame)
        {
            ct.ThrowIfCancellationRequested();
            switch (frame.Kind)
            {
                case AiStreamEventKind.Delta when frame.DeltaText is { } text:
                    if (done || text.Length > AiIssueDraft.ResponseLimit - output.Length || !output.TryAppend(text))
                        throw AiResponseReader.IncompleteStream();
                    break;
                case AiStreamEventKind.Done:
                    // Providers can emit stop again after a finish reason. Never let a
                    // trailing [DONE] / message_stop turn a truncated response into success.
                    bool endTurn = !official && settings.CustomProtocol == AiCustomProtocol.Anthropic &&
                        frame.FinishReason == "end_turn";
                    if (frame.FinishReason != "stop" && !endTurn)
                        throw AiResponseReader.IncompleteStream();
                    done = true;
                    break;
                case AiStreamEventKind.ToolCalls:
                    throw AiProtocolParsers.InvalidToolCall();
                case AiStreamEventKind.Error:
                    throw AiResponseReader.IncompleteStream();
                case AiStreamEventKind.Quota when frame.Quota is { } status:
                    quota(status);
                    break;
                case AiStreamEventKind.Moderation:
                    moderated = true;
                    if (frame.Moderation is { } notice) moderation(notice);
                    break;
            }
        }

        if (official)
            await AiProtocolClient.StreamOfficialChatAsync([message], null, null, Guid.NewGuid().ToString("N"),
                Receive, ct, AiReasoningPolicy.Official).ConfigureAwait(false);
        else
            await AiProtocolClient.StreamCustomChatAsync(settings, key, instructions, [message], null,
                Receive, ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (moderated || !done || !output.TryFinish()) return [];
        return AiIssueDraft.FromResponse(output.ToString(), version, key, language, answer, quote);
    }
}
