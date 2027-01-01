using System.Text.Json;

namespace LauncherVI;

// Public artwork has no account, server-selection or connection-ticket state.
internal readonly record struct MultiplayerMedia(Uri? Trailer, Uri? Poster, bool Ursa)
{
    internal bool Available => Trailer is not null || Poster is not null || Ursa;

    // Saving a favorite rebuilds row objects but keeps the directory entries.
    // A fresh directory, even with identical fields, ends the old preview.
    internal static MultiplayerServer? RebindPreview(MultiplayerServer preview, MultiplayerServer[] rows) =>
        preview.Listing is { } listing
            ? Array.Find(rows, row => ReferenceEquals(row.Listing, listing) && row == preview)
            : null;

    internal static Uri? Source(JsonElement? value)
    {
        if (value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("url", out var link))
            value = link;
        if (value is not { ValueKind: JsonValueKind.String } text || text.GetString() is not { Length: > 0 and <= 2048 } raw ||
            raw.Any(c => char.IsControl(c) || c == '\\') || raw.StartsWith("//", StringComparison.Ordinal)) return null;
        if (raw.StartsWith('/')) raw = "https://vi.ramirinko.top" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && Trusted(uri) ? uri : null;
    }

    internal static bool Trusted(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc";
}
