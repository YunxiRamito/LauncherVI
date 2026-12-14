using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Ai;

/// <summary>A curated image snapshot. No model-supplied path or URL reaches an image decoder.</summary>
internal sealed record AiOfficialMemeAsset(
    string Id, string Caption, string Tag, string License, string Attribution, ReadOnlyMemory<byte> PngBytes);

internal sealed record AiOfficialMemeReply(string Text, IReadOnlyList<AiOfficialMemeAsset> Memes);

/// <summary>
/// Official-only adaptation of dsh-meme's text-marker convention, using reviewed local PNG packs.
/// Loading is an explicit host action; parsing never reads disk, downloads files or starts a process.
/// See docs/ai-official-memes.md for the pack contract and integration hooks.
/// </summary>
internal sealed class AiOfficialMemeCatalog
{
    internal const int MaxPacks = 8;
    internal const int MaxMemes = 64;
    internal const int MaxMemesPerPack = 16;
    internal const int MaxManifestBytes = 64 * 1024;
    internal const int MaxImageBytes = 512 * 1024;
    internal const int MaxTotalImageBytes = 8 * 1024 * 1024;
    internal const int MaxReplyChars = 64 * 1024;
    internal const int MaxMemesPerReply = 2;
    private const int MaxScannedDirectories = 64;
    private const int MaxDimension = 2048;
    private readonly Dictionary<string, AiOfficialMemeAsset> _assets;

    internal static AiOfficialMemeCatalog Empty { get; } = new(new(StringComparer.Ordinal));
    internal int Count => _assets.Count;
    internal IReadOnlyList<AiOfficialMemeAsset> Assets => _assets.Values.OrderBy(asset => asset.Tag, StringComparer.OrdinalIgnoreCase).ThenBy(asset => asset.Caption, StringComparer.OrdinalIgnoreCase).ToArray();

    private AiOfficialMemeCatalog(Dictionary<string, AiOfficialMemeAsset> assets) => _assets = assets;

