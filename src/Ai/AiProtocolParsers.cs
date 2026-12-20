using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal sealed class AiToolCallAccumulator
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public StringBuilder Arguments { get; } = new();

    public AiToolCall Build(int fallbackIndex) => new(
        string.IsNullOrWhiteSpace(Id) ? $"call_{fallbackIndex}" : Id,
        Name,
        Arguments.Length == 0 ? "{}" : Arguments.ToString());
}

/// <summary>
/// Pure SSE/JSON parsers and tool schema converters for:
/// 1) Official Launcher AI (<c>/api/launcher-ai/chat</c> &amp; <c>/api/launcher-ai/quota</c>)
/// 2) OpenAI-compatible (<c>/v1/chat/completions</c>)
/// 3) Anthropic Messages (<c>/v1/messages</c>)
/// 4) Google Gemini (<c>streamGenerateContent?alt=sse</c>)
/// </summary>
internal static class AiProtocolParsers
{
    internal static AiQuotaStatus ParseQuotaJson(string json, int statusCode = 200)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
            {
                return new AiQuotaStatus
                {
                    Ok = false,
                    ErrorCode = statusCode == 401 ? "auth_required" : "invalid_response",
                    ErrorMessage = "Invalid quota response."
                };
            }

            return ParseQuotaObject(obj, statusCode);
        }
        catch (JsonException)
        {
            return new AiQuotaStatus
            {
                Ok = false,
                ErrorCode = statusCode == 401 ? "auth_required" : "invalid_response",
                ErrorMessage = "Malformed quota JSON."
            };
        }
    }

    internal static AiQuotaStatus ParseQuotaObject(JsonObject obj, int statusCode = 200)
    {
        bool ok = GetBool(obj, "ok", statusCode is >= 200 and < 300);
        string? code = GetString(obj, "code");
        if (string.IsNullOrEmpty(code) && statusCode == 401)
            code = "auth_required";
        if (string.IsNullOrEmpty(code) && GetBool(obj, "banned", false))
            code = "ai_quota_abuse_banned";

        return new AiQuotaStatus
        {
            Ok = ok,
            Enabled = GetBool(obj, "enabled", ok),
            PersonaName = GetString(obj, "personaName") is { Length: > 0 } p ? p : "哦鲸鲸",
            Model = GetString(obj, "model") ?? string.Empty,
            Day = GetString(obj, "day") ?? string.Empty,
            Timezone = GetString(obj, "timezone") is { Length: > 0 } tz ? tz : "Asia/Shanghai",
            QuotaGroup = GetString(obj, "quotaGroup"),
            FiveHourResetAt = DateTimeOffset.TryParse(GetString(obj, "fiveHourResetAt"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var fiveAt) ? fiveAt : null,
            WeeklyResetAt = DateTimeOffset.TryParse(GetString(obj, "weeklyResetAt"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var weekAt) ? weekAt : null,
            QuotaMode = GetString(obj, "quotaMode"),
            FiveHourTokenLimit = GetLong(obj, "fiveHourTokenLimit", -1) is > 0 and var hLimit ? hLimit : null,
            WeeklyTokenLimit = GetLong(obj, "weeklyTokenLimit", -1) is > 0 and var wLimit ? wLimit : null,
            FiveHourRemainingTokens = GetLong(obj, "fiveHourRemainingTokens", -1) is >= 0 and var hLeft ? hLeft : null,
            WeeklyRemainingTokens = GetLong(obj, "weeklyRemainingTokens", -1) is >= 0 and var wLeft ? wLeft : null,
            GlobalDailyTokenLimit = GetLong(obj, "globalDailyTokenLimit", -1) is > 0 and var gLimit ? gLimit : null,
            GlobalDailyRemainingTokens = GetLong(obj, "globalDailyRemainingTokens", -1) is >= 0 and var gLeft ? gLeft : null,
            GlobalDailyResetAt = DateTimeOffset.TryParse(GetString(obj, "globalDailyResetAt") ??
                (code == "global_quota_exceeded" ? GetString(obj, "resetAt") : null),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
                out var globalAt) ? globalAt : null,
            WeeklyUsedTokens = GetLong(obj, "weeklyUsedTokens", -1) is >= 0 and var weekly ? weekly : null,
            ContextWindow = GetLong(obj, "contextWindow", 0) is > 0 and var window ? window : null,
            ModelLabel = GetString(obj, "modelLabel") ?? string.Empty,
            SupportsReasoningEffort = GetBool(obj, "supportsReasoningEffort", false),
            UsedTokens = GetLong(obj, "usedTokens", 0),
            DailyTokenLimit = GetLong(obj, "dailyTokenLimit", 0),
            RemainingTokens = GetLong(obj, "remainingTokens", 0),
            ConsecutiveCapDays = GetInt(obj, "consecutiveCapDays", 0),
            BanThresholdDays = GetInt(obj, "banThresholdDays", 3),
            BanDurationDays = GetInt(obj, "banDurationDays", 7),
            Banned = GetBool(obj, "banned", code is "ai_quota_abuse_banned" or "ai_ip_banned" or "ai_abuse_banned" or "ai_machine_banned"),
            BannedUntil = GetString(obj, "bannedUntil"),
            Silenced = GetBool(obj, "silenced", string.Equals(code, "ai_abuse_silenced", StringComparison.Ordinal)),
            SilencedUntil = GetString(obj, "silencedUntil"),
            AbuseWarnCount = GetInt(obj, "abuseWarnCount", 0),
            LastAbuseReason = GetString(obj, "lastAbuseReason") ?? GetString(obj, "reason"),
            Exempt = GetBool(obj, "exempt", false),
            Unlimited = GetBool(obj, "unlimited", GetBool(obj, "exempt", false)),
            ExemptReason = GetString(obj, "exemptReason"),
            ResetAt = GetString(obj, "resetAt"),
            ErrorCode = code,
            ErrorMessage = ErrorText(obj)
        };
    }

    // Launcher endpoints use { code, error: "…" }. Other providers also use
    // { message: "…" } and { error: { code, message } }.
    private static string? ErrorText(JsonObject obj)
    {
        if (GetString(obj, "message") is { Length: > 0 } message) return message;
        if (GetString(obj, "error") is { Length: > 0 } error) return error;
        return obj["error"] is JsonObject nested ? GetString(nested, "message") : null;
    }

    internal static AiApiException ParseErrorPayload(int statusCode, string body)
    {
        string code = statusCode switch
        {
            401 => "auth_required",
            403 => "forbidden",
            429 => "rate_limited",
            503 => "ai_disabled",
            _ => $"http_{statusCode}"
        };
        string message = $"HTTP {statusCode}";
        AiQuotaStatus? quota = null;

        try
        {
            if (JsonNode.Parse(body) is JsonObject obj)
            {
                if (GetString(obj, "code") is { Length: > 0 } c)
                    code = c;
                if (ErrorText(obj) is { Length: > 0 } m)
                    message = m;
                if (obj["error"] is JsonObject errObj && string.IsNullOrEmpty(GetString(obj, "code")))
                {
                    if (GetString(errObj, "code") is { Length: > 0 } ec)
                        code = ec;
                    else if (GetString(errObj, "type") is { Length: > 0 } et)
                        code = et;
                }

                if (code is "five_hour_quota_exceeded" or "weekly_quota_exceeded" or "daily_quota_exceeded" or "global_quota_exceeded" or "ai_quota_abuse_banned" or "ai_ip_banned" or "ai_abuse_banned" or "ai_machine_banned" or "ai_abuse_silenced" or "auth_required")
                    quota = ParseQuotaObject(obj, statusCode);
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(body))
                message = body.Length > 240 ? body[..240] : body.Trim();
        }

        return new AiApiException(statusCode, code, message, quota);
    }

    /// <summary>Parses a single SSE event from Official Launcher AI (<c>POST /api/launcher-ai/chat</c>).</summary>
    internal static AiStreamEvent? ParseOfficialSseEvent(string eventName, string dataJson)
    {
        string evt = (eventName ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            if (evt == "tool_calls") throw InvalidToolCall();
            if (evt is "error" or "done") throw AiResponseReader.IncompleteStream();
            return null;
        }
        if ((evt.Length == 0 || evt == "done") && dataJson.Trim() == "[DONE]")
            return new AiStreamEvent(AiStreamEventKind.Done, FinishReason: "stop");

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(dataJson) as JsonObject;
        }
        catch (JsonException)
        {
            throw AiResponseReader.IncompleteStream();
        }
        if (obj is null)
            throw AiResponseReader.IncompleteStream();

        if (evt == "delta" || (evt.Length == 0 && obj.ContainsKey("content")))
        {
            string? content = GetString(obj, "content");
            return string.IsNullOrEmpty(content)
                ? null
                : new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: content);
        }

        if (evt == "tool_calls" || (evt.Length == 0 && obj.ContainsKey("tool_calls")))
        {
            var calls = ParseOfficialToolCalls(obj["tool_calls"] as JsonArray);
            return new AiStreamEvent(AiStreamEventKind.ToolCalls, ToolCalls: calls, ReasoningContent: GetString(obj, "reasoning_content"));
        }

        if (evt == "quota")
        {
            return new AiStreamEvent(AiStreamEventKind.Quota, Quota: ParseQuotaObject(obj, 200));
        }

        if (evt == "moderation")
        {
            var mod = new AiModerationEvent(
                Action: GetString(obj, "action") ?? "warn",
                WarningCount: GetInt(obj, "warningCount", 0),
                SilenceDays: GetInt(obj, "silenceDays", 3),
                SilencedUntil: GetString(obj, "silencedUntil"),
                Reason: GetString(obj, "reason"),
                Message: GetString(obj, "message") ?? string.Empty);
            return new AiStreamEvent(AiStreamEventKind.Moderation, Moderation: mod);
        }

        if (evt is "done" or "usage")
        {
            var usage = obj["usage"] as JsonObject ?? (evt == "usage" ? obj : null);
            return new AiStreamEvent(evt == "done" ? AiStreamEventKind.Done : AiStreamEventKind.Usage,
                FinishReason: evt == "done" ? GetString(obj, "finishReason") ?? "stop" : null,
                PromptTokens: usage is not null && GetLong(usage, "promptTokens", -1) is >= 0 and var prompt ? prompt : null,
                CompletionTokens: usage is not null && GetLong(usage, "completionTokens", -1) is >= 0 and var completion ? completion : null);
        }

        if (evt == "error")
        {
            return new AiStreamEvent(
                AiStreamEventKind.Error,
                ErrorCode: GetString(obj, "code") ?? "stream_error",
                ErrorMessage: ErrorText(obj) ?? "Stream error");
        }

        return null;
    }

    /// <summary>Parses a single SSE <c>data:</c> line from OpenAI-compatible <c>/v1/chat/completions</c>.</summary>
    internal static List<AiStreamEvent> ParseOpenAiSseData(
        string dataJson,
        Dictionary<int, AiToolCallAccumulator> toolAccumulators,
        StringBuilder? reasoningContent = null)
    {
        var events = new List<AiStreamEvent>();
        string trimmed = (dataJson ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return events;

        if (trimmed == "[DONE]")
        {
            FlushAccumulatedToolCalls(toolAccumulators, events);
            events.Add(new AiStreamEvent(AiStreamEventKind.Done, FinishReason: "stop", ReasoningContent: reasoningContent?.ToString()));
            return events;
        }

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(trimmed) as JsonObject;
        }
        catch (JsonException)
        {
            return events;
        }
        if (obj is null)
            return events;

        if (obj["error"] is JsonObject errObj)
        {
            events.Add(new AiStreamEvent(
                AiStreamEventKind.Error,
                ErrorCode: GetString(errObj, "code") ?? GetString(errObj, "type") ?? "openai_error",
                ErrorMessage: GetString(errObj, "message") ?? "OpenAI API error"));
            return events;
        }

        if (obj["usage"] is JsonObject usage)
        {
            long prompt = GetLong(usage, "prompt_tokens", -1);
            long completion = GetLong(usage, "completion_tokens", -1);
            if (prompt >= 0 || completion >= 0)
                events.Add(new AiStreamEvent(AiStreamEventKind.Usage, PromptTokens: prompt >= 0 ? prompt : null,
                    CompletionTokens: completion >= 0 ? completion : null));
        }
        if (obj["choices"] is not JsonArray choices || choices.Count == 0 || choices[0] is not JsonObject choice)
            return events;

        // Compatible endpoints may return a complete message despite stream=true.
        if ((choice["delta"] ?? choice["message"]) is JsonObject delta)
        {
            if (GetString(delta, "reasoning_content") is { Length: > 0 } thought) reasoningContent?.Append(thought);
            string? content = GetString(delta, "content");
            if (delta["content"] is JsonArray parts)
                content = string.Concat(parts.OfType<JsonObject>()
                    .Where(part => GetString(part, "type") is null or "text" or "output_text")
                    .Select(part => GetString(part, "text")));
            if (string.IsNullOrEmpty(content)) content = GetString(delta, "refusal");
            if (!string.IsNullOrEmpty(content))
                events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: content));

            if (delta["tool_calls"] is JsonArray tcArray)
            {
                foreach (JsonNode? item in tcArray)
                {
                    if (item is not JsonObject tc)
                        continue;
                    int idx = GetInt(tc, "index", 0);
                    if (!toolAccumulators.TryGetValue(idx, out var acc))
                    {
                        acc = new AiToolCallAccumulator();
                        toolAccumulators[idx] = acc;
                    }
                    if (GetString(tc, "id") is { Length: > 0 } id)
                        acc.Id = id;
                    if (tc["function"] is JsonObject fn)
                    {
                        if (GetString(fn, "name") is { Length: > 0 } name)
                            acc.Name += name;
                        if (GetString(fn, "arguments") is { Length: > 0 } argChunk)
                            acc.Arguments.Append(argChunk);
                    }
                }
            }
        }

        else if (GetString(choice, "text") is { Length: > 0 } completionText)
            events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: completionText));

        string? finishReason = GetString(choice, "finish_reason");
        if (!string.IsNullOrEmpty(finishReason))
        {
            FlushAccumulatedToolCalls(toolAccumulators, events);
            events.Add(new AiStreamEvent(AiStreamEventKind.Done, FinishReason: finishReason, ReasoningContent: reasoningContent?.ToString()));
        }

        return events;
    }

    /// <summary>Parses a single SSE event from Anthropic Messages API (<c>/v1/messages</c>).</summary>
    internal static List<AiStreamEvent> ParseAnthropicSseEvent(
        string eventName,
        string dataJson,
        Dictionary<int, AiToolCallAccumulator> toolAccumulators)
    {
        var events = new List<AiStreamEvent>();
        if (string.IsNullOrWhiteSpace(dataJson))
            return events;

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(dataJson) as JsonObject;
        }
        catch (JsonException)
        {
            return events;
        }
        if (obj is null)
            return events;

        string type = !string.IsNullOrWhiteSpace(eventName)
            ? eventName.Trim()
            : (GetString(obj, "type") ?? string.Empty);

        switch (type)
        {
            case "message" when obj["content"] is JsonArray blocks:
            {
                var calls = new List<AiToolCall>();
                foreach (var part in blocks.OfType<JsonObject>())
                {
                    string? kind = GetString(part, "type");
                    if (kind == "text" && GetString(part, "text") is { Length: > 0 } text)
                        events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: text));
                    else if (kind == "tool_use" && GetString(part, "name") is { Length: > 0 } name)
                        calls.Add(new AiToolCall(GetString(part, "id") ?? $"toolu_{calls.Count}", name,
                            part["input"]?.ToJsonString() ?? "{}"));
                }
                if (calls.Count > 0)
                    events.Add(new AiStreamEvent(AiStreamEventKind.ToolCalls, ToolCalls: calls));
                events.Add(new AiStreamEvent(AiStreamEventKind.Done,
                    FinishReason: calls.Count > 0 ? "tool_calls" : GetString(obj, "stop_reason")));
                break;
            }
            case "content_block_start":
            {
                int idx = GetInt(obj, "index", 0);
                if (obj["content_block"] is JsonObject first && GetString(first, "type") == "text"
                    && GetString(first, "text") is { Length: > 0 } initial)
                    events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: initial));
                if (obj["content_block"] is JsonObject block &&
                    string.Equals(GetString(block, "type"), "tool_use", StringComparison.Ordinal))
                {
                    var acc = new AiToolCallAccumulator
                    {
                        Id = GetString(block, "id") ?? $"toolu_{idx}",
                        Name = GetString(block, "name") ?? string.Empty
                    };
                    if (block["input"] is JsonObject inputObj && inputObj.Count > 0)
                        acc.Arguments.Append(inputObj.ToJsonString());
                    toolAccumulators[idx] = acc;
                }
                break;
            }
            case "content_block_delta":
            {
                int idx = GetInt(obj, "index", 0);
                if (obj["delta"] is JsonObject delta)
                {
                    string? deltaType = GetString(delta, "type");
                    if (deltaType == "text_delta")
                    {
                        string? text = GetString(delta, "text");
                        if (!string.IsNullOrEmpty(text))
                            events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: text));
                    }
                    else if (deltaType == "input_json_delta" &&
                             toolAccumulators.TryGetValue(idx, out var acc))
                    {
                        string? partial = GetString(delta, "partial_json");
                        if (!string.IsNullOrEmpty(partial))
                            acc.Arguments.Append(partial);
                    }
                }
                break;
            }
            case "message_start":
                if (obj["message"] is JsonObject message && message["usage"] is JsonObject initialUsage)
                    events.Add(new AiStreamEvent(AiStreamEventKind.Usage, PromptTokens: GetLong(initialUsage, "input_tokens", -1)));
                break;
            case "message_delta":
            {
                if (obj["usage"] is JsonObject anthropicUsage)
                    events.Add(new AiStreamEvent(AiStreamEventKind.Usage, CompletionTokens: GetLong(anthropicUsage, "output_tokens", -1)));
                string? stopReason = obj["delta"] is JsonObject d ? GetString(d, "stop_reason") : null;
                if (!string.IsNullOrEmpty(stopReason))
                {
                    FlushAccumulatedToolCalls(toolAccumulators, events);
                    events.Add(new AiStreamEvent(AiStreamEventKind.Done, FinishReason: stopReason == "tool_use" ? "tool_calls" : stopReason));
                }
                break;
            }
            case "message_stop":
            {
                FlushAccumulatedToolCalls(toolAccumulators, events);
                events.Add(new AiStreamEvent(AiStreamEventKind.Done, FinishReason: "stop"));
                break;
            }
            case "error":
            {
                var errObj = obj["error"] as JsonObject ?? obj;
                events.Add(new AiStreamEvent(
                    AiStreamEventKind.Error,
                    ErrorCode: GetString(errObj, "type") ?? "anthropic_error",
                    ErrorMessage: GetString(errObj, "message") ?? "Anthropic API error"));
                break;
            }
        }

        return events;
    }

    /// <summary>Parses a single SSE <c>data:</c> chunk from Google Gemini (<c>streamGenerateContent?alt=sse</c>).</summary>
    internal static List<AiStreamEvent> ParseGeminiSseData(string dataJson, ref int callCounter)
    {
        var events = new List<AiStreamEvent>();
        if (string.IsNullOrWhiteSpace(dataJson))
            return events;

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(dataJson) as JsonObject;
        }
        catch (JsonException)
        {
            return events;
        }
        if (obj is null)
            return events;

        if (obj["error"] is JsonObject errObj)
        {
            events.Add(new AiStreamEvent(
                AiStreamEventKind.Error,
                ErrorCode: GetString(errObj, "status") ?? "gemini_error",
                ErrorMessage: GetString(errObj, "message") ?? "Gemini API error"));
            return events;
        }

        if (obj["usageMetadata"] is JsonObject usage)
            events.Add(new AiStreamEvent(AiStreamEventKind.Usage,
                PromptTokens: GetLong(usage, "promptTokenCount", -1),
                CompletionTokens: GetLong(usage, "candidatesTokenCount", -1)));
        if (obj["candidates"] is not JsonArray candidates || candidates.Count == 0 || candidates[0] is not JsonObject cand)
            return events;

        var toolCalls = new List<AiToolCall>();
        if (cand["content"] is JsonObject content && content["parts"] is JsonArray parts)
        {
            foreach (JsonNode? partNode in parts)
            {
                if (partNode is not JsonObject part)
                    continue;
                if (GetString(part, "text") is { Length: > 0 } text)
                    events.Add(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: text));
                if (part["functionCall"] is JsonObject fnCall)
                {
                    string name = GetString(fnCall, "name") ?? string.Empty;
                    string argsJson = fnCall["args"]?.ToJsonString() ?? "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        callCounter++;
                        toolCalls.Add(new AiToolCall($"gemini_call_{callCounter}", name, argsJson));
                    }
                }
            }
        }

        if (toolCalls.Count > 0)
            events.Add(new AiStreamEvent(AiStreamEventKind.ToolCalls, ToolCalls: toolCalls));

        string? finishReason = GetString(cand, "finishReason");
        if (!string.IsNullOrEmpty(finishReason))
        {
            events.Add(new AiStreamEvent(
                AiStreamEventKind.Done,
                FinishReason: toolCalls.Count > 0 ? "tool_calls" : finishReason.ToLowerInvariant()));
        }

        return events;
    }

    internal static JsonArray ConvertMcpToolsToOpenAi(JsonArray mcpTools)
    {
        var result = new JsonArray();
        foreach (JsonNode? node in mcpTools)
        {
            if (node is not JsonObject tool)
                continue;
            string name = GetString(tool, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
                continue;
            result.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = GetString(tool, "description") ?? string.Empty,
                    ["parameters"] = tool["inputSchema"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                }
            });
        }
        return result;
    }

    internal static JsonArray BuildAnthropicMessages(IReadOnlyList<AiChatMessage> messages)
    {
        var arr = new JsonArray();
        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                var contentArr = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                    contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                foreach (var tc in msg.ToolCalls)
                {
                    JsonNode inputNode;
                    try { inputNode = JsonNode.Parse(tc.ArgumentsJson) ?? new JsonObject(); }
                    catch { inputNode = new JsonObject(); }
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = tc.Id,
                        ["name"] = tc.Name,
                        ["input"] = inputNode
                    });
                }
                arr.Add(new JsonObject { ["role"] = "assistant", ["content"] = contentArr });
            }
            else if (msg.Role == "tool")
            {
                // All results from a parallel tool_use turn belong to one user message.
                var results = new JsonArray();
                for (; i < messages.Count && messages[i].Role == "tool"; i++)
                {
                    var result = messages[i];
                    results.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.ToolCallId ?? "toolu_0",
                        ["content"] = result.Content,
                        ["is_error"] = result.ToolFailed
                    });
                }
                i--;
                arr.Add(new JsonObject { ["role"] = "user", ["content"] = results });
            }
            else
            {
                arr.Add(new JsonObject
                {
                    ["role"] = msg.Role == "assistant" ? "assistant" : "user",
                    ["content"] = msg.Content
                });
            }
        }
        return arr;
    }

    internal static JsonArray ConvertMcpToolsToAnthropic(JsonArray mcpTools)
    {
        var result = new JsonArray();
        foreach (JsonNode? node in mcpTools)
        {
            if (node is not JsonObject tool)
                continue;
            string name = GetString(tool, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
                continue;
            result.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = GetString(tool, "description") ?? string.Empty,
                ["input_schema"] = tool["inputSchema"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
            });
        }
        return result;
    }

    internal static JsonArray ConvertMcpToolsToGemini(JsonArray mcpTools)
    {
        var decls = new JsonArray();
        foreach (JsonNode? node in mcpTools)
        {
            if (node is not JsonObject tool)
                continue;
            string name = GetString(tool, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var paramsClone = StripUnsupportedGeminiSchemaKeys(tool["inputSchema"]?.DeepClone());
            decls.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = GetString(tool, "description") ?? string.Empty,
                ["parameters"] = paramsClone ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
            });
        }
        return new JsonArray
        {
            new JsonObject { ["functionDeclarations"] = decls }
        };
    }

    private static JsonNode? StripUnsupportedGeminiSchemaKeys(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("additionalProperties");
            obj.Remove("$schema");
            foreach (var kv in obj.ToList())
                StripUnsupportedGeminiSchemaKeys(kv.Value);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                StripUnsupportedGeminiSchemaKeys(item);
        }
        return node;
    }

    internal static AiApiException InvalidToolCall() =>
        new(0, "invalid_tool_call", "AI 返回的工具调用不完整，已停止本轮操作。");

    private static List<AiToolCall> ParseOfficialToolCalls(JsonArray? arr)
    {
        var calls = new List<AiToolCall>();
        if (arr is not { Count: > 0 })
            throw InvalidToolCall();
        foreach (JsonNode? node in arr)
        {
            if (node is not JsonObject tc)
                throw InvalidToolCall();
            var fn = tc.ContainsKey("function") ? tc["function"] as JsonObject ?? throw InvalidToolCall() : tc;
            string? id = GetString(tc, "id");
            string? name = GetString(fn, "name");
            string? args = GetString(fn, "arguments");
            if (!fn.ContainsKey("arguments") && fn["input"] is JsonObject input)
                args = input.ToJsonString();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(args))
                throw InvalidToolCall();
            calls.Add(new AiToolCall(id, name, args));
        }
        return calls;
    }

    private static void FlushAccumulatedToolCalls(
        Dictionary<int, AiToolCallAccumulator> accumulators,
        List<AiStreamEvent> events)
    {
        if (accumulators.Count == 0)
            return;
        var built = accumulators
            .OrderBy(kv => kv.Key)
            .Select(kv => kv.Value.Build(kv.Key))
            .Where(tc => !string.IsNullOrWhiteSpace(tc.Name))
            .ToList();
        accumulators.Clear();
        if (built.Count > 0)
            events.Add(new AiStreamEvent(AiStreamEventKind.ToolCalls, ToolCalls: built));
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out JsonNode? n) && n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static bool GetBool(JsonObject obj, string key, bool fallback) =>
        obj.TryGetPropertyValue(key, out JsonNode? n) && n is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

    private static int GetInt(JsonObject obj, string key, int fallback) =>
        obj.TryGetPropertyValue(key, out JsonNode? n) && n is JsonValue v && v.TryGetValue(out int i) ? i : fallback;

    private static long GetLong(JsonObject obj, string key, long fallback) =>
        obj.TryGetPropertyValue(key, out JsonNode? n) && n is JsonValue v && v.TryGetValue(out long l) ? l : fallback;
}
