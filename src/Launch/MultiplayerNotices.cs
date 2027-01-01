using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record MultiplayerNoticePart(string Text, Uri? Href = null);

internal sealed record MultiplayerNotice(IReadOnlyList<MultiplayerNoticePart> Parts, Uri? Image)
{
    internal string PlainText => string.Concat(Parts.Select(part => part.Text));
}

internal static class MultiplayerNotices
{
    internal static IReadOnlyList<MultiplayerNotice> Read(MultiplayerListing? listing, string language) =>
        Entries(listing, language).ToArray();

    internal static string Summary(MultiplayerListing? listing, string language)
    {
        var text = Entries(listing, language).FirstOrDefault()?.PlainText.Trim() ?? "";
        int end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }

    private static IEnumerable<MultiplayerNotice> Entries(MultiplayerListing? listing, string language)
    {
        if (listing is null) yield break;
        // Only pre-notices servers use the plain announcement. An empty array clears it.
        if (listing.Notices.ValueKind == JsonValueKind.Undefined)
        {
            if (Local(language, key => listing.Announcement.GetValueOrDefault(key)) is { } legacy)
                yield return new([new(MultiplayerListing.SafeText(legacy))], null);
            yield break;
        }
        if (listing.Notices.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entry in listing.Notices.EnumerateArray().Take(8))
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("text", out var texts) ||
                texts.ValueKind != JsonValueKind.Object) continue;
            var text = Local(language, key => texts.TryGetProperty(key, out var value) ? MultiplayerMedia.ReadString(value) : null);
            if (text is null) continue;
            var image = entry.TryGetProperty("image", out var field) && field.ValueKind == JsonValueKind.String
                ? MultiplayerMedia.ArtworkSource(field) : null;
            yield return new(Parse(text), image);
        }
    }

    private static string? Local(string language, Func<string, string?> read)
    {
        foreach (var key in new[] { language, "zh-CN", "zh-Hant", "en", "ja" })
            if (read(key) is { Length: <= 2000 } text && !string.IsNullOrWhiteSpace(text)) return text;
        return null;
    }

    // Mirror the website's inline link grammar. One invalid link makes the entire entry plain text.
    // Apply display normalization only after extracting the original URL.
    private static IReadOnlyList<MultiplayerNoticePart> Parse(string text)
    {
        var parts = new List<MultiplayerNoticePart>();
        int offset = 0;
        var marker = LinkMarker.Match(text);
        while (marker.Success)
        {
            int start = marker.Index + marker.Length;
            int end = text.IndexOf(')', start);
            string label = marker.Groups[1].Value;
            if (end < 0 || string.IsNullOrWhiteSpace(label) || Link(text[start..end]) is not { } href)
                return [new(MultiplayerListing.SafeText(text))];
            if (marker.Index > offset) parts.Add(new(MultiplayerListing.SafeText(text[offset..marker.Index])));
            parts.Add(new(MultiplayerListing.SafeText(label), href));
            offset = end + 1;
            marker = LinkMarker.Match(text, offset);
        }
        if (offset < text.Length) parts.Add(new(MultiplayerListing.SafeText(text[offset..])));
        // A label can complete an address split across adjacent runs. Redact the visible text as a whole.
        if (parts.Count > 1)
        {
            string visible = string.Concat(parts.Select(part => part.Text));
            string safe = MultiplayerListing.SafeText(visible);
            if (safe != visible) return [new(safe)];
        }
        return parts;
    }

    private static readonly Regex LinkMarker = new(@"\[([^\[\]\r\n]*)\]\(", RegexOptions.NonBacktracking);

    private static Uri? Link(string raw)
    {
        if (raw.Length > 1024 || !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(raw, @"[\\\s()<>\p{Cc}\p{Cf}]", RegexOptions.NonBacktracking) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            !uri.IsDefaultPort || uri.AbsoluteUri.Length > 1024 || uri.HostNameType != UriHostNameType.Dns)
            return null;
        try
        {
            string host = uri.IdnHost.ToLowerInvariant();
            return Regex.IsMatch(host, @"\A[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z][a-z0-9-]+\z", RegexOptions.NonBacktracking) &&
                host[(host.LastIndexOf('.') + 1)..] is not ("localhost" or "local" or "internal") ? uri : null;
        }
        catch (UriFormatException) { return null; }
    }
}
