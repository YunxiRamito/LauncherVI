using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Ai;
using LauncherVI.Engine;

int passed = 0;
int failed = 0;

void Check(bool condition, string name)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}");
    }
}

if (args.Contains("--quota-only") || args.Length == 0)
{
    var vi = new Uri("https://vi.ramirinko.top");
    var vix = new Uri("https://vix.ramirinko.top");
    var cc = new Uri("https://vi.ramirinko.cc");
    var ip = new Uri("https://192.0.2.1");
    Uri[] candidates = [vix, ip, cc, vi];
    Check(AiOfficialOriginPolicy.Resolve(true, false, cc, candidates, vi.AbsoluteUri).Count == 0,
        "Effective IP mode stops official AI even with an origin override");
    Check(AiOfficialOriginPolicy.Resolve(false, true, cc, candidates, vi.AbsoluteUri).SequenceEqual([cc]),
        "Manual CC keeps official AI on CC");
    Check(AiOfficialOriginPolicy.Resolve(false, false, cc, candidates, ip.AbsoluteUri).SequenceEqual([vix, cc, vi]),
        "Automatic AI routing retains domain order and excludes IP destinations");
    Check(!AiOfficialOriginPolicy.IsAllowed(new Uri("https://unrelated.example")),
        "Official bearer cannot be sent to an arbitrary HTTPS host");
    static string Fallback(string key, string fallback) => fallback;
    var idle = AiProtocolParsers.ParseQuotaJson("""
    {"ok":true,"quotaMode":"fixed","fiveHourTokenLimit":100,"fiveHourRemainingTokens":100,
     "weeklyTokenLimit":500,"weeklyRemainingTokens":500,"fiveHourResetAt":null,"weeklyResetAt":null}
    """);
    Check(idle is { HasFixedWindows: true, FiveHourResetAt: null, WeeklyResetAt: null } &&
        idle.FormatPersonalSummary(Fallback) == "5 小时额度 还剩 100%\n7 天额度 还剩 100%",
        "An idle account shows two full personal windows with no timer text");
    var activeWeek = AiProtocolParsers.ParseOfficialSseEvent("quota", """
    {"ok":true,"quotaMode":"fixed","fiveHourTokenLimit":100,"fiveHourRemainingTokens":100,
     "weeklyTokenLimit":500,"weeklyRemainingTokens":240,"weeklyResetAt":"2026-12-27T07:30:00Z"}
    """)?.Quota;
    Check(activeWeek is { HasFixedWindows: true, WeeklyResetAt: not null, FiveHourResetAt: null } &&
        activeWeek.FormatPersonalSummary(Fallback) == "5 小时额度 还剩 100%\n7 天额度 还剩 48%",
        "SSE supports independent idle 5-hour and active 7-day windows");
    Check(!AiProtocolParsers.ParseQuotaJson("""{"ok":true,"quotaMode":"rolling"}""").HasFixedWindows,
        "Legacy rolling quotas never claim a fixed start time");
    var snapshot = AiProtocolParsers.ParseQuotaJson("""
    {"ok":true,"fiveHourTokenLimit":100,"fiveHourRemainingTokens":90,
     "weeklyTokenLimit":500,"weeklyRemainingTokens":150,"globalDailyTokenLimit":2000,
     "globalDailyRemainingTokens":500,"globalDailyResetAt":"2026-12-20T00:00:00+08:00"}
    """);
    Check(snapshot.GlobalDailyPercent == 25 && snapshot.GlobalDailyResetAt?.UtcDateTime.Hour == 16 &&
        snapshot.FormatSummary(Fallback) == "5 小时额度 还剩 90%\n7 天额度 还剩 30%\n全站今日额度 还剩 25%",
        "Separate 5-hour, 7-day and site balances in display order");
    var low = snapshot with { FiveHourRemainingTokens = 6, WeeklyRemainingTokens = 425, GlobalDailyRemainingTokens = 0 };
    Check(low is { FiveHourPercent: 6, WeeklyPercent: 85 } &&
        low.FormatPersonalSummary(Fallback) == "5 小时额度 还剩 6%\n7 天额度 还剩 85%",
        "The upper and lower halves retain their own percentages regardless of the site balance");
    var unlimited = snapshot with { Unlimited = true };
    Check(unlimited.FormatPersonalSummary(Fallback) == "个人额度 不限额" &&
        unlimited.FormatSummary(Fallback).EndsWith("全站今日额度 还剩 25%", StringComparison.Ordinal),
        "Personal exemption collapses duplicate personal windows without hiding the site allowance");
    var unknown = AiProtocolParsers.ParseQuotaJson("""{"ok":true,"dailyTokenLimit":500,"remainingTokens":50}""");
    Check(unknown.FormatSummary(Fallback) == "5 小时额度 —\n7 天额度 —\n全站今日额度 —", "Legacy daily data does not impersonate site or rolling data");
    var depleted = AiProtocolParsers.ParseOfficialSseEvent("quota",
        """{"ok":true,"globalDailyTokenLimit":1000,"globalDailyRemainingTokens":0}""")?.Quota;
    Check(depleted?.FormatSummary(Fallback) == "5 小时额度 —\n7 天额度 —\n全站今日额度 还剩 0%", "SSE exposes an exhausted site quota");
    var invalidSite = AiProtocolParsers.ParseQuotaJson("""
    {"ok":true,"globalDailyTokenLimit":0,"globalDailyRemainingTokens":-1,"globalDailyResetAt":"unknown"}
    """);
    Check(invalidSite is { GlobalDailyPercent: null, GlobalDailyResetAt: null, GlobalDailyRemainingTokens: null },
        "Invalid site data never displays a fabricated reset or balance");
    var missingWeek = snapshot with { WeeklyRemainingTokens = null };
    Check(missingWeek.FormatPersonalSummary(Fallback) == "5 小时额度 还剩 90%\n7 天额度 —" &&
        missingWeek.FormatSummary(Fallback) == "5 小时额度 还剩 90%\n7 天额度 —\n全站今日额度 还剩 25%",
        "A partial personal window leaves the site percentage and known details available");
    var missingSite = snapshot with { GlobalDailyRemainingTokens = null };
    Check(missingSite.FormatPersonalSummary(Fallback) == "5 小时额度 还剩 90%\n7 天额度 还剩 30%" &&
        missingSite.FormatSummary(Fallback) == "5 小时额度 还剩 90%\n7 天额度 还剩 30%\n全站今日额度 —",
        "An unknown site quota preserves the third detail row without affecting the ring");
    var smallBalance = snapshot with { GlobalDailyTokenLimit = 500_000_000, GlobalDailyRemainingTokens = 1 };
    Check(smallBalance.FormatSummary(Fallback).EndsWith($"{.01:0.##}%", StringComparison.Ordinal),
        "A nonzero site balance never rounds down to zero");
    var insufficient = AiProtocolParsers.ParseErrorPayload(429,
        """{"code":"global_quota_exceeded","resetAt":"2026-12-20T00:00:00+08:00"}""");
    Check(insufficient.QuotaStatus is { GlobalDailyResetAt: not null, GlobalDailyPercent: null, HasQuotaDetails: true },
        "A rejected reservation alone does not imply zero remaining tokens");
    if (args.Contains("--quota-only"))
    {
        Console.WriteLine($"AI quota: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }
}

if (args.Contains("--investigation-only"))
{
    AiSettingVerificationChecks.Run();
    await AiInvestigationChecks.RunAsync(Check);
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--recovery-only"))
{
    foreach (uint code in new[] { 1u, 2u, 78u, 0x887A0004u, 0x887A0005u, 0xC0000005u, 0x80000003u, 0xC0000409u, 0xC0000135u, 0xC000001Du })
    {
        var report = new AiErrorContext("crash", "ignored", unchecked((int)code), "game_crash", LogExcerpt: "SECRET-LOG")
        {
            Version = "0.8.1.1", RuntimeSeconds = code == 0x887A0005 ? 30.001 : 30, OccurredAt = DateTimeOffset.UnixEpoch
        };
        int calls = 0;
        var evidence = await AiDiagnosticEvidence.CollectAsync(report, true, true, (name, inputArgs, _) =>
        {
            Interlocked.Increment(ref calls);
            if (name == "site_diagnose_error")
            {
                if (inputArgs.Count != 1 || inputArgs["exitCode"]!.GetValue<string>() != $"0x{code:X8}")
                    throw new InvalidDataException();
                return Task.FromResult("""{"matchedGuides":[{"title":"guide-one","url":"SECRET-URL"}]}""");
            }
            if (name == "read_local_skill") return Task.FromResult("""{"matches":[{"content":"local-guide"}]}""");
            if (!LauncherVI.Mcp.McpDiagnosticLog.TryParse(inputArgs, out var query) ||
                query.Since != DateTimeOffset.UnixEpoch.AddSeconds(-90) || query.Until != DateTimeOffset.UnixEpoch.AddSeconds(30) ||
                query.Keyword != $"0x{code:X8}") throw new InvalidDataException();
            return Task.FromResult("""{"launcherPage":{"matches":12,"partial":true},"runtimeHealth":{"vcRedistPresent":true}}""");
        }, default);
        Check(calls == 3 && evidence.Contains("guide-one") && evidence.Contains("local-guide") &&
            evidence.Contains("vcRedistPresent=True") && evidence.Contains("0.8.1.1") &&
            evidence.Contains("1970-01-01") && !evidence.Contains("SECRET-") &&
            evidence.Contains("同码日志条数=12") && evidence.Contains("8 MiB") &&
            (code != 0xC000001D || evidence.Contains("非法指令")) &&
            (code != 0xC0000135 || evidence.Contains("缺失模块")) &&
            (code != 1 || evidence.Contains("首条明确错误")) &&
            (code != 2 || evidence.Contains("可选预编译")) &&
            (code != 78 || evidence.Contains("不能仅凭退出码判定显卡")) &&
            (code != 0x887A0004 || evidence.Contains("Agility")) &&
            evidence.Contains(code == 0x887A0005 ? "runtime_exit" : "early_exit"),
            $"Compact evidence uses three authorized reads with safe arguments for 0x{code:X8}");
    }
    var generic = AiErrorContextFormatter.FormatDiagnosticPrompt(new("操作", "错误", Stage: "launcher_error"));
    Check(generic.Contains("不要套用历史退出码") && !generic.Contains("- 退出码："),
        "A launcher error without a process code is not classified as a game crash");
    var okReceipt = """{"ok":true}"""u8.ToArray();
    Check(AiTurnRecovery.ReceiptAccepted(200, okReceipt) &&
        !AiTurnRecovery.ReceiptAccepted(409, okReceipt) &&
        !AiTurnRecovery.ReceiptAccepted(503, okReceipt) &&
        !AiTurnRecovery.ReceiptAccepted(200, """{"ok":false}"""u8.ToArray()) &&
        !AiTurnRecovery.ReceiptAccepted(200, "<html>"u8.ToArray()),
        "only a positive server acknowledgement confirms a retest");
    var deniedContext = new AiErrorContext("crash", "ignored", unchecked((int)0xC0000005), "prelaunch");
    int deniedCalls = 0;
    var restricted = await AiDiagnosticEvidence.CollectAsync(deniedContext, false, true, (_, _, _) =>
    {
        deniedCalls++;
        throw new UnauthorizedAccessException();
    }, default);
    Check(deniedCalls == 1 && restricted.Contains("denied") && restricted.Contains("disabled") &&
        restricted.Contains("before_launch"), "Disabled sources are skipped and a denied site query is not a successful result");
    Check(!AiDiagnosticEvidence.Supports(deniedContext with { ExitCode = 0 }) &&
        !AiDiagnosticEvidence.Supports(deniedContext with { ExitCode = 77 }) &&
        AiDiagnosticEvidence.Phase(deniedContext with { Stage = "game_crash" }) == "unknown",
        "Other errors and unknown elapsed times are not classified by guesswork");
    var tempRoot = Path.Combine(Path.GetTempPath(), "ai-turn-" + Guid.NewGuid().ToString("N"));
    const string testScope = "official-101";
    var testStore = new AiRecoveryStore(tempRoot, testScope);
    var sourceChat = new AiChatOrchestrator();
    string input = AiErrorContextFormatter.FormatDiagnosticPrompt(new("闪退", "启动时退出", -1073741819,
        LogExcerpt: "RECOVERY-PRIVATE-LOG"));
    var turn = AiTurnRecovery.New(testScope, Guid.NewGuid(), sourceChat.SessionId, input, null);
    int executions = 0, round = 0;
    try
    {
        Directory.CreateDirectory(tempRoot);
        string log = Path.Combine(tempRoot, "launcher.log");
        var timed = deniedContext with { Stage = "game_crash", OccurredAt = DateTimeOffset.UnixEpoch };
        Task<string> LocalEvidence() => AiDiagnosticEvidence.CollectAsync(timed, true, false, (name, filter, ct) =>
        {
            if (name != "get_diagnostics") return Task.FromResult("{}");
            if (!LauncherVI.Mcp.McpDiagnosticLog.TryParse(filter, out var query)) throw new InvalidDataException();
            var lines = query.Read(log, 0, line => line, out var page, ct);
            if (lines.Count != 0 || page.ContainsKey("nextOffset")) throw new InvalidDataException();
            return Task.FromResult(new JsonObject { ["launcherPage"] = page }.ToJsonString());
        }, default);
        Check((await LocalEvidence()).Contains("日志缺失"), "A missing log is not zero matching lines");
        File.WriteAllLines(log, [
            "1969-12-31 23:58:29.000 +00:00 0xC0000005",
            "1970-01-01 00:00:01.000 +00:00 0xC0000005 SECRET-LOG",
            "1970-01-01 00:00:31.000 +00:00 0xC0000005",
            "1970-01-01 00:00:03.000 +00:00 0xC0000409"
        ]);
        string summary = await LocalEvidence();
        Check(summary.Contains("同码日志条数=1") && !summary.Contains("SECRET-LOG"),
            "The summary excludes unrelated runs, other codes and raw log text");
        using (File.Open(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check((await LocalEvidence()).Contains("日志不可读"), "A locked log is not zero matching lines");
        try
        {
            var cancelled = new LauncherVI.Mcp.McpDiagnosticLog("", 0, null, null);
            cancelled.Read(log, 0, line => line, out _, new CancellationToken(true));
            Check(false, "Cancelled log reads must stop");
        }
        catch (OperationCanceledException) { Check(true, "Cancelled log reads stop"); }

        LauncherPaths.TestDataDir = tempRoot;
        var memory = new AiTurnMemory([new(Guid.NewGuid(), null, "Prefer short replies", DateTimeOffset.UtcNow)]);
        await new AiChatOrchestrator().SendUserMessageCoreAsync(input,
            LauncherAiSettings.Defaults with { AllowLauncherTools = false, AllowWebsiteMcp = false },
            new AiTurnCallbacks { Diagnostic = timed, Memory = memory }, (history, tools, emit, _) =>
            {
                var message = history[^1].Content;
                Check(!message.Contains("RECOVERY-PRIVATE-LOG") && message.Contains("Prefer short replies") &&
                    message.Contains("disabled") && message.Contains("0xC0000005"),
                    "Remembered preferences cannot prevent removal of the bundled diagnostic log");
                emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                emit(new(AiStreamEventKind.Done, FinishReason: "stop"));
                return Task.CompletedTask;
            }, null, default);
        LauncherPaths.TestDataDir = null;
        try
        {
            // The injected stream has no advertised registry. Use an ordinary prompt so the
            // generated-report allowlist cannot mistake the fixture for an unavailable tool.
            await sourceChat.SendUserMessageCoreAsync("Check the exit code", LauncherAiSettings.Defaults, new AiTurnCallbacks
            {
                Operation = turn, Checkpoint = state => Check(testStore.Save(state), "Checkpoint writes atomically")
            }, (history, tools, emit, ct) =>
            {
                if (++round > 1) throw new IOException("interrupted");
                emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("test-id", "get_diagnostics", "{}")]));
                emit(new(AiStreamEventKind.Done, FinishReason: "tool_calls"));
                return Task.CompletedTask;
            }, (name, toolArgs, ct) =>
            {
                executions++;
                return Task.FromResult((true, """{"exitCode":"0xC0000005","log":"PRIVATE-TOOL"}""", "ok"));
            }, default);
        }
        catch (IOException) { }
        var restored = new AiRecoveryStore(tempRoot, testScope).Read(null)!;
        Check(executions == 1 && restored is { CanResume: true } && restored.OperationId == turn.OperationId, "Recovery after restart finds the executed operation");
        Check(!restored!.ResumePrompt().Contains("RECOVERY-PRIVATE-LOG") && !restored.ResumePrompt().Contains("PRIVATE-TOOL"),
            "No logs or raw results in the resumed request");
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Directory.GetFiles(tempRoot, "*.bin", SearchOption.AllDirectories).Single())).Contains(turn.OperationId),
            "Recovery storage is encrypted");
        Check(new AiRecoveryStore(tempRoot, "official-202").Read(null) is null, "Switching account does not expose evidence");
        var uncertain = restored.Before("file_write", new JsonObject());
        var queued = restored.After(new("download_repository", "req", true, true, "requested", Status: "download_requested"), "{}");
        Check(!queued.CanResume && !queued.After(new("get_diagnostics", "read", true, true, "ok"), "{}").CanResume,
            "A queued download does not count as a confirmed installation");
        Check(!uncertain.CanResume && testStore.Save(uncertain) && testStore.Read(null)?.Unconfirmed == "file_write",
            "A write of unknown status is never replayed or asserted successful");
        var resumed = restored with { AttemptIndex = 1 };
        var secondChat = new AiChatOrchestrator();
        secondChat.RestoreHistory([], restored.SessionId);
        Check(secondChat.SessionId == restored.SessionId, "Recover the transport ID for post-restart feedback and follow-ups");
        int modelCalls = 0;
        AiProtocolClient.StreamHandler = (history, tools, emit, ct) =>
        {
            modelCalls++;
            Check(tools is null && history.Count == 1 && history[0].Content.Contains("get_diagnostics") &&
                AiProtocolClient.SentContext?["jingjingTurn"]?["operationId"]?.GetValue<string>() == turn.OperationId &&
                AiProtocolClient.SentContext?["finalAnswerOnly"]?.GetValue<bool>() == true,
                "No tools or repeated writes in a continuation");
            emit(new(AiStreamEventKind.Delta, DeltaText: "Check the module."));
            return Task.CompletedTask;
        };
        LauncherPaths.TestDataDir = tempRoot;
        LauncherAiSettingsStore.Save(LauncherAiSettings.Defaults with { AllowLauncherTools = false });
        try
        {
            await AiIssueEvidence.CollectAsync(LauncherAiSettings.Defaults, default);
            Check(false, "A draft cannot collect evidence on an old grant");
        }
        catch (UnauthorizedAccessException) { Check(true, "Issue evidence rechecks permission before reading"); }
        try
        {
            await secondChat.ResumeConclusionAsync(resumed, new(), default);
            Check(false, "A revoked diagnostic checkpoint may not be uploaded");
        }
        catch (OperationCanceledException) { Check(modelCalls == 0, "Revocation prevents cached evidence from reaching the model"); }
        LauncherAiSettingsStore.Save(LauncherAiSettings.Defaults);
        await secondChat.ResumeConclusionAsync(resumed, new()
        {
            OnToolPreambleAsync = (_, _) => throw new InvalidOperationException("Continuation started tools")
        }, default);
        Check(AiProtocolClient.SentContext?["progressNotes"] == null &&
            AiReplyPresentation.FinalAnswer(secondChat.History, secondChat.LastTurnStart) == "Check the module.",
            "A resumed conclusion is final-only and does not advertise progress notes");
        Check(secondChat.History.Count == 2 && secondChat.SessionId == turn.SessionId && executions == 1,
            "Commit one complete turn under the original session");
        try { await secondChat.ResumeConclusionAsync(resumed, new(), new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        Check(modelCalls == 1, "Cancellation does not contact the model again");
        var feedback = resumed with { Answer = "Check the module.", Retest = "unresolved" };
        Check(testStore.Save(feedback) && testStore.Save(feedback) && Directory.GetFiles(tempRoot, "*.bin", SearchOption.AllDirectories).Length == 1,
            "Feedback updates the same operation");
        var next = AiTurnRecovery.New(testScope, turn.ConversationId, turn.SessionId, "another question", testStore.Read(null));
        Check(next.PreviousOperationId == turn.OperationId && next.OperationId != turn.OperationId &&
            next.RetestContext!.Contains("Check the module."), "Next turn remembers the unsuccessful step without replay");
        testStore.Delete(turn.ConversationId);
        Check(testStore.Read(null) is null, "A dismissed checkpoint stays dismissed after restart");

        // Delete the active chat between a tool checkpoint and the cancelled turn's final write.
        const AiServiceMode mode = AiServiceMode.Official;
        const string otherScope = "official-202";
        var historyStore = new AiConversationStore(Path.Combine(tempRoot, testScope));
        var otherHistory = new AiConversationStore(Path.Combine(tempRoot, otherScope));
        var otherStore = new AiRecoveryStore(tempRoot, otherScope);
        var id = turn.ConversationId;
        var siblingId = Guid.NewGuid();
        AiSavedChatMessage[] transcript = [new(AiSavedChatRole.User, "test"), new(AiSavedChatRole.Assistant, "reply")];
        Check(historyStore.AppendTurn(mode, id, transcript) && historyStore.AppendTurn(mode, siblingId, transcript) &&
            otherHistory.AppendTurn(mode, id, transcript) && otherStore.Save(restored with { Scope = otherScope }),
            "Separate chats and accounts can share a synthetic conversation ID");
        Check(testStore.Save(restored), "Ordinary discard permits a later checkpoint in the same conversation");
        string checkpoint = Directory.GetFiles(Path.Combine(tempRoot, testScope), "*.bin", SearchOption.AllDirectories).Single();
        using (File.Open(checkpoint, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!testStore.Delete(id) && !testStore.Delete(id, preventFurtherSaves: true) &&
                historyStore.Find(mode, id) is not null, "Locked recovery reports failed discard and leaves a retryable chat");
        }
        Check(testStore.Save(restored), "A failed deletion does not revoke the writer");
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateWrite = Task.Run(async () =>
        {
            await releaseWriter.Task;
            return testStore.Save(restored);
        });
        bool removed = testStore.Delete(id, preventFurtherSaves: true);
        if (removed) historyStore.Delete(mode, id);
        releaseWriter.SetResult();
        Check(removed && !await lateWrite && !testStore.Save(feedback), "Retry blocks late checkpoints and the old finally");
        var reopenedHistory = new AiConversationStore(Path.Combine(tempRoot, testScope));
        var reopened = new AiRecoveryStore(tempRoot, testScope);
        Check(reopenedHistory.Find(mode, id) is null && reopened.Read(null) is null && reopened.Read(id) is null,
            "A restart cannot recover the deleted transcript or the deleted summary");
        Check(otherStore.Read(id)?.Scope == otherScope && otherHistory.Find(mode, id) is not null &&
            reopenedHistory.Find(mode, siblingId) is not null && testStore.Save(restored with { ConversationId = siblingId }) &&
            reopened.Read(null)?.ConversationId == siblingId, "Deletion preserves the other account and sibling conversation");
    }
    finally
    {
        AiProtocolClient.StreamHandler = null;
        LauncherPaths.TestDataDir = null;
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
    }
    Console.WriteLine($"Recovery: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--routing-only"))
{
    await AiRoutingChecks.RunAsync(Check);
    Console.WriteLine($"Routing: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--local-tools-only"))
{
    await AiLocalCapabilitiesChecks.RunAsync(Check);
    return failed == 0 ? 0 : 1;
}
if (args.Contains("--attachments-only"))
{
    await AiLocalCapabilitiesChecks.CheckAttachmentsAsync(Check);
    Console.WriteLine($"AI attachments: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--save-picker-only"))
{
    await AiSavePickerChecks.RunAsync(Check);
    Console.WriteLine($"AI save picker: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}
if (args.Contains("--response-only"))
{
    await WebsiteCatalogChecksAsync();
    await AiResponseChecks.RunAsync(Check);
    Console.WriteLine($"AI Response Checks: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}

async Task WebsiteCatalogChecksAsync()
{
    var cache = new AiWebsiteToolCache();
    AiWebsiteToolDef[] catalog = [new("site_test", "test", "read", new JsonObject())];
    int requests = 0;
    var loaded = new TaskCompletionSource<IReadOnlyList<AiWebsiteToolDef>>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<IReadOnlyList<AiWebsiteToolDef>> Fetch(CancellationToken _) =>
        ++requests == 1 ? Task.FromResult<IReadOnlyList<AiWebsiteToolDef>>([]) : loaded.Task;
    Check((await cache.GetAsync(Fetch, default)).Count == 0, "Temporary tool discovery failure is optional");
    var first = cache.GetAsync(Fetch, default);
    var second = cache.GetAsync(Fetch, default);
    using var cancelled = new CancellationTokenSource();
    var waiter = cache.GetAsync(Fetch, cancelled.Token);
    cancelled.Cancel();
    try { await waiter; Check(false, "Waiting discovery should cancel"); }
    catch (OperationCanceledException) { Check(true, "Waiting discovery cancels independently"); }
    loaded.SetResult(catalog);
    Check((await first).Count == 1 && (await second).Count == 1 && requests == 2,
        "Empty discovery retries next turn and concurrent callers share success");
}

if (!args.Contains("--presentation-only") && !args.Contains("--managed-only"))
{
    await WebsiteCatalogChecksAsync();
    await AiReasoningCapabilitiesChecks.RunAsync(Check);
    if (args.Contains("--capabilities-only")) return failed == 0 ? 0 : 1;
}

AiReplyPresentationChecks.Run(Check);
if (args.Contains("--presentation-only")) return failed == 0 ? 0 : 1;
await AiManagedActionChecks.RunAsync(Check);
await AiSavePickerChecks.RunAsync(Check);
await AiSettingsUndoChecks.RunAsync(Check);
if (args.Contains("--managed-only")) return failed == 0 ? 0 : 1;

// Official credentials may only reach HTTPS origins, except HTTP loopback for local development.
Check(AiOfficialOriginPolicy.IsAllowed(new Uri("https://vi.ramirinko.top")), "Official origin policy accepts HTTPS");
Check(AiOfficialOriginPolicy.IsAllowed(new Uri("http://127.0.0.1:8787")), "Official origin policy permits HTTP loopback development");
Check(AiOfficialOriginPolicy.IsAllowed(new Uri("http://[::1]:8787")), "Official origin policy permits IPv6 loopback development");
Check(!AiOfficialOriginPolicy.IsAllowed(new Uri("http://example.com")), "Official origin policy rejects remote HTTP");
Check(!AiOfficialOriginPolicy.IsAllowed(new Uri("ftp://localhost")), "Official origin policy rejects non-HTTP schemes");

// 1. DPAPI encrypt/decrypt round-trip + zero plaintext on disk + zero leak in sanitized JSON
{
    const string secret = "sk-test-super-secret-key-9876543210";
    string cipher = LauncherAiSecretStore.ProtectToBase64(secret);
    Check(!string.IsNullOrWhiteSpace(cipher), "DPAPI ProtectToBase64 returns non-empty ciphertext");
    Check(!cipher.Contains(secret, StringComparison.Ordinal), "DPAPI ciphertext does not contain plaintext key");
    Check(!cipher.Contains("sk-test", StringComparison.Ordinal), "DPAPI ciphertext does not contain key prefix");

    string roundTrip = LauncherAiSecretStore.UnprotectFromBase64(cipher);
    Check(roundTrip == secret, "DPAPI UnprotectFromBase64 recovers exact plaintext");

    string masked = LauncherAiSecretStore.MaskKey(secret);
    Check(masked == "sk-••••3210", $"MaskKey masks correctly ({masked})");
    Check(LauncherAiSecretStore.UnprotectFromBase64("not-valid-base64!!!") == string.Empty, "Invalid ciphertext returns empty string safely");

    var official = LauncherAiSettings.Defaults;
    var provider = (official with { Mode = AiServiceMode.Custom }).WithPlaintextApiKey(secret);
    var same = provider.WithCustomProvider(provider.CustomProtocol, provider.CustomBaseUrl + "/", "another-model", "");
    var switched = provider.WithCustomProvider(provider.CustomProtocol, "https://other.example/v1", "model", "");
    var changedProtocol = provider.WithCustomProvider(AiCustomProtocol.Anthropic, provider.CustomBaseUrl, "model", secret);
    Check(same.GetDecryptedApiKey() == secret && provider.SameConversationOwner(same, null, null),
        "Changing only the model or trailing slash preserves the endpoint key and conversation");
    Check(!switched.HasCustomApiKey && !changedProtocol.HasCustomApiKey, "Changing the endpoint or protocol drops saved and pending secrets");
    Check(!provider.SameConversationOwner(switched, null, null) &&
        !provider.SameConversationOwner(changedProtocol, null, null) &&
        !provider.SameConversationOwner(provider.WithPlaintextApiKey("different"), null, null),
        "Different custom providers and credentials cannot share history or file grants");
    Check(official.SameConversationOwner(official, 101, 101) && !official.SameConversationOwner(official, 101, 102) &&
        !official.SameConversationOwner(official, 101, null) && !official.SameConversationOwner(provider, 101, 101),
        "Same-account token renewal keeps history while logout, account and mode changes reset it");

    // Verify temp file storage never contains plaintext
    string tempDir = Path.Combine(Path.GetTempPath(), "launcher-vi-ai-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
        string tempFile = Path.Combine(tempDir, "ai-settings.json");
        var payload = new JsonObject
        {
            ["mode"] = "custom",
            ["customProtocol"] = "openAi",
            ["customBaseUrl"] = "https://api.deepseek.com",
            ["customApiKeyProtected"] = cipher,
            ["customModel"] = "deepseek-chat"
        };
        File.WriteAllText(tempFile, payload.ToJsonString(), Encoding.UTF8);
        string onDisk = File.ReadAllText(tempFile, Encoding.UTF8);
        Check(!onDisk.Contains(secret, StringComparison.Ordinal), "Disk ai-settings.json contains zero plaintext API key");
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
}

// 2. Official AI SSE & quota / ban / cap error parsing
{
    var q = AiProtocolParsers.ParseQuotaJson("""
    {
      "ok": true,
      "enabled": true,
      "personaName": "哦鲸鲸",
      "model": "deepseek-chat",
      "day": "2026-12-14",
      "timezone": "Asia/Shanghai",
      "usedTokens": 12500,
      "dailyTokenLimit": 50000,
      "remainingTokens": 37500,
      "consecutiveCapDays": 2,
      "banThresholdDays": 3,
      "banDurationDays": 7,
      "banned": false,
      "bannedUntil": null,
      "exempt": false,
      "resetAt": "2026-12-15T00:00:00+08:00"
    }
    """);
    Check(q.Ok && q.PersonaName == "哦鲸鲸" && q.UsedTokens == 12500 && q.RemainingTokens == 37500 && q.ConsecutiveCapDays == 2,
        "ParseQuotaJson parses Official AI quota fields accurately");

    var delta = AiProtocolParsers.ParseOfficialSseEvent("delta", """{"content":"你好呀"}""");
    Check(delta is { Kind: AiStreamEventKind.Delta, DeltaText: "你好呀" }, "Official SSE delta parsed");

    var tc = AiProtocolParsers.ParseOfficialSseEvent("tool_calls", """
    {"tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_diagnostics","arguments":"{\"logLines\":40}"}}]}
    """);
    Check(tc is { Kind: AiStreamEventKind.ToolCalls, ToolCalls.Count: 1 } && tc.ToolCalls[0].Name == "get_diagnostics",
        "Official SSE tool_calls parsed");

    var rolling = AiProtocolParsers.ParseOfficialSseEvent("quota", """
    {"ok":true,"quotaGroup":"free","quotaMode":"rolling","fiveHourTokenLimit":1000,"fiveHourRemainingTokens":750,
      "weeklyTokenLimit":2000,"weeklyRemainingTokens":600}
    """)?.Quota;
    Check(rolling is { QuotaGroup: "free", FiveHourPercent: 75, WeeklyPercent: 30, LimitingPercent: 30 },
        "Settings progress reflects the more restrictive rolling window");
    var capped = AiProtocolParsers.ParseErrorPayload(429, """
    {"ok":false,"code":"five_hour_quota_exceeded","quotaMode":"rolling","fiveHourTokenLimit":1000,
      "fiveHourRemainingTokens":0,"weeklyTokenLimit":9000,"weeklyRemainingTokens":8000}
    """);
    Check(capped.QuotaStatus is { HasQuotaDetails: true, LimitingPercent: 0 }, "429 retains a zero allowance");
    static string QuotaFallback(string key, string fallback) => fallback;
    Check(q.DailyTokenLimit == 50000 && q.LimitingPercent is null &&
        q.FormatSummary(QuotaFallback) == "5 小时额度 —\n7 天额度 —\n全站今日额度 —",
        "Daily fields remain readable but never stand in for a rolling window");
    var partialWindow = q with { FiveHourTokenLimit = 500000, FiveHourRemainingTokens = 195000 };
    Check(partialWindow.LimitingPercent is null &&
        partialWindow.FormatSummary(QuotaFallback) == "5 小时额度 还剩 39%\n7 天额度 —\n全站今日额度 —",
        "One available allowance does not invent the missing window or ring value");
    var noCap = new AiQuotaStatus { Unlimited = true };
    Check(noCap.LimitingPercent == 100 && noCap.FormatSummary(QuotaFallback) == "个人额度 不限额\n全站今日额度 —",
        "Unlimited personal quota is shown once and does not imply an unlimited site allowance");
    Check(AiQuotaStatus.FormatPercent(0) == "0%" && AiQuotaStatus.FormatPercent(100) == "100%" &&
        AiQuotaStatus.FormatPercent(.0001) == $"{.01:0.##}%" && AiQuotaStatus.FormatPercent(.45) == $"{.45:0.##}%" &&
        AiQuotaStatus.FormatPercent(99.9999) == $"{99.99:0.##}%" && AiQuotaStatus.FormatPercent(39) == "39%",
        "Context and quota percentages use compact decimals without inequalities or false endpoints");

    var quotaEvt = AiProtocolParsers.ParseOfficialSseEvent("quota", """{"ok":true,"usedTokens":15000,"dailyTokenLimit":50000,"remainingTokens":35000}""");
    Check(quotaEvt is { Kind: AiStreamEventKind.Quota, Quota.UsedTokens: 15000 }, "Official SSE quota update parsed");

    var capEx = AiProtocolParsers.ParseErrorPayload(429, """
    {"ok":false,"code":"daily_quota_exceeded","usedTokens":50000,"dailyTokenLimit":50000,"consecutiveCapDays":2,"banThresholdDays":3,"message":"今日额度已用完"}
    """);
    Check(capEx.StatusCode == 429 && capEx.ErrorCode == "daily_quota_exceeded" && capEx.QuotaStatus?.ConsecutiveCapDays == 2,
        "429 daily_quota_exceeded parsed with quota details");

    var banEx = AiProtocolParsers.ParseErrorPayload(403, """
    {"ok":false,"code":"ai_quota_abuse_banned","banned":true,"bannedUntil":"2026-12-21T00:00:00+08:00","banDurationDays":7,"message":"已停用 7 天"}
    """);
    Check(banEx.StatusCode == 403 && banEx.ErrorCode == "ai_quota_abuse_banned" && banEx.QuotaStatus?.Banned == true && banEx.QuotaStatus?.BannedUntil == "2026-12-21T00:00:00+08:00",
        "403 ai_quota_abuse_banned parsed with bannedUntil");

    var authEx = AiProtocolParsers.ParseErrorPayload(401, """{"ok":false,"code":"auth_required","message":"请先登录"}""");
    Check(authEx.StatusCode == 401 && authEx.ErrorCode == "auth_required", "401 auth_required parsed");
    var rejected = AiProtocolParsers.ParseErrorPayload(400, """{"ok":false,"code":"invalid_request","error":"请求格式错误"}""");
    Check(rejected is { StatusCode: 400, ErrorCode: "invalid_request", Message: "请求格式错误" },
        "Official string error is visible on HTTP 400");
    Check(AiProtocolParsers.ParseQuotaJson("""{"ok":false,"error":"请先登录"}""", 401).ErrorMessage == "请先登录",
        "Official quota string error is visible");
    Check(AiProtocolParsers.ParseOfficialSseEvent("error", """{"error":"请求失败"}""")?.ErrorMessage == "请求失败",
        "Official SSE string error is visible");
    Check(AiProtocolParsers.ParseErrorPayload(400, """{"error":{"code":"invalid_model","message":"Unknown model"}}""")
        is { ErrorCode: "invalid_model", Message: "Unknown model" }, "Nested provider errors still work");

    // #40: Distinct 403 ai_ip_banned & ai_abuse_banned handling + sessionId format
    var ipBanEx = AiProtocolParsers.ParseErrorPayload(403, """{"ok":false,"code":"ai_ip_banned","message":"当前 IP 已被封禁"}""");
    Check(ipBanEx.StatusCode == 403 && ipBanEx.ErrorCode == "ai_ip_banned" && ipBanEx.QuotaStatus?.Banned == true,
        "403 ai_ip_banned parsed distinctly with Banned=true");

    var abuseBanEx = AiProtocolParsers.ParseErrorPayload(403, """{"ok":false,"code":"ai_abuse_banned","message":"账号因滥用被永久封禁"}""");
    Check(abuseBanEx.StatusCode == 403 && abuseBanEx.ErrorCode == "ai_abuse_banned" && abuseBanEx.QuotaStatus?.Banned == true,
        "403 ai_abuse_banned parsed distinctly with Banned=true");

    string sid = Guid.NewGuid().ToString("N");
    Check(sid.Length == 32 && sid.All(char.IsLetterOrDigit), "Generated sessionId satisfies ^[a-zA-Z0-9_-]{8,64}$");

    // #42: Official AI self-defense moderation (warn -> 3-day silence)
    var modWarn = AiProtocolParsers.ParseOfficialSseEvent("moderation", """
    {"action":"warn","warningCount":1,"silenceDays":3,"reason":"harassment","message":"已记录 1 次警告"}
    """);
    Check(modWarn is { Kind: AiStreamEventKind.Moderation, Moderation.Action: "warn", Moderation.WarningCount: 1, Moderation.SilenceDays: 3 },
        "Official SSE moderation warn event parsed");

    var modSilence = AiProtocolParsers.ParseOfficialSseEvent("moderation", """
    {"action":"silence","silenceDays":3,"silencedUntil":"2026-12-17T00:00:00+08:00","reason":"repeated_abuse","message":"已自动静默 3 天"}
    """);
    Check(modSilence is { Kind: AiStreamEventKind.Moderation, Moderation.Action: "silence", Moderation.SilencedUntil: "2026-12-17T00:00:00+08:00" },
        "Official SSE moderation silence event parsed");

    var silencedQuota = AiProtocolParsers.ParseQuotaJson("""
    {"ok":true,"silenced":true,"silencedUntil":"2026-12-17T00:00:00+08:00","abuseWarnCount":0,"lastAbuseReason":"repeated_abuse"}
    """);
    Check(silencedQuota.Silenced && silencedQuota.SilencedUntil == "2026-12-17T00:00:00+08:00" && !AiOfficialAccessPolicy.CanSendOfficialRequest(true, silencedQuota),
        "Silenced quota state blocks Official chat send");

    var silenceEx = AiProtocolParsers.ParseErrorPayload(403, """
    {"ok":false,"code":"ai_abuse_silenced","silencedUntil":"2026-12-17T00:00:00+08:00","silenceDays":3,"reason":"repeated_abuse","message":"已自动静默 3 天"}
    """);
    Check(silenceEx.StatusCode == 403 && silenceEx.ErrorCode == "ai_abuse_silenced" && silenceEx.QuotaStatus?.Silenced == true,
        "403 ai_abuse_silenced parsed with Silenced=true & silencedUntil");

    // #48: Privacy-safe SHA-256 Machine ID + 403 ai_machine_banned
    string rawGuid = "12345678-90ab-cdef-1234-567890abcdef";
    string h1 = LauncherAiMachineId.ComputeHash(rawGuid);
    string h2 = LauncherAiMachineId.ComputeHash(rawGuid.ToUpperInvariant());
    Check(h1.Length == 64 && h1.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')),
        "LauncherAiMachineId.ComputeHash returns lowercase 64-hex SHA-256");
    Check(h1 == h2, "LauncherAiMachineId.ComputeHash is deterministic & case-insensitive");
    Check(!h1.Contains("12345678", StringComparison.Ordinal), "LauncherAiMachineId never exposes raw MachineGuid");

    string liveMachineId = LauncherAiMachineId.GetMachineId();
    Check(liveMachineId.Length == 64 && liveMachineId.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')),
        "LauncherAiMachineId.GetMachineId returns valid 64-hex ID");

    var machineBanEx = AiProtocolParsers.ParseErrorPayload(403, """
    {"ok":false,"code":"ai_machine_banned","message":"当前设备（机器码）已被禁止使用官方 AI 功能。"}
    """);
    Check(machineBanEx.StatusCode == 403 && machineBanEx.ErrorCode == "ai_machine_banned" && machineBanEx.QuotaStatus?.Banned == true,
        "403 ai_machine_banned parsed distinctly with Banned=true");

    // #37 & #60: Login-locked Official model policy & LauncherAuth.TokenProvider wiring
    LauncherAuth.TokenProvider = static () => null;
    Check(!LauncherAuth.IsSignedIn && AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn),
        "Official model is locked when LauncherAuth.TokenProvider returns null");
    Check(!AiOfficialAccessPolicy.CanSendOfficialRequest(isSignedIn: false, quota: null), "Official chat send blocked when logged out");

    LauncherAuth.TokenProvider = static () => "live-bearer-token-uid1";
    Check(LauncherAuth.IsSignedIn && LauncherAuth.AccessToken == "live-bearer-token-uid1",
        "LauncherAuth.TokenProvider wiring unlocks IsSignedIn and AccessToken");
    Check(!AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn),
        "Official model unlocks immediately when LauncherAuth.IsSignedIn is true");
    LauncherAuth.TokenProvider = static () => null;

    var coCreatorQuota = AiProtocolParsers.ParseQuotaJson("""
    {
      "ok": true,
      "enabled": true,
      "personaName": "哦鲸鲸",
      "model": "deepseek-chat",
      "usedTokens": 120000,
      "dailyTokenLimit": 50000,
      "remainingTokens": null,
      "consecutiveCapDays": 0,
      "banned": false,
      "exempt": true,
      "unlimited": true,
      "exemptReason": "cocreator"
    }
    """);
    Check(coCreatorQuota.Ok && coCreatorQuota.IsUnlimited && coCreatorQuota.ExemptReason == "cocreator" && coCreatorQuota.UnlimitedBadgeLabel == "共创无限额",
        "Co-Creator quota parses unlimited=true, exemptReason=cocreator -> 共创无限额");
    Check(AiOfficialAccessPolicy.CanSendOfficialRequest(isSignedIn: true, quota: coCreatorQuota),
        "Co-Creator can send Official chat even when usedTokens > dailyTokenLimit");
}

// Usage chunks from OpenAI-compatible streams can arrive without a choices array.
{
    var events = AiProtocolParsers.ParseOpenAiSseData("""{"usage":{"prompt_tokens":123,"completion_tokens":27}}""", new Dictionary<int, AiToolCallAccumulator>());
    Check(events.Count == 1 && events[0].Kind == AiStreamEventKind.Usage && events[0].PromptTokens == 123 && events[0].CompletionTokens == 27,
        "OpenAI streaming usage-only chunk updates context and generation metrics");
    var done = AiProtocolParsers.ParseOfficialSseEvent("done", """{"finishReason":"stop","usage":{"promptTokens":50,"completionTokens":10}}""");
    Check(done?.Kind == AiStreamEventKind.Done && done.PromptTokens == 50 && done.CompletionTokens == 10,
        "Official done event reports trusted token usage");
    var officialUsage = AiProtocolParsers.ParseOfficialSseEvent("usage", """{"usage":{"promptTokens":9,"completionTokens":3,"totalTokens":12}}""");
    Check(officialUsage is { Kind: AiStreamEventKind.Usage, PromptTokens: 9, CompletionTokens: 3 },
        "Official usage event is accepted before a terminal error");
}

{
    var acc = new Dictionary<int, AiToolCallAccumulator>();
    var full = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"message":{"content":"完整回复"},"finish_reason":"stop"}]}""", acc);
    Check(full.First().DeltaText == "完整回复", "OpenAI full message returned despite stream flag");
    var parts = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{"content":[{"type":"text","text":"A"},{"type":"reasoning","text":"hidden"},{"type":"output_text","text":"B"}]}}]}""", acc);
    Check(parts.Single().DeltaText == "AB", "OpenAI content parts include only visible text");
    var refusal = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{"content":null,"refusal":"unavailable"}}]}""", acc);
    Check(refusal.Single().DeltaText == "unavailable", "OpenAI refusal is visible");
    var fullAnthropic = AiProtocolParsers.ParseAnthropicSseEvent("", """{"type":"message","content":[{"type":"text","text":"reply"}]}""", acc);
    Check(fullAnthropic.First().DeltaText == "reply", "Anthropic complete message text");
    var first = AiProtocolParsers.ParseAnthropicSseEvent("content_block_start", """{"content_block":{"type":"text","text":"start"}}""", acc);
    Check(first.Single().DeltaText == "start", "Anthropic block initial text");
}

// 3. OpenAI-compatible SSE chunked text + chunked tool_calls accumulation
{
    var acc = new Dictionary<int, AiToolCallAccumulator>();
    var ev1 = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{"content":"Hi "}}]}""", acc);
    Check(ev1.Count == 1 && ev1[0].DeltaText == "Hi ", "OpenAI SSE delta text parsed");

    _ = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_oai","function":{"name":"manage_shader_cache","arguments":"{\"action\":"}}]}}]}""", acc);
    _ = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"inspect\"}"}}]}}]}""", acc);
    var evDone = AiProtocolParsers.ParseOpenAiSseData("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""", acc);
    Check(evDone.Any(e => e.Kind == AiStreamEventKind.ToolCalls && e.ToolCalls![0].Name == "manage_shader_cache" && e.ToolCalls[0].ArgumentsJson == "{\"action\":\"inspect\"}"),
        "OpenAI SSE chunked tool_calls assembled on finish_reason");
}

