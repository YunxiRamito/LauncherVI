using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

internal static class AiReplyPresentation
{
    internal const string Open = "[[launcher-actions]]";
    internal const string Close = "[[/launcher-actions]]";
    internal const int TitleLimit = 80;
    internal const int BodyLimit = 1200;
    internal sealed record Part(string Text, string? Language = null);

    // Keep markers inside code examples literal, even when a real button follows the example.
    internal static int MetadataOffset(string text)
    {
        int offset = text.IndexOf(Open, StringComparison.Ordinal);
        if (offset < 0 || !text.Contains("```")) return offset;
        bool fenced = false;
        int start = 0;
        while (start <= offset)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(start, end - start).Trim();
            if (fenced ? line.SequenceEqual("```") : line.StartsWith("```")) fenced = !fenced;
            if (offset < end)
            {
                if (!fenced) return offset;
                offset = text.IndexOf(Open, end, StringComparison.Ordinal);
            }
            start = end + 1;
        }
        return -1;
    }

    // Strip metadata without swallowing a later paragraph (e.g. after a tool turn).
    // Only one complete, terminal block may contribute buttons.
    internal static string StripActions(string text, out string? payload)
    {
        payload = null;
        int start = MetadataOffset(text);
        if (start < 0) return text;
        int offset = start + Open.Length;
        int end = text.IndexOf(Close, offset, StringComparison.Ordinal);
        if (end < 0) return text[..start].TrimEnd();
        if (text.AsSpan(end + Close.Length).Trim().IsEmpty)
        {
            if (end - offset is > 0 and <= 4096) payload = text[offset..end];
            return text[..start].TrimEnd();
        }
        var body = new System.Text.StringBuilder(text[..start]);
        string rest = text[(end + Close.Length)..];
        while ((start = MetadataOffset(rest)) >= 0)
        {
            body.Append(rest.AsSpan(0, start));
            end = rest.IndexOf(Close, start + Open.Length, StringComparison.Ordinal);
            if (end < 0) return body.ToString().TrimEnd();
            rest = rest[(end + Close.Length)..];
        }
        return body.Append(rest).ToString().Trim();
    }

    internal static string Streaming(string text)
    {
        text = StripActions(text, out _);
        if (text.Length > 0)
        {
            int last = text.LastIndexOf('[', text.Length - 1, Math.Min(text.Length, Open.Length));
            if (last > 0 && text[last - 1] == '[') last--;
            if (last >= 0 && Open.AsSpan().StartsWith(text.AsSpan(last)) &&
                MetadataOffset(text[..last] + Open) >= 0) text = text[..last];
        }
        if (!text.Contains('\n')) return text;
        return string.Join("\n", Parts(text, detectPaths: false).Select(part => part.Text));
    }

    internal static IReadOnlyList<Part> Parts(string text, bool detectPaths = true)
    {
        var result = new List<Part>();
        var buffer = new List<string>();
        string? language = null;
        void Flush()
        {
            if (buffer.Count > 0) result.Add(new(string.Join("\n", buffer), language));
            buffer.Clear();
        }
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) && (language is null || line == "```"))
            {
                Flush();
                var hint = line[3..].Trim();
                language = language is not null ? null :
                    hint.Length <= 24 && hint.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '#' or '+') ? hint : "";
            }
            else if (language is not null) buffer.Add(raw);
            else if (line.Length != 0)
            {
                // Older replies may contain individually quoted long Windows paths.
                string path = line.Trim('`');
                if (detectPaths && path.Length >= 28 && !path.Contains('`') &&
                    (line.StartsWith('`') && line.EndsWith('`') || !path.Contains(' ')) &&
                    (path.StartsWith(@"...\") || path.StartsWith(@"…\") || path.StartsWith(@".\") ||
                     char.IsAsciiLetter(path[0]) && path[1..3] == @":\"))
                {
                    Flush();
                    result.Add(new(path, "path"));
                }
                else buffer.Add(raw);
            }
        }
        Flush();
        return result;
    }

    internal static bool KnownCommand(string command) =>
        command is "check-launcher-update" or "refresh-repositories" or "report-issue";

    internal static bool RequestsIssue(string prompt) => Regex.IsMatch(prompt,
        @"(?:上报|上報|提交|反馈|回報|提个|提個|新建|创建|建立)\s*(?:一个|一個|个|個)?\s*(?:issue|bug|问题|問題|故障)|(?:report|file|submit|open) (?:an? )?(?:issue|bug)|不具合を報告",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Draft(string summary)
    {
        string text = string.Join("\n", Parts(StripActions(summary, out _)).Where(p => p.Language is null).Select(p => p.Text));
        return Limit(SanitizeIssue(text).Replace("**", "").Replace("`", "").Trim(), BodyLimit);
    }

    // Native text layout applies the two-line limit for the user's DPI and font.
    // Keep the payload small, plain and free of fenced code, links and action metadata.
    internal static string NotificationPreview(string answer)
    {
        string prose = Regex.Replace(Draft(answer), @"(?m)^[ \t]*[>#*+\-]+[ \t]+", "",
            RegexOptions.NonBacktracking);
        prose = Regex.Replace(prose, @"\s+", " ").Trim();
        return prose.Length <= 160 ? prose : Limit(prose, 159).TrimEnd() + "…";
    }

    private static string SanitizeIssue(string text) => Regex.Replace(AiErrorContextFormatter.SanitizeText(text, 6000),
        @"(?i)(?:https?://|[a-z]:[\\/]|\\\\|/(?:home|Users)/)[^\r\n]*|[\w.+-]+@[\w.-]+|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?:gh[pousr]_|github_pat_)[\w-]+|(?:cookie|authorization)\s*[:=][^\r\n]*",
        "[…]", RegexOptions.NonBacktracking);

    internal static string Limit(string text, int max) => text.Length <= max ? text :
        text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    internal static Uri IssueUri(bool github, string title, string body)
    {
        string prefix = github ? "https://github.com/YunxiRamito/LauncherVI/issues/new?" :
            "https://vi.ramirinko.top/qa/#new?";
        return new Uri(prefix + "title=" + Uri.EscapeDataString(Limit(SanitizeIssue(title).ReplaceLineEndings(" "), TitleLimit)) +
            "&body=" + Uri.EscapeDataString(Limit(SanitizeIssue(body), BodyLimit)));
    }
}
