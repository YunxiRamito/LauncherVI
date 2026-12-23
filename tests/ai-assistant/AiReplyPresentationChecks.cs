using LauncherVI.Ai;
using System.Text.Json.Nodes;

internal static class AiReplyPresentationChecks
{
    internal static void Run(Action<bool, string> check)
    {
        AiIssueDraftChecks.Run(check);
        CheckComposer(check);
        check(AiActivityTopic.ForPrompt("还有吗？", [new() { Content = "存档备份" }, new() { Role = "assistant", Content = "工具" },
            new() { Content = "继续" }]) == "aiTopicSaves" && AiActivityTopic.ForPrompt("还有吗") == "aiTopicContinue" &&
            AiActivityTopic.ForPrompt("帮我上报问题") == "aiTopicIssue", "Short follow-ups keep the last user topic in the same conversation");
        check(AiActivityTopic.ForPrompt("检查着色器缓存") == "aiTopicShader" &&
            AiActivityTopic.ForPrompt("GPU 负载") == "aiTopicFps" &&
            AiActivityTopic.ForPrompt("我的私人内容") == "aiTopicGeneral", "Live summary uses only defined topics");
        string report = AiDiagnosticReport.Compose(
            JsonNode.Parse("""{"primaryGpu":{"model":"Test GPU","serial":"secret1"}}""")!,
            JsonNode.Parse("""{"launcherLogTail":["Disk C:\\Users\\hidden\\test.txt","token=fake-secret"],"shaderCache":{"totalBytes":123}}""")!,
            JsonNode.Parse("""{"activeRepoLaunchParams":{"fps":60,"extraArgs":["secret2"]},"connection":{"proxyHost":"secret3"}}""")!,
            "0.3.5");
        check(report.Contains("Test GPU") && report.Contains("123") && report.Contains("60") &&
            !report.Contains("secret") && !report.Contains("hidden"), "Diagnostic export omits private paths, keys, arguments, proxy and serial numbers");
        const string code = "  command\n\n    value = 1\n";
        string sample = "Intro\n\n```ini\n" + code + "\n```\nEnd";
        var parts = AiReplyPresentation.Parts(sample);
        check(parts.Count == 3 && parts[0].Text == "Intro" && parts[1].Language == "ini" &&
              parts[1].Text == code && parts[2].Text == "End", "Code copy retains indentation and blank lines, excluding fences");
        check(AiReplyPresentation.Streaming("a\n\nb") == "a\nb", "Compact paragraphs in streaming replies");
        check(AiReplyPresentation.Parts("`C:\\Games and Mods\\Vi\\settings.json`").Single().Language == "path", "Long quoted paths are copyable");
        const string json = """{"actions":[{"type":"command","target":"report-issue"}]}""";
        const string marker = AiReplyPresentation.Open + json + AiReplyPresentation.Close;
        string literal = "```text\n" + marker + "\n```";
        check(AiReplyPresentation.StripActions(literal + "\n" + marker, out var payload) == literal && payload == json,
            "A fenced action stays literal alongside a real button");
        check(AiReplyPresentation.StripActions("First\n" + marker + "\nLast", out payload).EndsWith("Last") && payload is null,
            "A non-terminal marker cannot hide later prose or add buttons");
        check(AiReplyPresentation.StripActions("OK" + AiReplyPresentation.Open + new string('a', 4097) + AiReplyPresentation.Close, out payload) == "OK" &&
              payload is null, "Oversized metadata cannot add a button");
        for (int length = 1; length < marker.Length; ++length)
        {
            if (AiReplyPresentation.Streaming("OK" + marker[..length]) != "OK")
                throw new Exception($"Leaked streaming marker at prefix {length}");
        }
        check(AiReplyPresentation.Streaming("```text\n[[launch").EndsWith("[[launch"), "Code keeps incomplete marker examples");
        check(AiReplyPresentation.KnownCommand("report-issue") && AiReplyPresentation.KnownCommand("check-launcher-update")
              && AiReplyPresentation.KnownCommand("refresh-repositories") && !AiReplyPresentation.KnownCommand("run")
              && !AiReplyPresentation.KnownCommand("https://example.org"), "Only the three named commands are supported");
        check(AiReplyPresentation.RequestsIssue("帮我上报一个问题") && AiReplyPresentation.RequestsIssue("report a bug")
              && !AiReplyPresentation.RequestsIssue("hello"), "Issue button follows a reporting request");
        string raw = "Observed\n" + literal + "\nC:\\Users\\private\\example\naccess_token=supersecret\nreal-key\n" +
                     "person@example.com\n192.168.1.2\nghp_exposed\nCookie: secret-cookie\nExpected";
        string summary = AiReplyPresentation.Draft(AiConversationStore.Scrub(raw, "real-key"));
        check(summary.StartsWith("Observed") && summary.EndsWith("Expected") &&
              !new[] { "launcher-actions", "private", "supersecret", "real-key", "person@", "192.168", "ghp_", "secret-cookie" }.Any(summary.Contains),
              "Issue summary keeps prose and redacts sensitive data");
        string preview = AiReplyPresentation.NotificationPreview("## **检查完成**\n\n- 可以启动。\n" + literal + "\n" + marker);
        check(preview == "检查完成 可以启动。", "AI preview keeps plain prose without code, line breaks or actions");
        check(AiReplyPresentation.NotificationPreview(literal + "\n" + marker).Length == 0,
            "An answer containing only code or actions falls back to the localized notice");
        check(AiReplyPresentation.NotificationPreview(new string('a', 158) + "🐋b") == new string('a', 158) + "…",
            "Bounded AI preview never splits a surrogate pair");
        check(!new[] { "private", "supersecret", "person@", "192.168", "ghp_", "secret-cookie" }
            .Any(AiReplyPresentation.NotificationPreview(raw).Contains), "AI preview omits paths and known secrets");
        var git = AiReplyPresentation.IssueUri(true, "A & β", "a\nb&submit=yes");
        check(git.Scheme == "https" && git.Host == "github.com" && git.AbsolutePath == "/YunxiRamito/LauncherVI/issues/new" &&
              git.Query.Contains("%26") && !git.Query.Contains("&submit=") && git.Fragment == "", "GitHub uses an encoded prefilled form");
        var site = AiReplyPresentation.IssueUri(false, new string('a', 79) + "🐋", new string('b', 1201));
        check(site.Host == "vi.ramirinko.top" && site.AbsolutePath == "/qa/" && site.Query == "" &&
              site.Fragment == "#new?title=" + new string('a', 79) + "&body=" + new string('b', 1200),
              "QA uses a bounded local fragment without splitting a surrogate pair");
        var redacted = AiReplyPresentation.IssueUri(false, "Changed", "password=supersecret");
        check(!redacted.OriginalString.Contains("supersecret"), "Recheck edited text before preparing the URL");
    }

