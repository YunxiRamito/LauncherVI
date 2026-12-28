using LauncherVI.Ai;

internal static class AiIssueDraftChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string version = "Launcher VI TEST";
        var header = AiIssueDraft.VersionHeader("1.1.0.2");
        var report = AiIssueDraft.Parse("现象：连接 192.0.2.10 失败", header)[0];
        foreach (bool github in new[] { true, false })
        {
            string edited = AiConversationStore.Scrub(report.Body + "\nLauncher VI 203.0.113.7", null);
            var uri = AiReplyPresentation.IssueUri(github, "测试 198.51.100.9", edited);
            string text = Uri.UnescapeDataString(uri.OriginalString);
            check(text.Contains("&body=Launcher VI v1.1.0.2\n现象：") &&
                  !text.Contains("192.0.2.10") && !text.Contains("203.0.113.7") && !text.Contains("198.51.100.9"),
                $"Issue form preserves the generated build and scrubs draft and edited IPs (GitHub={github})");
        }
        static IReadOnlyList<AiIssueDraft> Parse(string reply) =>
            AiIssueDraft.Parse(AiConversationStore.Scrub(reply, "test-private-key"), version);
        var drafts = Parse("""
            提一个吧，值得。先把这两件事分开。
            草稿可以这样写：
            **问题一：技能库列表读取不完整，且引用的技能缺失**
            现象：列表里缺少示例。
            复现：打开技能库。
            预期：显示全部示例。
            **问题二：官网公开数据接口返回空内容**
            - **现象**：返回为空。
            - **复现步骤**：
            1. 打开目录
            2. 点击刷新
            - **预期**：显示条目。
            点下面按钮会打开上报草稿。
            """);
        check(drafts.Count == 2 && drafts[0].Title == "技能库列表读取不完整，且引用的技能缺失" &&
            drafts[0].Body == version + "\n现象：列表里缺少示例。\n复现：打开技能库。\n预期：显示全部示例。",
            "Issue draft removes chat preamble and separates the actual title");
        check(drafts[1].Title == "官网公开数据接口返回空内容" &&
            drafts[1].Body == version + "\n现象：返回为空。\n复现步骤：\n1. 打开目录\n2. 点击刷新\n预期：显示条目。",
            "Independent drafts keep numbered reproduction steps and exclude the action prompt");
        drafts[0].Body = "first edit";
        drafts[1].Title = "second edit";
        check(drafts[0].Body == "first edit" && drafts[1].Title == "second edit" && drafts[1].Body.Contains("显示条目") &&
            drafts[0].Title.StartsWith("技能库"), "Switchable drafts retain independent in-memory edits");
        var untitled = Parse("我来帮你写。\n现象：无法刷新。\n预期：能刷新。").Single();
        check(untitled.Title == "" && untitled.Preview == "现象：无法刷新。" && untitled.Body.Contains("预期：能刷新。"),
            "No title is guessed from surrounding assistant text");
        var blank = Parse("提一个吧，值得。点下面的按钮。").Single();
        check(blank.Title == "" && blank.Body.Trim() == version, "No reliable content leaves a manual draft with only the version");
        var multi = Parse("### 問題１：無法重新整理\r\n現象：清單空白\r\n重現步驟：重新整理\r\n預期結果：可見清單\r\n" +
            "## Issue #2: Missing item\n**Actual behavior:** Empty list\nSteps to reproduce:\n- Reload\nExpected behavior: A row\n" +
            "タイトル：一覧の更新\n現象：空欄\n再現手順：再読込\n期待する動作：表示される");
        check(multi.Count == 3 && multi[0].Title == "無法重新整理" && multi[0].Body.Contains("預期結果") &&
            multi[1].Title == "Missing item" && multi[1].Body.Contains("- Reload") &&
            multi[2].Title == "一覧の更新" && multi[2].Body.Contains("期待する動作"),
            "Traditional Chinese, English and Japanese draft labels preserve their original wording");
        var bounded = Parse("标题：" + new string('a', 79) + "🐋\n现象：" + new string('b', 1400) +
            "\n问题二：第二个问题\n复现：测试\n预期：测试完成");
        check(bounded.Count == 2 && bounded[0].Title.Length == 79 && bounded[0].Body.Length == 1200 &&
            bounded[1].Title == "第二个问题", "Per-draft limits preserve later reports and UTF-16 pairs");
        var privateDraft = Parse("标题：联系人 person@example.invalid\n现象：test-private-key\n" +
            "```txt\n问题二：不应出现\n```\n复现：C:\\Users\\Private\\example\n预期：password=secret123\n" +
            "[[launcher-actions]]{\"actions\":[]}[[/launcher-actions]]").Single();
        check(!new[] { "person@", "Private", "test-private-key", "secret123", "launcher-actions", "不应出现" }
            .Any((privateDraft.Title + privateDraft.Preview + privateDraft.Body).Contains),
            "Draft title, picker preview and body exclude sensitive values, fenced examples and action payloads");
    }
}
