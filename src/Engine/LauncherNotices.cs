using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LauncherVI.Engine;

internal enum LauncherNoticeKind { Home, Popup, RequiredUpdate }

internal sealed record LauncherNoticeText(string Title, string Text);

/// <summary>The public notice contains only display text and eligibility. It never supplies an update source.</summary>
internal sealed record LauncherNotice(
    string Id, LauncherNoticeKind Kind, LauncherNoticeText Default,
    IReadOnlyDictionary<string, LauncherNoticeText> Translations,
    Version? Minimum, Version? Maximum, Version? Target, DateTimeOffset? Start, DateTimeOffset? End)
{
    internal LauncherNoticeText Localize(string language) =>
        Translations.TryGetValue(language, out var translation) ? translation : Default;

    internal bool AppliesTo(string installed, DateTimeOffset now) =>
        (Start is null || now >= Start) && (End is null || now < End)
        && TryVersion(installed, out var current)
        && (Minimum is null || current >= Minimum) && (Maximum is null || current <= Maximum);

    // Call only with a release returned by the launcher's signed update feed, never a notice field.
    internal bool AcceptsRelease(string version) =>
        Kind == LauncherNoticeKind.RequiredUpdate && Target is not null &&
        TryVersion(version, out var release) && release >= Target;

    // Version.CompareTo treats absent fields as -1. The web API pads both sides with zeroes.
    internal static bool TryVersion(string value, out Version version)
    {
        version = null!;
        if (value.Length is < 3 or > 23) return false;
        string[] parts = value.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        Span<int> numbers = stackalloc int[4];
        numbers.Clear();
        for (int i = 0; i < parts.Length; i++)
        {
            string field = parts[i];
            if (field.Length is 0 or > 5 || (field.Length > 1 && field[0] == '0')
                || !field.All(char.IsAsciiDigit)
                || !int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])
                || numbers[i] > ushort.MaxValue)
                return false;
        }
        version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
        return true;
    }
}

internal sealed record LauncherNotices(LauncherNotice? Announcement, LauncherNotice? RequiredUpdate)
{
    internal const int MaxBytes = 96 * 1024;
    private const string Endpoint = "https://vi.ramirinko.top/api/launcher/notices";

    internal bool RequiresUpdate(string installed, string? verifiedRelease, bool blockedByRollback, DateTimeOffset now) =>
        !blockedByRollback && verifiedRelease is not null && RequiredUpdate is { } required &&
        required.AppliesTo(installed, now) && required.AcceptsRelease(verifiedRelease);

    internal static async Task<LauncherNotices> FetchAsync(HttpMessageHandler handler, CancellationToken token)
    {
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = MaxBytes,
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid launcher notice response.");
        return Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }

    internal static LauncherNotices Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Launcher notices exceed the size limit.");
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        JsonElement root = json.RootElement;
        if (!IsObject(root) || !root.TryGetProperty("schemaVersion", out var schema)
            || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int number) || number != 1
            || !root.TryGetProperty("announcement", out var announcement)
            || !root.TryGetProperty("requiredUpdate", out var update))
            throw new InvalidDataException("Unsupported launcher notice schema.");

        // A malformed update cannot act as a withdrawal of a previously confirmed advisory.
        var required = ParseItem(update, required: true);
        if (update.ValueKind != JsonValueKind.Null && required is null)
            throw new InvalidDataException("Invalid required update.");
        return new(ParseItem(announcement, required: false), required);
    }

    private static LauncherNotice? ParseItem(JsonElement source, bool required)
    {
        if (!IsObject(source) || Read(source, "id") is not { } id || !ValidId(id)
            || ParseText(source) is not { } text
            || !ReadVersion(source, "minVersion", required, out var min)
            || !ReadVersion(source, "maxVersion", required, out var max)
            || (min is not null && max is not null && min > max)
            || !ReadTime(source, "startsAt", false, out var start)
            || !ReadTime(source, "endsAt", required, out var end)
            || (start is not null && end is not null && start >= end))
            return null;

        Version? target = null;
        LauncherNoticeKind kind;
        if (required)
        {
            if (!ReadVersion(source, "targetVersion", true, out target) || target! <= max!) return null;
            kind = LauncherNoticeKind.RequiredUpdate;
        }
        else
        {
            string? display = Read(source, "display");
            if (display is not ("home" or "popup")) return null;
            kind = display == "home" ? LauncherNoticeKind.Home : LauncherNoticeKind.Popup;
        }

        var translations = new Dictionary<string, LauncherNoticeText>(StringComparer.OrdinalIgnoreCase);
        if (source.TryGetProperty("translations", out var localized) && IsObject(localized))
        {
            foreach (string language in new[] { "en", "ja", "zh-Hant" })
                if (localized.TryGetProperty(language, out var value) && ParseText(value) is { } copy)
                    translations[language] = copy;
        }
        return new(id, kind, text, translations, min, max, target, start, end);
    }

    internal static bool ValidId(string value) => value.Length is > 0 and <= 96
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool IsObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static string? Read(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static LauncherNoticeText? ParseText(JsonElement obj)
    {
        if (!IsObject(obj) || Read(obj, "title") is not { Length: > 0 and <= 120 } title
            || Read(obj, "text") is not { Length: > 0 and <= 2000 } text
            || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(text)
            || title.Any(c => UnsafeCharacter(c) || c is '\n' or '\u2028' or '\u2029')
            || text.Any(UnsafeCharacter))
            return null;
        return new(title.Trim(), text.Trim());
    }

    private static bool UnsafeCharacter(char value) =>
        (char.IsControl(value) && value != '\n') || value is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';

    private static bool ReadVersion(JsonElement obj, string name, bool required, out Version? result)
    {
        result = null;
        var value = Read(obj, name);
        if (value is null) return false;
        if (value.Length == 0) return !required;
        return LauncherNotice.TryVersion(value, out result);
    }

    private static bool ReadTime(JsonElement obj, string name, bool required, out DateTimeOffset? result)
    {
        result = null;
        var text = Read(obj, name);
        if (text is null) return false;
        if (text.Length == 0) return !required;
        if (!DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            return false;
        result = value;
        return true;
    }
}
