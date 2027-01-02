using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record CloudSaveItem(string Id, DateTimeOffset CreatedAt, long Bytes, string Sha256, string SlotId,
    string? Format = null);

// Keep wire validation independent of the account, the transport and WinUI.
internal sealed class CloudSaveProtocol(string? format, JsonSerializerOptions json)
{
    internal const int MaxPackage = 32 * 1024 * 1024;
    internal const int MaxMetadata = 32 * 1024;

    internal string? Format { get; } = format;

    internal static string? FormatForRepository(string? repo) =>
        string.Equals(repo, "recklessfish/cnf-v2", StringComparison.OrdinalIgnoreCase) ? "cnf-v1" : null;

    internal IReadOnlyList<CloudSaveItem> ReadList(byte[] response)
    {
        var items = Metadata(response).Items;
        if (items is not { Length: <= 20 }) throw new InvalidDataException();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            Validate(item);
            if (!ids.Add(item.Id)) throw new InvalidDataException();
        }
        return items;
    }

    internal CloudSaveItem ReadReceipt(byte[] response, string slotId, byte[] bytes)
    {
        var item = Metadata(response).Item ?? throw new InvalidDataException();
        Validate(item);
        if (item.SlotId != slotId || !Matches(item, bytes)) throw new InvalidDataException();
        return item;
    }

    internal void ValidateDeletion(byte[] response) => Metadata(response);

    private sealed record Reply(bool Ok, CloudSaveItem[]? Items, CloudSaveItem? Item, string? Format);

    private Reply Metadata(byte[] response)
    {
        try
        {
            // Even an empty list must identify its format. An old gateway may have stripped the header.
            return JsonSerializer.Deserialize<Reply>(response, json) is { Ok: true } reply && reply.Format == Format
                ? reply : throw new InvalidDataException();
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid cloud save metadata.", error); }
    }

    internal static bool ValidSlot(string? id) => id is { Length: 25 } &&
        Regex.IsMatch(id, @"\ASARC00(?:0[0-9]|1[0-5])~[0-9a-f]{16}\z");

    internal void Validate(CloudSaveItem item)
    {
        if (item is not { Bytes: > 0 and <= MaxPackage, Id.Length: 32, Sha256.Length: 64 } ||
            item.Format != Format || item.CreatedAt == default || !ValidSlot(item.SlotId) || !item.Id.All(char.IsAsciiHexDigitLower) ||
            !item.Sha256.All(char.IsAsciiHexDigitLower)) throw new InvalidDataException();
    }

    internal static bool Matches(CloudSaveItem item, byte[] bytes) => item.Bytes == bytes.Length &&
        item.Sha256.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase);

    // Downloads have no JSON envelope. Verify the namespace before reading any response body.
    internal void ValidateFormat(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("X-Save-Format", out var values)
            ? Format is null || !values.SequenceEqual([Format], StringComparer.Ordinal)
            : Format is not null)
            throw new InvalidDataException("Unexpected cloud save format.");
    }
}
