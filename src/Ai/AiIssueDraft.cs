using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

// Keep the editable text in the dialog only. Never derive the title from an
// arbitrary first sentence or mix the fields of separate reports.
internal sealed class AiIssueDraft
{
    // Prefix the local version so the final IPv4 scrub can stay strict for user text.
    internal static string VersionHeader(string displayVersion) => $"Launcher VI v{displayVersion}";

    internal string Title { get; set; }
    internal string Body { get; set; }
    internal string Preview { get; }

    private AiIssueDraft(string version, string title, List<string> fields)
    {
        Title = AiReplyPresentation.Limit(AiReplyPresentation.Draft(title), AiReplyPresentation.TitleLimit);
        string description = AiReplyPresentation.Draft(string.Join("\n", fields));
        Body = AiReplyPresentation.Limit(version + "\n" + description, AiReplyPresentation.BodyLimit);
        string preview = Title.Length > 0 ? Title : description.Split('\n', 2)[0];
        Preview = preview.Length > 32 ? AiReplyPresentation.Limit(preview, 32) + "…" : preview;
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string Number = @"[#＃]?\s*[0-9０-９一二三四五六七八九十]+";
    private const string Issue = @"(?:问题|問題|不具合|issue|bug)";
    private static readonly Regex Heading = new(
        @"^(?:(?:标题|標題|件名|タイトル|title|" + Issue + @"(?:\s*" + Number + @")?)\s*[:：、\-–—]\s*(?<title>.*)|" +
        Issue + @"\s*" + Number + @")$", Options);
    private static readonly Regex Field = new(
        @"^(?:(?<observed>现象|現象|问题描述|問題描述|实际(?:行为|结果)|實際(?:行為|結果)|症状|実際の(?:動作|結果)|" +
        @"(?:actual|observed)(?: behavior| behaviour| result)?|symptoms?)|" +
        @"复现(?:步骤|方法)?|復現(?:步驟|方法)?|重現(?:步驟|方法)?|再現(?:手順|方法)|steps(?: to reproduce)?|repro(?:duction)?(?: steps)?|" +
        @"预期(?:行为|结果)?|預期(?:行為|結果)?|期待(?:する|される)(?:動作|結果)|expected(?: behavior| behaviour| result)?)" +
        @"\s*(?:[:：]\s*(?<value>.*))?$", Options);
    private static readonly Regex ListPrefix = new(@"^(?:[-*•+]\s+|\d+[.、)）]\s*)", Options);

    internal static IReadOnlyList<AiIssueDraft> Parse(string scrubbed, string version)
    {
        var drafts = new List<AiIssueDraft>();
        var fields = new List<string>();
        string title = "";
        bool seenObserved = false, inField = false, needsValue = false;
        void Finish()
        {
            if (title.Length > 0 || fields.Count > 0)
                drafts.Add(new AiIssueDraft(version, title, fields));
            fields.Clear();
            title = "";
            seenObserved = inField = needsValue = false;
        }

        // Split before applying the per-body length limit, so a long first report
        // cannot swallow a later one. Exclude code and action payloads as before.
        var parts = AiReplyPresentation.Parts(AiReplyPresentation.StripActions(scrubbed, out _));
        foreach (var part in parts)
        {
            if (part.Language != null) continue;
            foreach (var raw in part.Text.Split('\n'))
            {
                string line = raw.Trim().TrimStart('#', '>', ' ').Replace("**", "").Replace("`", "").Trim();
                string label = ListPrefix.Replace(line, "", 1);
                var heading = Heading.Match(label);
                if (heading.Success)
                {
                    Finish();
                    title = heading.Groups["title"].Value.Trim();
                    continue;
                }
                var field = Field.Match(label);
                if (field.Success)
                {
                    bool observed = field.Groups["observed"].Success;
                    if (observed && seenObserved) Finish();
                    seenObserved |= observed;
                    fields.Add(label);
                    inField = true;
                    needsValue = field.Groups["value"].Value.Length == 0;
                }
                else if (inField && (needsValue || label != line))
                {
                    fields.Add(line);
                    needsValue = false;
                }
                else inField = false;
            }
        }
        Finish();
        if (drafts.Count == 0) drafts.Add(new AiIssueDraft(version, "", fields));
        return drafts;
    }
}