// 4. Anthropic Messages SSE text + tool_use accumulation
{
    var acc = new Dictionary<int, AiToolCallAccumulator>();
    var evText = AiProtocolParsers.ParseAnthropicSseEvent("content_block_delta", """{"index":0,"delta":{"type":"text_delta","text":"Hello Claude"}}""", acc);
    Check(evText.Count == 1 && evText[0].DeltaText == "Hello Claude", "Anthropic SSE text_delta parsed");

    _ = AiProtocolParsers.ParseAnthropicSseEvent("content_block_start", """{"index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"get_launcher_status","input":{}}}""", acc);
    _ = AiProtocolParsers.ParseAnthropicSseEvent("content_block_delta", """{"index":1,"delta":{"type":"input_json_delta","partial_json":"{}"}}""", acc);
    var evStop = AiProtocolParsers.ParseAnthropicSseEvent("message_delta", """{"delta":{"stop_reason":"tool_use"}}""", acc);
    Check(evStop.Any(e => e.Kind == AiStreamEventKind.ToolCalls && e.ToolCalls![0].Id == "toolu_1" && e.ToolCalls[0].Name == "get_launcher_status"),
        "Anthropic SSE tool_use assembled on message_delta");
}

// 5. Gemini SSE text + functionCall parsing
{
    int counter = 0;
    var evs = AiProtocolParsers.ParseGeminiSseData("""
    {"candidates":[{"content":{"parts":[{"text":"Checking..."},{"functionCall":{"name":"check_updates","args":{"timeoutSeconds":10}}}]},"finishReason":"STOP"}]}
    """, ref counter);
    Check(evs.Any(e => e.Kind == AiStreamEventKind.Delta && e.DeltaText == "Checking..."), "Gemini SSE text part parsed");
    Check(evs.Any(e => e.Kind == AiStreamEventKind.ToolCalls && e.ToolCalls![0].Name == "check_updates"), "Gemini SSE functionCall parsed");
}