    /// <param name="packsRoot">A trusted absolute directory chosen by the launcher, never by the model.</param>
    internal static AiOfficialMemeCatalog LoadFromDirectory(AiServiceMode mode, string packsRoot)
    {
        // Check before touching even an invalid or inaccessible path in Custom mode.
        if (mode != AiServiceMode.Official) return Empty;
        var assets = new Dictionary<string, AiOfficialMemeAsset>(StringComparer.Ordinal);
        try
        {
            if (!Path.IsPathFullyQualified(packsRoot) || (packsRoot.StartsWith(@"\\", StringComparison.Ordinal) || packsRoot.StartsWith("//", StringComparison.Ordinal)))
                return Empty;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packsRoot));
            RejectLinkedAncestors(root);
            // Bound directory enumeration before sorting; never recursively scan an install or user tree.
            string[] directories = Directory.EnumerateDirectories(root).Take(MaxScannedDirectories + 1).ToArray();
            if (directories.Length > MaxScannedDirectories) return Empty;
            int totalBytes = 0;
            foreach (string directory in directories.OrderBy(Path.GetFileName, StringComparer.Ordinal).Take(MaxPacks))
            {
                if (assets.Count >= MaxMemes) break;
                try
                {
                    string packId = Path.GetFileName(directory);
                    if (!IsIdPart(packId)) continue;
                    RejectLinkedAncestors(directory);
                    byte[] manifestBytes = ReadLocalFile(Path.Combine(directory, "manifest.json"), MaxManifestBytes);
                    using JsonDocument manifest = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = 8 });
                    JsonElement pack = manifest.RootElement;
                    if (pack.ValueKind != JsonValueKind.Object || HasDuplicateProperties(pack) ||
                        !pack.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version != 1 ||
                        !pack.TryGetProperty("approvedForOfficial", out var approved) || approved.ValueKind != JsonValueKind.True ||
                        GetString(pack, "id", 40) != packId ||
                        !pack.TryGetProperty("memes", out var memes) || memes.ValueKind != JsonValueKind.Array ||
                        memes.GetArrayLength() is < 1 or > MaxMemesPerPack)
                        continue;
                    foreach (JsonElement entry in memes.EnumerateArray())
                    {
                        if (assets.Count >= MaxMemes) break;
                        if (entry.ValueKind != JsonValueKind.Object || HasDuplicateProperties(entry)) continue;
                        string? id = GetString(entry, "id", 40);
                        string? caption = GetString(entry, "caption", 200);
                        string? tag = GetString(entry, "tag", 40);
                        string? license = GetString(entry, "license", 64);
                        string? attribution = GetString(entry, "attribution", 1000);
                        string? hash = GetString(entry, "sha256", 64);
                        if (!IsIdPart(id) || caption is null || !IsIdPart(tag) || !IsPermittedLicense(license) ||
                            attribution is null || hash?.Length != 64 || !hash.All(char.IsAsciiHexDigit)) continue;
                        string fullId = packId + "/" + id;
                        if (assets.ContainsKey(fullId)) continue;
                        try
                        {
                            // There is deliberately no manifest path or URL field. IDs only become fixed basenames.
                            byte[] bytes = ReadLocalFile(Path.Combine(directory, id + ".png"), MaxImageBytes);
                            if (totalBytes + bytes.Length > MaxTotalImageBytes || !IsBoundedPng(bytes) ||
                                !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                            assets.Add(fullId, new(fullId, caption, tag!, license!, attribution, bytes));
                            totalBytes += bytes.Length;
                        }
                        catch (Exception ex) when (IsRejectedPack(ex)) { /* A bad image cannot disable other entries. */ }
                    }
                }
                catch (Exception ex) when (IsRejectedPack(ex)) { /* Missing/unreviewed packs are optional. */ }
            }
        }
        catch (Exception ex) when (IsRejectedPack(ex)) { return Empty; }
        return new(assets);
    }

    internal bool TryGetAsset(AiServiceMode mode, string id, out AiOfficialMemeAsset? asset)
    {
        asset = null;
        return mode == AiServiceMode.Official && IsMemeId(id) && _assets.TryGetValue(id, out asset);
    }

    /// <summary>Bounded metadata for the trusted host/gateway, never filesystem paths or image bytes.</summary>
    internal string GetPromptCatalogJson(AiServiceMode mode) => JsonSerializer.Serialize(
        mode == AiServiceMode.Official
            ? _assets.Values.Select(asset => new { id = asset.Id, caption = asset.Caption, tag = asset.Tag }).ToArray()
            : []);

    /// <summary>Call once on completed assistant text, using the mode captured when the turn started.</summary>
    internal AiOfficialMemeReply ParseAssistantReply(AiServiceMode mode, string text)
    {
        if (mode != AiServiceMode.Official || _assets.Count == 0 || text.Length > MaxReplyChars)
            return new(text, Array.Empty<AiOfficialMemeAsset>());
        var images = new List<AiOfficialMemeAsset>(MaxMemesPerReply);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new StringBuilder(text.Length);
        int inlineTicks = 0;
        char fence = '\0';
        int fenceLength = 0;
        for (int i = 0; i < text.Length;)
        {
            // Preserve escaped text, inline code and fenced code examples verbatim.
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                output.Append(text, i, 2); i += 2; continue;
            }
            if (text[i] is '`' or '~')
            {
                char ch = text[i];
                int run = 1;
                while (i + run < text.Length && text[i + run] == ch) run++;
                int lineStart = i;
                while (lineStart > 0 && i - lineStart < 4 && text[lineStart - 1] == ' ') lineStart--;
                bool atLineStart = i - lineStart <= 3 && (lineStart == 0 || text[lineStart - 1] == '\n');
                if (atLineStart && run >= 3 && inlineTicks == 0)
                {
                    if (fence == '\0') { fence = ch; fenceLength = run; }
                    else if (fence == ch && run >= fenceLength && OnlyWhitespaceToLineEnd(text, i + run)) fence = '\0';
                }
                else if (fence == '\0' && ch == '`')
                {
                    if (inlineTicks == 0) inlineTicks = run;
                    else if (inlineTicks == run) inlineTicks = 0;
                }
                output.Append(text, i, run); i += run; continue;
            }
            int prefixLength = fence == '\0' && inlineTicks == 0 && text[i] == '[' ? MarkerPrefixLength(text.AsSpan(i)) : 0;
            if (prefixLength > 0)
            {
                int start = i + prefixLength;
                int closeOffset = text.AsSpan(start, Math.Min(82, text.Length - start)).IndexOf(']');
                if (closeOffset >= 0)
                {
                    string id = text.Substring(start, closeOffset);
                    if (TryGetAsset(mode, id, out var asset) && asset is not null &&
                        (seen.Contains(id) || images.Count < MaxMemesPerReply))
                    {
                        if (seen.Add(id)) images.Add(asset);
                        i = start + closeOffset + 1;
                        continue;
                    }
                }
            }
            output.Append(text[i++]);
        }
        return new(output.ToString(), images.AsReadOnly());
    }

    private static bool OnlyWhitespaceToLineEnd(string text, int start)
    {
        for (int i = start; i < text.Length && text[i] != '\n'; i++)
            if (text[i] is not (' ' or '\t' or '\r')) return false;
        return true;
    }

    private static int MarkerPrefixLength(ReadOnlySpan<char> text) =>
        text.StartsWith("[meme:", StringComparison.Ordinal) ? 6 :
        text.StartsWith("[表情:", StringComparison.Ordinal) ? 4 : 0;

    private static bool IsMemeId(string? id)
    {
        if (id is null || id.Length is < 3 or > 81) return false;
        int slash = id.IndexOf('/');
        return slash > 0 && IsIdPart(id[..slash]) && IsIdPart(id[(slash + 1)..]);
    }

    private static bool IsIdPart(string? value) => value is { Length: >= 1 and <= 40 } &&
        value.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static bool IsPermittedLicense(string? value) => value is
        "CC0-1.0" or "CC-BY-4.0" or "CC-BY-SA-4.0" or "LicenseRef-LauncherVI-Permission";

    private static string? GetString(JsonElement parent, string key, int maxLength)
    {
        if (!parent.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        string? result = value.GetString();
        return result is { Length: > 0 } && result.Length <= maxLength && !string.IsNullOrWhiteSpace(result) &&
            !result.Any(char.IsControl) ? result : null;
    }

    private static bool HasDuplicateProperties(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().Any(property => !names.Add(property.Name));
    }

    private static bool IsBoundedPng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 45 || !bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        if (width is 0 or > MaxDimension || height is 0 or > MaxDimension) return false;
        // Reject animation and trailing payloads; only bounded static PNGs reach the platform decoder.
        int position = 8;
        bool hasData = false;
        while (position <= bytes.Length - 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes[position..]);
            if (length > (uint)(bytes.Length - position - 12)) return false;
            ReadOnlySpan<byte> type = bytes.Slice(position + 4, 4);
            if (type.SequenceEqual("acTL"u8)) return false;
            if (type.SequenceEqual("IDAT"u8)) hasData = true;
            position += (int)length + 12;
            if (type.SequenceEqual("IEND"u8)) return length == 0 && hasData && position == bytes.Length;
        }
        return false;
    }

    private static byte[] ReadLocalFile(string path, int maxBytes)
    {
        RejectLinkedAncestors(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (OperatingSystem.IsWindows()) ValidateWindowsHandle(stream.SafeFileHandle, Path.GetFullPath(path));
        if (stream.Length is <= 0 || stream.Length > maxBytes) throw new IOException("Invalid meme size.");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("Meme changed while reading.");
        return bytes;
    }

    private static void RejectLinkedAncestors(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked meme locations are not supported.");
    }

    private static void ValidateWindowsHandle(SafeFileHandle handle, string expectedPath)
    {
        if (!GetFileInformationByHandle(handle, out FileInformation info) || info.NumberOfLinks != 1 ||
            (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked meme files are not supported.");
        var finalPath = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(handle, finalPath, (uint)finalPath.Capacity, 0);
        if (length == 0 || length >= finalPath.Capacity) throw new IOException("Unverifiable meme path.");
        string resolved = finalPath.ToString();
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        if (!resolved.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Redirected meme path.");
    }

    private static bool IsRejectedPack(Exception ex) => ex is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or JsonException or ArgumentException or NotSupportedException;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
