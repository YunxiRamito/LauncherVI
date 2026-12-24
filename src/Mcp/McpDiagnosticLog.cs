using System.Globalization;
using System.Text.Json.Nodes;

namespace LauncherVI.Mcp;

// Search only the two existing diagnostic sources. Filtering happens after redaction.
internal sealed record McpDiagnosticLog(string Keyword, int Offset, DateTimeOffset? Since, DateTimeOffset? Until)
{
    internal static bool TryParse(JsonObject args, out McpDiagnosticLog query)
    {
        query = new("", 0, null, null);
        bool Time(string key, out DateTimeOffset? result)
        {
            result = null;
            if (!args.ContainsKey(key)) return true;
            if (args[key] is not JsonValue node || !node.TryGetValue<string>(out var raw) || raw.Length > 48 ||
                !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)) return false;
            result = parsed;
            return true;
        }
        int offset = 0;
        string? keyword = "";
        if (args.ContainsKey("keyword") && (args["keyword"] is not JsonValue key || !key.TryGetValue(out keyword) ||
                keyword is null || keyword.Length > 128) ||
            args.ContainsKey("offset") && (args["offset"] is not JsonValue skip || !skip.TryGetValue(out offset) || offset is < 0 or > 50000) ||
            !Time("since", out var from) || !Time("until", out var to) || from > to) return false;
        query = new(keyword.Trim(), offset, from, to);
        return true;
    }

    private static bool TryTimestamp(string raw, out DateTimeOffset when, out int length)
    {
        // UpdateHelper writes an explicit offset. Launcher logs use machine-local time.
        length = 30;
        if (raw.Length >= length && DateTimeOffset.TryParseExact(raw.AsSpan(0, length),
            "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) return true;
        length = 23;
        when = default;
        return raw.Length >= length && DateTimeOffset.TryParseExact(raw.AsSpan(0, length),
            "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out when);
    }

    internal JsonArray Read(string path, int count, Func<string, string> sanitize, out JsonObject page,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        page = new JsonObject { ["offset"] = Offset, ["hasMore"] = false };
        var result = new JsonArray();
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int maxBytes = 8 * 1024 * 1024;
            bool partial = stream.Length > maxBytes;
            if (partial) stream.Seek(-maxBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            if (partial) reader.ReadLine();
            var matches = new Queue<string>();
            int found = 0;
            while (reader.ReadLine() is { } raw)
            {
                cancellation.ThrowIfCancellationRequested();
                bool stamped = TryTimestamp(raw, out var when, out int stampLength);
                if ((Since.HasValue || Until.HasValue) && (!stamped || when < Since || when > Until)) continue;
                string line = sanitize(stamped
                    ? when.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + raw[stampLength..]
                    : raw);
                if (!line.Contains(Keyword, StringComparison.OrdinalIgnoreCase)) continue;
                found++;
                if (count == 0) continue; // Internal summary only, discard the line immediately.
                matches.Enqueue(line);
                if (matches.Count > count + Offset) matches.Dequeue();
            }
            int returned = 0, remaining = 8500;
            foreach (string line in matches.Take(Math.Max(0, matches.Count - Offset)).Reverse())
            {
                if (remaining <= 0) break;
                string clipped = line.Length <= remaining ? line : line[..remaining] + "…";
                result.Insert(0, clipped);
                remaining -= clipped.Length + 1;
                ++returned;
            }
            bool more = count > 0 && found > returned + Offset && Offset + returned <= 50000;
            page["hasMore"] = more;
            if (more) page["nextOffset"] = Offset + returned;
            page["partial"] = partial || found > 50000 || remaining < 0;
            page["matches"] = found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            page["reason"] = e is FileNotFoundException or DirectoryNotFoundException ? "missing" : "unreadable";
        }
        return result;
    }
}
