using System.Net.Http;
using System.Text;
using LauncherVI.Ai;

internal static class AiResponseChecks
{
    // Non-seekable so HttpContent cannot infer Content-Length. Optionally block after a prefix.
    private sealed class Chunks(byte[] data, int size, bool stall = false) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (stall && Position == Length) await Task.Delay(Timeout.Infinite, ct);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, size)], ct);
        }
    }

    private static StreamContent Body(string s, int size = 8192, bool stall = false) =>
        new(new Chunks(Encoding.UTF8.GetBytes(s), size, stall));

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var timeoutEvent = AiProtocolParsers.ParseOfficialSseEvent("error", """{"code":"timeout","message":"官方 AI 响应中断"}""");
        check(timeoutEvent is { Kind: AiStreamEventKind.Error, ErrorCode: "timeout" },
            "Official SSE error keeps its machine-readable timeout code");
        check(AiErrorGuidance.ForOfficialStreamCode("timeout")?.Key == "aiOfficialTimeout" &&
              AiErrorGuidance.ForOfficialStreamCode("response_truncated")?.Key == "aiOfficialResponseTruncated" &&
              AiErrorGuidance.ForOfficialStreamCode("stream_incomplete")?.Key == "aiOfficialStreamIncomplete" &&
              AiErrorGuidance.ForOfficialStreamCode("upstream_failed")?.Key == "aiOfficialUpstreamFailed" &&
              AiErrorGuidance.ForOfficialStreamCode("upstream_rate_limited")?.Key == "aiOfficialUpstreamUnavailable" &&
              AiErrorGuidance.ForOfficialStreamCode("invalid_tool_call")?.Key == "aiOfficialInvalidToolCall" &&
              AiErrorGuidance.ForOfficialStreamCode("unrecognized") == null,
            "Official stream error codes map to actionable localized guidance");
        await CheckOfficialStreamAsync(check);
        await CheckProgressNotesAsync(check);
        async Task Reject(HttpContent content, bool stream, string name)
        {
            using (content)
            {
                int events = 0;
                bool rejected = false;
                try
                {
                    if (stream)
                        await AiResponseReader.ReadEventsAsync(content, (_, _) => events++, default, allowJson: true);
                    else
                        await AiResponseReader.ReadTextAsync(content, default);
                }
                catch (AiApiException e) when (e.ErrorCode == "response_too_large") { rejected = true; }
                check(rejected && events == 0, name);
            }
        }

        var declared = Body("tiny");
        declared.Headers.ContentLength = AiResponseReader.MaxResponseBytes + 1;
        await Reject(declared, true, "Reject oversized declared response before reading");
        string huge = new('x', AiResponseReader.MaxResponseBytes);
        using (var exact = Body(huge))
            check(exact.Headers.ContentLength is null && (await AiResponseReader.ReadTextAsync(exact, default)).Length == huge.Length,
                "An unknown-length response exactly at the byte limit is accepted");
        await Reject(Body(huge + "!"), false, "Bound non-streamed JSON without a length header");
        await Reject(Body("{\n\"value\":\"" + huge + "\"}"), true, "No truncated JSON fallback event");
        await Reject(Body("data:" + new string('鲸', AiResponseReader.MaxEventBytes / 3)), true, "SSE line uses UTF-8 bytes");
        await Reject(Body("data:" + huge[..600000] + "\ndata:" + huge[..600000]), true, "Bound multiline SSE event");
        await Reject(Body(string.Concat(Enumerable.Repeat(":" + huge[..4096] + "\n\n", 1024))), true, "Comments count toward total response size");
        using (var body = Body("\uFEFFevent: msg\r\ndata: 鲸\r\ndata: tail\r\n\r\ndata: last", 1))
        {
            var events = new List<(string, string)>();
            await AiResponseReader.ReadEventsAsync(body, (name, value) => events.Add((name, value)), default, true);
            check(events.SequenceEqual([("msg", "鲸\ntail"), ("", "last")]), "Fragmented UTF-8, CRLF, multiple data lines and EOF");
        }
        using (var slow = Body("data: waiting", 2, stall: true))
        using (var cts = new CancellationTokenSource(50))
        {
            bool cancelled = false;
            try { await AiResponseReader.ReadEventsAsync(slow, (_, _) => throw new Exception("partial event"), cts.Token); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { cancelled = true; }
            check(cancelled, "Cancellation interrupts a stalled SSE line");
        }

        const string json = """
            {
              "type":"message","stop_reason":"tool_use","content":[
                {"type":"text","text":"hello"},
                {"type":"tool_use","id":"u1","name":"read_a","input":{"n":42}},
                {"type":"text","text":" world"},
                {"type":"tool_use","id":"u2","name":"read_b","input":{"items":[{"x":"a"},{"x":"b"}]}}
              ]
            }
            """;
        var chat = new AiChatOrchestrator();
        int requests = 0;
        var executed = new List<string>();
        await chat.SendUserMessageCoreAsync("test", LauncherAiSettings.Defaults with { Mode = AiServiceMode.Custom }, new(), async (history, _, emit, ct) =>
        {
            if (++requests == 1)
            {
                using var body = Body("\uFEFF" + new string(' ', 70) + json, 2);
                await AiResponseReader.ReadEventsAsync(body, (name, value) =>
                {
                    var events = AiProtocolParsers.ParseAnthropicSseEvent(name, value, new());
                    check(events.Last().FinishReason == "tool_calls" && events.Count(e => e.Kind == AiStreamEventKind.Done) == 1,
                        "Full Anthropic response emits a single tool completion");
                    foreach (var e in events) emit(e);
                }, ct, true);
            }
            else
            {
                check(history[1].Content == "hello world" && history.Skip(2).Select(m => m.ToolCallId).SequenceEqual(["u1", "u2"]),
                    "Mixed Anthropic response preserves ordered text and tool IDs");
                emit(new(AiStreamEventKind.Delta, DeltaText: "done"));
            }
        }, (name, args, _) =>
        {
            executed.Add(name + args.ToJsonString());
            return Task.FromResult((true, "{}", "ok"));
        }, default);
        check(requests == 2 && executed.SequenceEqual(["read_a{\"n\":42}", """read_b{"items":[{"x":"a"},{"x":"b"}]}"""]),
            "Each JSON tool runs once and repeated keys in separate nested objects are accepted");

        var extended = new AiChatOrchestrator();
        for (int i = 0; i < 5; i++)
        {
            await extended.SendUserMessageCoreAsync(new string('测', 90_000), LauncherAiSettings.Defaults, new(),
                (_, _, emit, _) =>
                {
                    emit(new(AiStreamEventKind.Delta, DeltaText: "ok"));
                    emit(new(AiStreamEventKind.Done, FinishReason: "stop"));
                    return Task.CompletedTask;
                }, null, default);
            if (i == 2) check(extended.History.Count == 6, "Official window retains more than 128 KiB across turns");
        }
        check(extended.History.Count == 8 && extended.History[0].Role == "user" &&
            AiConversationLimits.OfficialTokens == 400_000, "Official context trims whole turns and reserves output space");
        for (int i = 0; i < 40; i++)
            await chat.SendUserMessageCoreAsync($"turn{i}", LauncherAiSettings.Defaults with { Mode = AiServiceMode.Custom }, new(), (history, _, emit, _) =>
            {
                if (history.Count(m => m.Role == "user") > AiConversationLimits.MaxTurns
                    || history[0].Role != "user" || history.Sum(m => m.ToolCalls?.Count ?? 0) != history.Count(m => m.Role == "tool"))
                    throw new Exception("Incomplete history");
                emit(new(AiStreamEventKind.Delta, DeltaText: "ok"));
                return Task.CompletedTask;
            }, null, default);
        check(chat.History.Count == 32 && chat.History[0].Content == "turn24" && chat.History[chat.LastTurnStart].Content == "turn39",
            "Active history keeps the newest 16 complete turns and the correct final projection");
        chat.RestoreHistory([new() { Content = "old" }, new() { Role = "assistant", ReasoningContent = new string('r', 100000) },
            new() { Content = "new" }, new() { Role = "assistant", Content = new string('s', 40000) }]);
        check(chat.History.Count == 2 && chat.History[0].Content == "new", "Restore includes model reasoning in the character budget");
        bool oversized = false;
        try
        {
            await chat.SendUserMessageCoreAsync("large", LauncherAiSettings.Defaults, new(), (_, _, emit, _) =>
            {
                emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("a", "read", "{}"), new("b", "read", "{}")]));
                emit(new(AiStreamEventKind.Done, FinishReason: "tool_calls"));
                return Task.CompletedTask;
            }, (_, _, _) => Task.FromResult((true, huge, "ok")), default);
        }
        catch (AiApiException e) when (e.ErrorCode == "context_too_large") { oversized = true; }
        check(oversized && chat.History.Count == 2 && chat.History[^1].Role == "assistant",
            "An oversized tool result cannot leave a dangling call or be sent on the next turn");
        var beforeFailure = chat.History.ToArray();
        foreach (string code in new[] { "context_too_large", "response_too_large" })
        {
            bool rejected = false;
            try
            {
                await chat.SendUserMessageCoreAsync("failed prompt", LauncherAiSettings.Defaults, new(), (_, _, emit, _) =>
                {
                    if (code == "response_too_large") throw new AiApiException(413, code, "oversized");
                    emit(new(AiStreamEventKind.Delta, DeltaText: huge));
                    return Task.CompletedTask;
                }, null, default);
            }
            catch (AiApiException e) when (e.ErrorCode == code) { rejected = true; }
            check(rejected && chat.History.SequenceEqual(beforeFailure), $"{code} restores previous history without the failed prompt");
        }

    }

    private static async Task CheckProgressNotesAsync(Action<bool, string> check)
    {
        var chat = new AiChatOrchestrator();
        var events = new List<string>();
        var preview = new AiStreamPreview();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        var callbacks = new AiTurnCallbacks
        {
            OnTextDelta = chunk => preview.Append(chunk),
            OnToolPreambleAsync = async (text, token) =>
            {
                if (events.Count == 0)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                check(text == preview.Snapshot(), "A tool round hands over exactly its own streamed text");
                preview = new AiStreamPreview();
                events.Add(AiReplyPresentation.StripActions(text, out _));
            },
            OnToolUpdate = update => events.Add((update.IsCompleted ? "done-" : "start-") + update.ToolName)
        };
        var run = chat.SendUserMessageCoreAsync("diagnose", LauncherAiSettings.Defaults, callbacks,
            (_, _, emit, _) =>
            {
                switch (++requests)
                {
                    case 1:
                        emit(new(AiStreamEventKind.Delta, DeltaText: "first"));
                        emit(new(AiStreamEventKind.Delta, DeltaText: "[[launcher-actions]][][[/launcher-actions]]"));
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("1", "a", "{}"), new("2", "b", "{}")]));
                        break;
                    case 2:
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("3", "c", "{}")]));
                        break;
                    case 3:
                        emit(new(AiStreamEventKind.Delta, DeltaText: "second"));
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("4", "d", "{}")]));
                        break;
                    default:
                        emit(new(AiStreamEventKind.Delta, DeltaText: "answer"));
                        break;
                }
                emit(new(AiStreamEventKind.Done, FinishReason: requests < 4 ? "tool_calls" : "stop"));
                return Task.CompletedTask;
            }, (name, _, _) =>
            {
                events.Add(name);
                return Task.FromResult((true, "{}", "ok"));
            }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(!run.IsCompleted && events.Count == 0 && chat.History.Count == 0 && requests == 1,
            "No dispatch or publication while the UI is accepting the first note");
        release.SetResult();
        check(await run == 3 && requests == 4 && events.SequenceEqual([
            "first", "start-a", "a", "done-a", "start-b", "b", "done-b", "start-c", "c", "done-c",
            "second", "start-d", "d", "done-d"]),
            "Fast multi-tool rounds need one note per spoken round, no invented note or extra model call");
        check(preview.Snapshot() == "answer" && AiReplyPresentation.FinalAnswer(chat.History, chat.LastTurnStart) == "answer",
            "Only the final answer supplies reply text, with no earlier actions or preambles");
        var previous = chat.History.ToArray();
        int executed = 0;
        using var cancel = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await chat.SendUserMessageCoreAsync("diagnose again", LauncherAiSettings.Defaults, new()
            {
                OnToolPreambleAsync = (_, _) => { cancel.Cancel(); return Task.CompletedTask; }
            }, (_, _, emit, _) =>
            {
                emit(new(AiStreamEventKind.Delta, DeltaText: "pending"));
                emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("5", "late", "{}")]));
                emit(new(AiStreamEventKind.Done, FinishReason: "tool_calls"));
                return Task.CompletedTask;
            }, (_, _, _) => { executed++; return Task.FromResult((true, "{}", "ok")); }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled = true; }
        check(cancelled && executed == 0 && chat.History.SequenceEqual(previous),
            "Cancellation at the UI handoff prevents tool execution and publication");

        preview = new AiStreamPreview();
        int emptyRequests = 0;
        await chat.SendUserMessageCoreAsync("diagnose again", LauncherAiSettings.Defaults, callbacks,
            (_, _, emit, _) =>
            {
                if (++emptyRequests == 1)
                {
                    emit(new(AiStreamEventKind.Delta, DeltaText: "progress"));
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("6", "e", "{}")]));
                }
                emit(new(AiStreamEventKind.Done, FinishReason: emptyRequests == 1 ? "tool_calls" : "stop"));
                return Task.CompletedTask;
            }, (_, _, _) => Task.FromResult((true, "{}", "ok")), default);
        check(emptyRequests == 2 && AiReplyPresentation.FinalAnswer(chat.History, chat.LastTurnStart) == "" &&
            AiReplyPresentation.FinalAnswer(chat.History.SkipLast(1).ToArray(), chat.LastTurnStart) == "" &&
            AiReplyPresentation.FinalAnswer(chat.History.SkipLast(2).ToArray(), chat.LastTurnStart) == "",
            "Empty, interrupted and pending-tool endings cannot reuse a note as the answer");

        try
        {
            AiProtocolClient.StreamHandler = (_, _, emit, _) =>
            {
                emit(new(AiStreamEventKind.Delta, DeltaText: "direct"));
                return Task.CompletedTask;
            };
            var settings = LauncherAiSettings.Defaults with { AllowWebsiteMcp = false };
            var direct = new AiChatOrchestrator();
            await direct.SendUserMessageAsync("inspect my launcher", settings, callbacks, default);
            check(AiProtocolClient.SentContext?["progressNotes"]?.GetValue<bool>() == true &&
                AiReplyPresentation.FinalAnswer(direct.History, direct.LastTurnStart) == "direct",
                "A capable client advertises notes while a direct response stays unchanged");
            await direct.SendUserMessageAsync("inspect my launcher", settings, new(), default);
            check(AiProtocolClient.SentContext?["progressNotes"] == null, "Legacy consumers do not advertise notes");
            await direct.SendUserMessageAsync("你好", settings, callbacks, default);
            check(AiProtocolClient.SentContext?["progressNotes"] == null, "No progress instruction on a greeting");
            var custom = new AiChatOrchestrator();
            var customSettings = settings with { Mode = AiServiceMode.Custom, AllowLauncherTools = true };
            await custom.SendUserMessageAsync("inspect my launcher", customSettings, callbacks, default);
            check(AiProtocolClient.SentPrompt?.Contains("before the first tool call") == true,
                "A capable custom client requests a short note in the same native tool response");
            await custom.SendUserMessageAsync("inspect my launcher", customSettings, new(), default);
            check(AiProtocolClient.SentPrompt?.Contains("before the first tool call") == false,
                "A custom caller without a note callback keeps the original prompt");
            direct.AppendLocalTurn("settings", "local summary", true);
            check(AiReplyPresentation.FinalAnswer(direct.History, direct.LastTurnStart) == "local summary",
                "Local overviews are still final replies");
        }
        finally { AiProtocolClient.StreamHandler = null; }
    }

    private static async Task CheckOfficialStreamAsync(Action<bool, string> check)
    {
        Uri[] origins = [new("https://first.invalid"), new("https://second.invalid")];
        const string delta = "event: delta\ndata: {\"content\":\"ok\"}\n\n";
        const string done = "event: done\ndata: {\"finishReason\":\"stop\"}\n\n";
        const string heartbeat = ": keep-alive\n\n";
        const string tool = "event: tool_calls\ndata: {\"tool_calls\":[{\"id\":\"x\",\"function\":{\"name\":\"read\",\"arguments\":\"{}\"}}]}\n\n";
        var seen = new List<AiStreamEventKind>();
        foreach (string phase in new[] { "headers", "delta", "error", "finish", "close" })
        {
            using var lifetime = new CancellationTokenSource();
            int sends = 0, delivered = 0;
            bool current = true, sessionCancelled = false;
            try
            {
                await AiResponseReader.RunOfficialAsync(origins, (_, emit) =>
                {
                    sends++;
                    if (phase == "delta") emit(new(AiStreamEventKind.Delta, DeltaText: "first"));
                    if (phase == "finish") emit(new(AiStreamEventKind.Done));
                    if (phase == "close") lifetime.Cancel();
                    else current = false;
                    if (phase == "headers") throw new IOException();
                    if (phase != "finish") emit(new(phase == "error" ? AiStreamEventKind.Error : AiStreamEventKind.Done));
                    return Task.CompletedTask;
                }, _ => delivered++, lifetime.Token, () => current);
            }
            catch (OperationCanceledException) { sessionCancelled = true; }
            check(sessionCancelled && sends == 1 && delivered == (phase is "delta" or "finish" ? 1 : 0),
                "Stale official stream stops before retry or delivery at " + phase);
        }
        int attempts = 0;
        await AiResponseReader.RunOfficialAsync(origins, async (_, emit) =>
        {
            using var body = Body(++attempts == 1 ? heartbeat : delta + done, 2, true);
            await AiResponseReader.ReadOfficialEventsAsync(body, emit, default, TimeSpan.FromMilliseconds(100));
        }, evt => seen.Add(evt.Kind), default);
        check(attempts == 2 && seen.SequenceEqual([AiStreamEventKind.Delta, AiStreamEventKind.Done]),
            "A stalled heartbeat-only origin can fail over, and a completed frame does not wait for HTTP EOF");

        foreach (var (wire, stall, code) in new[]
        {
            (delta, false, "stream_incomplete"),
            (delta + done.TrimEnd(), false, "stream_incomplete"),
            (delta + "event: done\ndata:\n\n" + done, false, "stream_incomplete"),
            (tool + heartbeat, true, "stream_incomplete"),
            (tool + "event: tool_calls\ndata:\n\nevent: done\ndata: {\"finishReason\":\"tool_calls\"}\n\n", false, "invalid_tool_call"),
            (tool + "event: error\ndata:  \n\nevent: done\ndata: {\"finishReason\":\"tool_calls\"}\n\n", false, "stream_incomplete"),
            ("event: quota\ndata: {}\n\n", false, "stream_incomplete"),
            ("event: usage\ndata: {\"promptTokens\":10}\n\n", false, "stream_incomplete"),
            ("event: error\ndata: {\"code\":\"bad_request\"}\n\n", false, "bad_request"),
            ("event: tool_calls\ndata: {\"tool_calls\":[{\"id\":\"a\",\"function\":{\"name\":\"read\"}}]}\n\n" + done, false, "invalid_tool_call")
        })
        {
            attempts = 0;
            bool rejected = false;
            try
            {
                await AiResponseReader.RunOfficialAsync(origins, async (_, emit) =>
                {
                    attempts++;
                    using var body = Body(wire, 3, stall);
                    await AiResponseReader.ReadOfficialEventsAsync(body, emit, default, TimeSpan.FromMilliseconds(100));
                }, _ => { }, default);
            }
            catch (AiApiException e) when (e.ErrorCode == code) { rejected = true; }
            check(rejected && attempts == 1, $"Official {wire.Split('\n')[0]} cannot replay on {code} (stall={stall})");
        }
        attempts = 0;
        bool usageThenError = false;
        var observed = new List<AiStreamEvent>();
        try
        {
            await AiResponseReader.RunOfficialAsync(origins, async (_, emit) =>
            {
                attempts++;
                using var body = Body(
                    "event: usage\ndata: {\"usage\":{\"promptTokens\":9,\"completionTokens\":3}}\n\n" +
                    "event: error\ndata: {\"code\":\"response_truncated\",\"message\":\"truncated\"}\n\n", 2, false);
                await AiResponseReader.ReadOfficialEventsAsync(body, emit, default, TimeSpan.FromMilliseconds(100));
            }, observed.Add, default);
        }
        catch (AiApiException e) when (e.ErrorCode == "response_truncated") { usageThenError = true; }
        check(usageThenError && attempts == 1 &&
              observed.Any(e => e.Kind == AiStreamEventKind.Usage && e.PromptTokens == 9 && e.CompletionTokens == 3),
            "Official usage event before an error is delivered once without replay");
        attempts = 0;
        bool disconnected = false;
        try
        {
            await AiResponseReader.RunOfficialAsync(origins, (_, emit) =>
            {
                attempts++;
                emit(new(AiStreamEventKind.Delta, DeltaText: "part"));
                throw new IOException("simulated disconnect");
            }, _ => { }, default);
        }
        catch (AiApiException e) when (e.ErrorCode == "stream_incomplete") { disconnected = true; }
        check(disconnected && attempts == 1, "A transport exception after a delta cannot switch sites");

        attempts = 0;
        bool cancelled = false;
        using var cts = new CancellationTokenSource();
        try
        {
            await AiResponseReader.RunOfficialAsync(origins, (_, _) =>
            {
                attempts++;
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }, _ => { }, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { cancelled = true; }
        check(cancelled && attempts == 1, "Explicit cancellation never fails over");

        var chat = new AiChatOrchestrator();
        AiChatMessage[] baseline = [new() { Content = "prior" }, new() { Role = "assistant", Content = "ok" }];
        foreach (string leak in new[] { "<｜DSML｜calls>", "< | dsml ｜ invoke name=\"read\">",
            "</｜DSML｜parameter>", "<|DSML|function_calls>", "<|DSML", "`<|DSML|tool_calls>" })
        {
            chat.RestoreHistory(baseline);
            int invoked = 0;
            bool rejected = false;
            var visible = new StringBuilder();
            try
            {
                await chat.SendUserMessageCoreAsync("diagnose", LauncherAiSettings.Defaults,
                    new() { OnTextDelta = delta => visible.Append(delta),
                        OnToolPreambleAsync = (_, _) => throw new InvalidOperationException("Leaked invalid note") }, (_, _, emit, _) =>
                {
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("a", "read", "{}")]));
                    foreach (char ch in "开始检查。" + leak)
                        emit(new(AiStreamEventKind.Delta, DeltaText: ch.ToString()));
                    emit(new(AiStreamEventKind.Done, FinishReason: "tool_calls"));
                    return Task.CompletedTask;
                }, (_, _, _) => { invoked++; return Task.FromResult((true, "{}", "ok")); }, default);
            }
            catch (AiApiException e) when (e.ErrorCode == "invalid_tool_call") { rejected = true; }
            check(rejected && invoked == 0 && chat.History.SequenceEqual(baseline) &&
                !visible.ToString().Contains('<') && AiReplyPresentation.HasToolMarkup(leak),
                "Protocol text must not reach the preview, history, or dispatcher: " + leak);
        }
        foreach (string literal in new[] { "x < 3 && y > 4 <a> <", "示例 `<|DSML|invoke>`。",
            "```xml\n<｜DSML｜calls>\n</｜DSML｜calls>\n```", "~~~\n<|DSML|tool_calls>\n~~~\n结论" })
        {
            var visible = new StringBuilder();
            var buffer = new AiReplyPresentation.ReplyBuffer(delta => visible.Append(delta));
            check(literal.All(ch => buffer.TryAppend(ch.ToString())) && buffer.TryFinish() &&
                visible.ToString() == literal && buffer.ToString() == literal && !AiReplyPresentation.HasToolMarkup(literal),
                "Preserve literal Markdown and comparisons across arbitrary delta boundaries");
        }
        foreach (string? raw in new string?[]
        {
            null, "", "[]", "null", "{", "{\"x\":1,\"x\":2}",
            """{"settings":{"option":1,"option":2}}""",
            """{"items":[{"x":1,"\u0078":2}]}""",
            """{"items":[{"value":"\uD800"}]}"""
        })
        {
            chat.RestoreHistory(baseline);
            int invoked = 0;
            bool rejected = false;
            try
            {
                await chat.SendUserMessageCoreAsync("do not retain", LauncherAiSettings.Defaults, new()
                {
                    OnToolPreambleAsync = (_, _) => throw new InvalidOperationException("Published invalid batch")
                }, (_, _, emit, _) =>
                {
                    if (invoked > 0)
                    {
                        emit(new(AiStreamEventKind.Done, FinishReason: "stop"));
                        return Task.CompletedTask;
                    }
                    emit(new(AiStreamEventKind.Delta, DeltaText: "draft"));
                    if (!chat.History.SequenceEqual(baseline)) throw new Exception("Pending prompt was published");
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("a", "read", "{}"), new("b", "read", raw ?? "{}")]));
                    if (raw is not null) emit(new(AiStreamEventKind.Done, FinishReason: "tool_calls"));
                    return Task.CompletedTask;
                }, (_, _, _) => { invoked++; return Task.FromResult((true, "{}", "ok")); }, default);
            }
            catch (AiApiException e) when (e.ErrorCode == (raw is null ? "stream_incomplete" : "invalid_tool_call"))
            { rejected = true; }
            check(rejected && invoked == 0 && chat.History.SequenceEqual(baseline),
                $"No partial batch or history changes on invalid arguments or missing done ({raw ?? "EOF"})");
        }
    }
}