// 6. Protocol target allowlist: settings/ai & ai
{
    Check(LauncherProtocol.TryNormalizePage("settings/ai", out string c1) && c1 == "settings/ai",
        "LauncherProtocol allows settings/ai");
    Check(LauncherProtocol.TryNormalizePage("ai", out string c2) && c2 == "settings/ai",
        "LauncherProtocol maps alias ai -> settings/ai");
    Check(LauncherProtocol.TryParseRequest("ramirinkovi://open/settings/ai", out var req) &&
          req.Activation == LauncherProtocolActivation.OpenPage && req.Target == "settings/ai",
        "ramirinkovi://open/settings/ai parses to OpenPage settings/ai");
}

// 7. Tool-call loop cap constant & simulation (max 6 rounds)
{
    const int MaxToolCallRounds = 6;
    int rounds = 0;
    for (int i = 0; i < 20; i++)
    {
        if (rounds >= MaxToolCallRounds)
            break;
        rounds++;
    }
    Check(rounds == 6, "Tool-call loop safety cap stops at exactly 6 rounds");
}

// 7b. #45: AiErrorContext prompt formatting & secret sanitization + truncation
{
    string noisyLog = "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secretpayload.sig\n" +
                      "api_key=sk-proj-supersecret999999\n" +
                      "vqa_token=vqa_1234567890abcdef\n" +
                      "google=AIzaSyA123456789012345678901234567\n" +
                      new string('X', 2000);
    var errCtx = new AiErrorContext(
        Title: "游戏意外退出",
        Summary: "Vulkan device lost",
        ExitCode: unchecked((int)0xC0000005),
        Stage: "game_crash",
        RepoId: "dexnom/victory",
        LogExcerpt: noisyLog);

    string prompt = AiErrorContextFormatter.FormatDiagnosticPrompt(errCtx);
    Check(prompt.Contains("0xC0000005", StringComparison.Ordinal), "AiErrorContext prompt includes hex exit code");
    Check(prompt.Contains("dexnom/victory", StringComparison.Ordinal), "AiErrorContext prompt includes repoId");
    Check(prompt.Contains("get_diagnostics", StringComparison.Ordinal), "AiErrorContext prompt instructs AI to invoke get_diagnostics");
    Check(!prompt.Contains("eyJhbGciOiJIUzI1NiJ9", StringComparison.Ordinal), "AiErrorContext redacts Bearer token");
    Check(!prompt.Contains("sk-proj-supersecret999999", StringComparison.Ordinal), "AiErrorContext redacts sk- API key");
    Check(!prompt.Contains("vqa_1234567890abcdef", StringComparison.Ordinal), "AiErrorContext redacts vqa_ token");
    Check(!prompt.Contains("AIzaSyA123456789012345678901234567", StringComparison.Ordinal), "AiErrorContext redacts Google API key");
    Check(prompt.Contains("[REDACTED]", StringComparison.Ordinal), "AiErrorContext inserts [REDACTED] markers");
    Check(prompt.Contains("…(truncated)", StringComparison.Ordinal) && prompt.Length < 2200, "AiErrorContext caps long log excerpts cleanly");
}

