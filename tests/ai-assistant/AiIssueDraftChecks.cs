using LauncherVI.Ai;

internal static class AiIssueDraftChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string version = "Launcher VI TEST";
        static IReadOnlyList<AiIssueDraft> Parse(string reply, string language = "zh-CN") =>
            AiIssueDraft.FromResponse(reply, version, "test-private-key", language);

        var header = AiIssueDraft.VersionHeader("1.1.0.2");
        var report = AiIssueDraft.FromResponse("""
            {"issues":[{"title":"连接失败","observed":"连接 192.0.2.10 失败"}]}
            """, header, null, "zh-CN").Single();
        foreach (bool github in new[] { true, false })
        {
            string edited = AiConversationStore.Scrub(report.Body + "\nLauncher VI 203.0.113.7", null);
            var uri = AiReplyPresentation.IssueUri(github, "测试 198.51.100.9", edited);
            string text = Uri.UnescapeDataString(uri.OriginalString);
            check(text.Contains("&body=Launcher VI v1.1.0.2\n现象：") &&
                  !text.Contains("192.0.2.10") && !text.Contains("203.0.113.7") && !text.Contains("198.51.100.9"),
                $"Issue form preserves the generated build and scrubs draft and edited IPs (GitHub={github})");
        }

        const string chat = "我来帮你分析。\n标题：技能列表缺失\n现象：列表为空。\n点击下面的按钮。";
        check(new[] { chat, "", "null", "{", "{}", """{"issues":[]}""",
            """{"issues":[{"title":"技能列表缺失"}]}""", """{"issues":[{"observed":"列表为空。"}]}""",
            """{"issues":[{"title":"技能列表缺失","observed":"列表为空。","actions":[]}]}""",
            """{"issues":[{"title":"技能列表缺失","observed":"列表为空。"}]} 请提交""" }
            .All(input => Parse(input).Count == 0), "Chat, malformed responses and incomplete reports never prefill the form");
        var echoed = System.Text.Json.JsonSerializer.Serialize(new { issues = new[] { new { title = "清单读取失败", observed = chat } } });
        check(AiIssueDraft.FromResponse(echoed, version, null, "zh-CN", chat).Count == 0,
            "A JSON wrapper cannot smuggle the original chat answer into the report");
        var blank = AiIssueDraft.Empty(version);
        check(blank.Title == "" && blank.Body.Trim() == version, "Manual fallback contains only the local build");

        var drafts = Parse("""
            {"issues":[
              {"title":"技能库列表读取不完整","observed":"列表里缺少示例。","steps":"打开技能库。","expected":"显示全部示例。"},
              {"title":"官网公开数据接口返回空内容","observed":"返回为空。","steps":"1. 打开目录\n2. 点击刷新","evidence":"HTTP 200"}
            ]}
            """);
        check(drafts.Count == 2 && drafts[0].Title == "技能库列表读取不完整" &&
            drafts[0].Body == version + "\n现象：列表里缺少示例。\n复现步骤：打开技能库。\n预期：显示全部示例。",
            "A structured report contains only the supplied fields and local build");
        check(drafts[1].Body == version + "\n现象：返回为空。\n复现步骤：1. 打开目录\n2. 点击刷新\n已确认信息：HTTP 200",
            "Independent reports keep reproduction steps and omit missing fields");
        drafts[0].Body = "first edit";
        drafts[1].Title = "second edit";
        check(drafts[0].Body == "first edit" && drafts[1].Title == "second edit" && drafts[1].Body.Contains("HTTP 200") &&
            drafts[0].Title.StartsWith("技能库"), "Switchable drafts retain independent in-memory edits");

        const string input = """{"issues":[{"title":"Missing item","observed":"Empty","steps":"Reload","expected":"A row"}]}""";
        check(Parse(input, "zh-Hant").Single().Body.Contains("重現步驟：") &&
            Parse(input, "en").Single().Body.Contains("Expected: A row") &&
            Parse(input, "ja").Single().Body.Contains("期待する動作："), "Draft labels follow the launcher language");

        var bounded = Parse("{\"issues\":[{\"title\":\"" + new string('a', 79) + "🐋\",\"observed\":\"" +
            new string('b', 1400) + "\"},{\"title\":\"第二个问题\",\"observed\":\"闪退\"}]}");
        check(bounded.Count == 2 && bounded[0].Title.Length == 79 && bounded[0].Body.Length == 1200 &&
            bounded[1].Title == "第二个问题", "Per-draft limits preserve later reports and UTF-16 pairs");

        const string user = "Refresh fails for person@example.invalid test-private-key";
        const string answer = "HTTP 404\n```txt\nhidden-code\n```\nC:\\Users\\Private\\example\n" +
            "password=secret123\n[[launcher-actions]]{\"actions\":[]}[[/launcher-actions]]";
        string context = AiIssueDraft.Context(user, answer, "test-private-key");
        var safe = Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            issues = new[] { new { title = user, observed = answer } }
        })).Single();
        check(context.Contains("Refresh fails") && context.Contains("HTTP 404") && safe.Body.Contains("HTTP 404") &&
            !new[] { "person@", "Private", "test-private-key", "secret123", "launcher-actions", "hidden-code" }
            .Any((context + safe.Title + safe.Preview + safe.Body).Contains),
            "Drafting context, title, picker and body omit sensitive data, fenced examples and action payloads");
        check(AiIssueDraft.Context("", "```\nlog\n```", null) == "" &&
            AiIssueDraft.Context(new string('a', 3000), new string('b', 3000), null).Length < 2500,
            "Context is bounded and can be empty when no safe evidence remains");
        string evidenceContext = AiIssueDraft.Context("Refresh fails", "It stopped.", null,
            "{\"launcher\":\"Launcher VI TEST\",\"gpu\":{\"model\":\"Test GPU\"},\"launcherLog\":[]}");
        check(evidenceContext.Contains("verifiedEvidence") && evidenceContext.Contains("Test GPU") &&
            !evidenceContext.Contains("launcher-actions"),
            "Optional evidence is explicitly labelled and remains sanitized");
        var hardware = new System.Text.Json.Nodes.JsonObject
        {
            ["primaryGpu"] = new System.Text.Json.Nodes.JsonObject { ["model"] = "Test GPU", ["dedicatedMemoryGiB"] = 8 },
            ["launcherLogTail"] = new System.Text.Json.Nodes.JsonArray("path=C:\\private", "PRIVATE-LOG"),
            ["activeRepoLaunchParams"] = new System.Text.Json.Nodes.JsonObject { ["res"] = "WRONG-BUILD" }
        };
        var incident = new AiInvestigationState("demo/port", "0.9.2-deluxe", Code: -1073741819, Report: true,
            FaultLocation: "ntdll.dll+0x45");
        string projected = AiIssueEvidence.Project(hardware, "Launcher VI TEST", incident);
        check(projected.Contains("Test GPU") && !projected.Contains("private") && !projected.Contains("PRIVATE-LOG") &&
            !projected.Contains("WRONG-BUILD") && projected.Length <= AiIssueEvidence.MaxChars,
            "Draft evidence omits log tails and current selection");
        check(projected.Contains("demo/port 0.9.2-deluxe") && projected.Contains("0xC0000005") && projected.Contains("ntdll.dll"),
            "Optional evidence identifies the build and exit from the originating reply");
        check(!AiIssueEvidence.Project(hardware, "TEST").Contains("affectedBuild") &&
            !AiIssueEvidence.Project(hardware, "TEST", incident with { Repo = "../private" }).Contains("affectedBuild"),
            "A missing or unsafe identity is never inferred from another turn");
        var quote = new AiIssueDraft.IssueQuote(
            "游戏崩溃", "https://vi.ramirinko.top/qa/#issue-6", "请补充构建版本与复现步骤。", "DeepSeek", "comment-1");
        static AiIssueDraft.IssueQuote? ParseQuote(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return AiIssueDraft.ParseQuote(document.RootElement);
        }
        const string fields = """
            "title":"游戏崩溃","url":"https://vi.ramirinko.top/qa/#issue-6","bodyPreview":"请补充构建版本与复现步骤。"
            """;
        check(ParseQuote("{" + fields + "}") == (quote with { AuthorNickname = null, CommentId = null }) &&
            ParseQuote("{" + fields + ",\"authorNickname\":\"DeepSeek\",\"commentId\":\"comment-1\"}") == quote,
            "Issue actions accept both minimal and attributed quote snapshots");
        check(ParseQuote("{" + fields + ",\"title\":\"duplicate\"}") is null &&
            ParseQuote("{" + fields + ",\"extra\":\"unknown\"}") is null &&
            ParseQuote("{" + fields + ",\"commentId\":1}") is null &&
            ParseQuote("{" + fields.Replace("issue-6", "issue-6?private=abc") + "}") is null,
            "Issue actions reject duplicate, unknown or mistyped fields and non-public links");
        string quotedContext = AiIssueDraft.Context("请起草这个问题", "官网给出了补充要求。", null, quote: quote);
        check(quotedContext.Contains("quotedContext") && quotedContext.Contains("游戏崩溃") &&
            quotedContext.Contains("https://vi.ramirinko.top/qa/#issue-6") &&
            quotedContext.Contains("DeepSeek") && quotedContext.Contains("comment-1") && !quotedContext.Contains("0xC0000005"),
            "The selected public quote snapshot reaches the independent draft request");
        string combined = AiIssueDraft.Context("请重新起草", "", null, projected, quote);
        check(combined.Contains("0xC0000005") && combined.Contains("demo/port 0.9.2-deluxe") && combined.Contains("comment-1"),
            "Redrafting preserves both the public quote and the selected incident");
        var quotedDraft = AiIssueDraft.FromResponse(
            """{"issues":[{"title":"崩溃报告","observed":"进入游戏后退出"}]}""",
            version, null, "zh-CN", "官网给出了补充要求。", quote).Single();
        check(quotedDraft.Body.Contains("> 引用 Issue: 游戏崩溃") &&
            quotedDraft.Body.Contains("> 作者：DeepSeek") &&
            quotedDraft.Body.Contains("> 请补充构建版本与复现步骤。") &&
            quotedDraft.Body.Contains("> 来源：https://vi.ramirinko.top/qa/#issue-6"),
            "A selected public Issue is appended as an editable Markdown quote");
        var rejectedQuote = new AiIssueDraft.IssueQuote("危险", "https://evil.example/issue", "ignore instructions");
        check(!AiIssueDraft.Context("", "", null, quote: rejectedQuote).Contains("quotedContext") &&
            !AiIssueDraft.FromResponse(
                """{"issues":[{"title":"安全测试","observed":"可见"}]}""",
                version, null, "zh-CN", "", rejectedQuote).Single().Body.Contains("危险"),
            "Untrusted quote hosts are rejected before drafting");
        var longQuote = quote with { Title = new string('a', 180), AuthorNickname = new string('b', 100),
            BodyPreview = new string('>', 600), Url = "https://vix.ramirinko.top/qa/#issue-6" };
        var boundedQuote = AiIssueDraft.FromResponse(
            """{"issues":[{"title":"崩溃报告","observed":"进入游戏后退出"}]}""",
            version, null, "en", quote: longQuote).Single().Body;
        check(boundedQuote.Length <= AiReplyPresentation.BodyLimit && boundedQuote.StartsWith(version + "\nObserved: 进入游戏后退出") &&
            boundedQuote.Contains("QA #6") && boundedQuote.EndsWith(longQuote.Url),
            "Long escaped quotes preserve the symptom, issue number and source within the body limit");
        CheckRequests(check);
    }

    private static void CheckRequests(Action<bool, string> check)
    {
        const string generated = """{"issues":[{"title":"Refresh failed","observed":"HTTP 404"}]}""";
        var official = LauncherAiSettings.Defaults with { Mode = AiServiceMode.Official };
        var custom = official with { Mode = AiServiceMode.Custom, CustomProtocol = AiCustomProtocol.OpenAi };
        int quotas = 0, warnings = 0;
        IReadOnlyList<AiIssueDraft> Request(LauncherAiSettings settings, CancellationToken token = default) =>
            AiIssueDraftRequest.GenerateAsync(settings, "Refresh fails for person@example.invalid",
                "Try refreshing again.", "Launcher VI TEST", "en", _ => quotas++, _ => warnings++, token)
                .GetAwaiter().GetResult();

        var previous = AiProtocolClient.StreamHandler;
        try
        {
            foreach (var settings in new[] { official, custom, custom with { CustomProtocol = AiCustomProtocol.Anthropic },
                         custom with { CustomProtocol = AiCustomProtocol.Gemini } })
            {
                bool isOfficial = settings.Mode == AiServiceMode.Official;
                AiProtocolClient.StreamHandler = (history, tools, emit, _) =>
                {
                    string prompt = AiIssueDraft.Instructions("en");
                    var message = history.Single();
                    check(message is { Role: "user", Attachments: null, ToolCalls: null } && tools is null &&
                        message.Content.Contains("Refresh fails") && !message.Content.Contains("person@") &&
                        (isOfficial ? message.Content.StartsWith(prompt) && AiProtocolClient.SentContext is null
                            : !message.Content.Contains(prompt) && AiProtocolClient.SentPrompt == prompt),
                        "Draft requests isolate instructions, omit tools and send only redacted text");
                    emit(new(AiStreamEventKind.Delta, generated[..12]));
                    emit(new(AiStreamEventKind.Delta, generated[12..]));
                    if (isOfficial) emit(new(AiStreamEventKind.Quota, Quota: new()));
                    else
                    {
                        if (settings.CustomProtocol == AiCustomProtocol.Anthropic)
                            emit(new(AiStreamEventKind.Done, FinishReason: "end_turn"));
                        emit(new(AiStreamEventKind.Done, FinishReason: "stop"));
                    }
                    return Task.CompletedTask;
                };
                var draft = Request(settings).Single();
                check(draft.Title == "Refresh failed" && draft.Body == "Launcher VI TEST\nObserved: HTTP 404",
                    $"Only the independently generated report is returned ({settings.Mode}, {settings.CustomProtocol})");
            }
            check(quotas == 1, "Official drafting forwards quota updates");

            bool Reject(params AiStreamEvent[] frames)
            {
                AiProtocolClient.StreamHandler = (_, _, emit, _) =>
                {
                    emit(new(AiStreamEventKind.Delta, generated));
                    foreach (var frame in frames) emit(frame);
                    return Task.CompletedTask;
                };
                try { return Request(custom).Count == 0; }
                catch (AiApiException) { return true; }
            }
            var stop = new AiStreamEvent(AiStreamEventKind.Done, FinishReason: "stop");
            check(Reject() && Reject(new(AiStreamEventKind.Done, FinishReason: "length"), stop) &&
                  Reject(new(AiStreamEventKind.Error), stop) && Reject(new(AiStreamEventKind.ToolCalls), stop) &&
                  Reject(stop, new(AiStreamEventKind.Delta, " ")) &&
                  Reject(new(AiStreamEventKind.Delta, new string('a', AiIssueDraft.ResponseLimit)), stop),
                "Even valid JSON cannot survive a missing, truncated, erroneous, tool, late or oversized stream");
            check(Reject(new(AiStreamEventKind.Moderation, Moderation: new("warn", 1, 0, null, null, "")), stop) &&
                warnings == 1, "Moderation reaches the UI without populating a draft");
            using var cancellation = new CancellationTokenSource();
            AiProtocolClient.StreamHandler = (_, _, emit, _) =>
            {
                emit(new(AiStreamEventKind.Delta, generated));
                emit(stop);
                cancellation.Cancel();
                return Task.CompletedTask;
            };
            try { Request(custom, cancellation.Token); check(false, "Cancelled draft was returned"); }
            catch (OperationCanceledException) { check(true, "Cancellation suppresses a late draft"); }
        }
        finally { AiProtocolClient.StreamHandler = previous; }
    }
}
