using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// Search the already allowlisted, immutable in-memory Skill. Offsets refer to the original
// UTF-16 source, just like read_local_skill pagination, even on Windows CRLF checkouts.
internal static class AiSkillSearch
{
    internal static (bool Ok, string ResultJson, string Summary) Find(string text, JsonObject args)
    {
        bool section = args.ContainsKey("section");
        if (section && args.ContainsKey("query") || args[section ? "section" : "query"] is not JsonValue value ||
            !value.TryGetValue<string>(out var query) || string.IsNullOrWhiteSpace(query) ||
            query.Length > 80 || query.Any(char.IsControl) || args.ContainsKey("offset"))
            return (false, """{"ok":false,"error":"invalid_skill_search"}""", "Invalid Skill search");
        query = query.Trim();
        var hits = new JsonArray();
        int heading = 0;
        bool more = false, code = false;
        for (int pos = 0; pos < text.Length;)
        {
            int nl = text.IndexOf('\n', pos);
            int end = nl < 0 ? text.Length : nl;
            var line = text.AsSpan(pos, end - pos).TrimEnd();
            if (line.StartsWith("```") || line.StartsWith("~~~")) code = !code;
            int level = code ? 0 : HeadingLevel(line);
            if (level > 0) heading = pos;
            int found = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (!section || level > 0))
            {
                if (hits.Count == (section ? 1 : 4)) { more = true; break; }
                int start = section ? pos : Math.Max(pos, pos + found - 180);
                if (char.IsLowSurrogate(text[start]) && start > pos) start--;
                int stop = section ? SectionEnd(text, end + 1, level) : end;
                int until = Math.Min(stop, start + (section ? 3000 : 640));
                if (until < text.Length && char.IsLowSurrogate(text[until])) until--;
                hits.Add(new JsonObject
                {
                    ["offset"] = start, ["headingOffset"] = heading,
                    ["content"] = text[start..until], ["truncated"] = until < stop || start > pos
                });
            }
            pos = end + 1;
        }
        var result = new JsonObject { ["ok"] = true, ["matches"] = hits, ["moreMatches"] = more };
        return (true, result.ToJsonString(AiTurnProgress.Compact), "Local skill search");
    }

    private static int HeadingLevel(ReadOnlySpan<char> line)
    {
        int level = 0;
        while (level < line.Length && line[level] == '#') level++;
        return level is >= 1 and <= 6 && level < line.Length && char.IsWhiteSpace(line[level]) ? level : 0;
    }

    private static int SectionEnd(string text, int pos, int level)
    {
        bool code = false;
        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            var line = text.AsSpan(pos, (nl < 0 ? text.Length : nl) - pos);
            if (line.StartsWith("```") || line.StartsWith("~~~")) code = !code;
            int next = HeadingLevel(line);
            if (!code && next > 0 && next <= level) return pos;
            if (nl < 0) break;
            pos = nl + 1;
        }
        return text.Length;
    }
}