    private static void CheckComposer(Action<bool, string> check)
    {
        var file = new AiComposerAttachment("demo.txt", "text/plain", [65], false);
        var send = new AiComposerSubmission("first ", 10, 2, 5, [file]);
        check(send.StillCurrent(2, [file]) && send.OwnsDraft("first ", 10), "Unchanged submission can clear its input");
        check(!send.OwnsDraft("second", 11) && !send.OwnsDraft("first ", 12) && !send.OwnsDraft("changed", 10),
            "Typing and editing back during preparation protect the current input");
        check(!send.StillCurrent(3, [file]) && (send with { Drawer = 7 }).StillCurrent(2, [file]),
            "A changed conversation invalidates a submission while drawer animation alone does not");
        check(!send.StillCurrent(2, []) && !send.StillCurrent(2, [file with { }]),
            "Removing or replacing a pending attachment revokes its use");
        check(AiComposerSubmission.CanDiagnose(false, false, false, false, false, false),
            "An idle empty conversation allows one-click diagnosis");
        check(!AiComposerSubmission.CanDiagnose(false, false, true, false, false, false) &&
            !AiComposerSubmission.CanDiagnose(false, false, false, false, true, true),
            "An existing draft or conversation needs an explicit diagnostic action");
        check(!AiComposerSubmission.CanDiagnose(true, true, false, false, true, true) &&
            !AiComposerSubmission.CanDiagnose(true, false, false, true, false, false) &&
            !AiComposerSubmission.CanDiagnose(true, false, false, false, true, false),
            "Resume cannot cancel a turn, send attached files, or destroy unsaved history");
        check(AiComposerSubmission.CanDiagnose(true, false, true, false, true, true),
            "Explicit diagnosis can leave a saved chat without consuming the draft");
        var preview = new AiStreamPreview();
        check(!preview.Append(""), "An empty delta never schedules a preview");
        var follow = new AiTranscriptFollow();
        follow.ViewChanged(240, 240);
        follow.ViewChanged(240, 480);
        check(follow.Following, "Growing text alone keeps automatic following active");
        follow.ViewChanged(170, 480);
        follow.ViewChanged(170, 880);
        follow.ViewChanged(260, 880);
        check(!follow.Following, "Reading earlier text suspends following even after more text arrives");
        follow.ViewChanged(875, 880);
        check(follow.Following, "Returning to the bottom resumes following");
        follow.ViewChanged(600, 880);
        check(!follow.Following && new AiTranscriptFollow().Following, "Sending or switching starts a fresh scroll state");
        int renders = 0;
        Parallel.For(0, 512, _ => { if (preview.Append("a")) Interlocked.Increment(ref renders); });
        check(renders == 1 && preview.Snapshot() == new string('a', 512),
            "A burst schedules one render without dropping deltas");
        check(preview.Append("b") && preview.Snapshot() == new string('a', 512) + "b",
            "A subsequent burst includes the final tail before the next render");
    }
}