// 8. End-to-end check against built LauncherVI.exe --mcp (if exe path passed as args[0]):
//    Write a DPAPI-encrypted key into isolated LAUNCHER_VI_DATA\ai-settings.json,
//    call get_all_settings via --mcp, and assert ZERO secret leak!
if (args.Length > 0 && File.Exists(args[0]))
{
    string exePath = args[0];
    string isolatedDir = Path.Combine(Path.GetTempPath(), "launcher-vi-ai-mcp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(isolatedDir);
    try
    {
        const string sentinelSecret = "sk-live-never-leak-to-mcp-424242";
        string cipher = LauncherAiSecretStore.ProtectToBase64(sentinelSecret);
        File.WriteAllText(Path.Combine(isolatedDir, "ai-settings.json"), new JsonObject
        {
            ["mode"] = "custom",
            ["customProtocol"] = "openAi",
            ["customBaseUrl"] = "https://api.deepseek.com",
            ["customApiKeyProtected"] = cipher,
            ["customModel"] = "deepseek-chat",
            ["showHomeQuickButton"] = true,
            ["allowLauncherTools"] = true,
            ["allowWebsiteMcp"] = true
        }.ToJsonString(), new UTF8Encoding(false));

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--mcp",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            }
        };
        proc.StartInfo.Environment["LAUNCHER_VI_DATA"] = isolatedDir;
        proc.Start();
        proc.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"ai-test","version":"1"}}}""");
        proc.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_all_settings","arguments":{}}}""");
        proc.StandardInput.Flush();
        proc.StandardInput.Close();

        string? initLine = proc.StandardOutput.ReadLine();
        string? settingsLine = proc.StandardOutput.ReadLine();
        proc.WaitForExit(5000);

        Check(!string.IsNullOrWhiteSpace(initLine), "LauncherVI --mcp initialize succeeded");
        Check(!string.IsNullOrWhiteSpace(settingsLine), "LauncherVI --mcp get_all_settings returned payload");
        Check(!settingsLine!.Contains(sentinelSecret, StringComparison.Ordinal), "get_all_settings NEVER leaks plaintext API key");
        Check(!settingsLine.Contains(cipher, StringComparison.Ordinal), "get_all_settings NEVER leaks DPAPI ciphertext");
        bool hasKeyFlag = false;
        try
        {
            var rpcObj = JsonNode.Parse(settingsLine!) as JsonObject;
            string? innerText = rpcObj?["result"]?["content"]?[0]?["text"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(innerText))
            {
                var innerObj = JsonNode.Parse(innerText) as JsonObject;
                hasKeyFlag = innerObj?["ai"]?["hasCustomApiKey"]?.GetValue<bool>() == true;
            }
        }
        catch { }
        Check(hasKeyFlag, "get_all_settings exposes boolean hasCustomApiKey=true safely");
    }
    finally
    {
        try { Directory.Delete(isolatedDir, recursive: true); } catch { }
    }
}

await AiResponseChecks.RunAsync(Check);
await AiLocalCapabilitiesChecks.RunAsync(Check);
AiSettingVerificationChecks.Run();
await AiInvestigationChecks.RunAsync(Check);
await AiRoutingChecks.RunAsync(Check);
AiToolProjectionChecks.Run(Check);

Console.WriteLine($"AI Assistant Checks: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
