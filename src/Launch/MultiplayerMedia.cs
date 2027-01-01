using System.Text.Json;

namespace LauncherVI;

// Public artwork has no account, server-selection or connection-ticket state.
internal readonly record struct MultiplayerMedia(Uri? Trailer, Uri? Poster)
{
    internal bool Available => Trailer is not null || Poster is not null;

    // Saving a favorite rebuilds row objects but keeps the directory entries.
    // A fresh directory, even with identical fields, ends the old preview.
    internal static MultiplayerServer? RebindPreview(MultiplayerServer preview, MultiplayerServer[] rows) =>
        preview.Listing is { } listing
            ? Array.Find(rows, row => ReferenceEquals(row.Listing, listing) && row == preview)
            : null;

    internal static Uri? Source(JsonElement? value) => Parse(value, Trusted, false);
    internal static Uri? ArtworkSource(JsonElement? value) => Parse(value, TrustedArtwork);
    internal static Uri? VideoSource(JsonElement? value) => Parse(value, TrustedVideo);

    // Empty is a legacy, uncached asset. An invalid digest disables only its own asset.
    internal static string? Digest(JsonElement? value) => value is null ? "" : ReadString(value) switch
    {
        "" => "",
        { Length: 64 } hash when hash.All(Uri.IsHexDigit) => hash.ToLowerInvariant(),
        _ => null
    };

    internal static string? ReadString(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.String } text) return null;
        try { return text.GetString(); }
        // JsonElement delays decoding Unicode escapes until GetString.
        catch (InvalidOperationException) { return null; }
    }

    private static Uri? Parse(JsonElement? value, Func<Uri, bool> trusted, bool strict = true)
    {
        if (value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("url", out var link))
            value = link;
        if (ReadString(value) is not { Length: > 0 and <= 2048 } raw ||
            strict && raw.Any(char.IsWhiteSpace) ||
            raw.Any(c => char.IsControl(c) || c == '\\') || raw.StartsWith("//", StringComparison.Ordinal)) return null;
        if (raw.StartsWith('/')) raw = "https://vi.ramirinko.top" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && trusted(uri) ? uri : null;
    }

    private static bool PublicHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static bool Trusted(Uri uri) => PublicHttps(uri) &&
        uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc";

    internal static bool TrustedVideo(Uri uri) => PublicHttps(uri) && uri.Query.Length == 0 &&
        uri.AbsoluteUri.Length <= 1024 &&
        uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "dl.ramirinko.top" or "api.ramirinko.top" &&
        uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    internal static bool TrustedArtwork(Uri uri) => PublicHttps(uri) && uri.Query.Length == 0 &&
        uri.AbsoluteUri.Length <= 1024 &&
        uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or "dl.ramirinko.top" or "api.ramirinko.top" or "picui.ogmua.cn" &&
        System.IO.Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".avif";
}
