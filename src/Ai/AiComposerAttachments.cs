using System.Security;
using System.Text;

namespace LauncherVI.Ai;

/// <summary>A user-selected in-memory attachment. Source paths are never retained.</summary>
internal sealed record AiComposerAttachment(string FileName, string MediaType, byte[] Bytes, bool IsImage)
{
    internal string Base64 => Convert.ToBase64String(Bytes);
    internal string Text => Encoding.UTF8.GetString(Bytes);
}

internal enum AiAttachmentCapability { None, Text, TextAndImage }

/// <summary>Validation and provider-capability rules for explicitly picked composer files.</summary>
internal static class AiComposerAttachments
{
    internal const int MaxFiles = 5;
    internal const int MaxTextFileBytes = 64 * 1024;
    internal const int MaxImageFileBytes = 1024 * 1024;
    internal const int MaxCombinedBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".log", ".json", ".jsonc", ".xml", ".yaml", ".yml",
        ".csv", ".ini", ".cfg", ".conf", ".toml", ".cs", ".js", ".ts", ".tsx", ".jsx",
        ".html", ".css", ".py", ".java", ".kt", ".go", ".rs", ".cpp", ".h", ".sql",
        ".ps1", ".sh", ".bat", ".psm1"
    };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp"
    };

    internal static AiAttachmentCapability CapabilityFor(AiServiceMode mode, AiCustomProtocol protocol) =>
        mode == AiServiceMode.Official ? AiAttachmentCapability.Text : AiAttachmentCapability.TextAndImage;

    internal static bool Supports(AiServiceMode mode, AiCustomProtocol protocol, bool hasImage) =>
        hasImage ? CapabilityFor(mode, protocol) == AiAttachmentCapability.TextAndImage
            : CapabilityFor(mode, protocol) is AiAttachmentCapability.Text or AiAttachmentCapability.TextAndImage;

    internal const int MaxLogChars = 6000;

    // The drawer exposes only reviewed logs to the official service. Keep this
    // narrower than the generic validator used by other local callers.
    internal static string[] PickerExtensions(bool official) => official
        ? [".log", ".txt"]
        : [".log", ".txt", ".md", ".markdown", ".json", ".png", ".jpg", ".jpeg", ".gif", ".webp"];

    internal static bool CanPick(string path, bool official) =>
        PickerExtensions(official).Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // Check the entire proposal before changing the live draft. Even two different
    // files with equal leaf names would be indistinguishable in the prompt.
    internal static string? AdditionError(IReadOnlyList<AiComposerAttachment> existing,
        IReadOnlyList<AiComposerAttachment> added, bool official)
    {
        if (existing.Count + added.Count > MaxFiles) return "aiAttachmentCount";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = existing.Concat(added).ToArray();
        foreach (var file in all)
        {
            if (!CanPick(file.FileName, official)) return "aiAttachmentInvalid";
            if (!names.Add(file.FileName)) return "aiAttachmentDuplicate";
        }
        if (all.Sum(file => (long)file.Bytes.Length) > MaxCombinedBytes) return "aiAttachmentSize";
        ValidateBatch(all, supportsImages: !official);
        return null;
    }

    internal static bool IsLog(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".log" or ".txt";

    // Take a bounded snapshot even while LauncherLog is still appending lines.
    internal static async Task<string> ReadLogTailAsync(string path, CancellationToken ct = default)
    {
        if (!IsLog(path)) throw new InvalidDataException();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 16384, useAsync: true);
        long length = stream.Length;
        int count = (int)Math.Min(length, MaxTextFileBytes);
        stream.Position = length - count;
        byte[] bytes = new byte[count];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        int start = 0;
        if (length > count)
        {
            // Drop the first partial line, including any incomplete UTF-8 sequence.
            int newline = Array.IndexOf(bytes, (byte)'\n');
            if (newline >= 0 && newline < count - 1) start = newline + 1;
            else
            {
                // Some logs are a single very long line. Ignore only incomplete
                // leading UTF-8 bytes and require the same editable review.
                while (start < 3 && (bytes[start] & 0xC0) == 0x80) start++;
            }
        }
        var text = new UTF8Encoding(false, true).GetString(bytes, start, count - start).TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0')) throw new InvalidDataException();
        return AiErrorContextFormatter.SanitizeText(text, MaxTextFileBytes);
    }

    internal static string LogPreview(string sanitized)
    {
        if (sanitized.Length <= MaxLogChars) return sanitized;
        int start = sanitized.Length - MaxLogChars;
        int nextLine = sanitized.IndexOf('\n', start);
        if (nextLine >= 0 && nextLine < sanitized.Length - 1) start = nextLine + 1;
        if (char.IsLowSurrogate(sanitized[start])) start++;
        return sanitized[start..];
    }

    /// <summary>Loads only an explicitly chosen file; the path is not retained in the result.</summary>
    internal static async Task<AiComposerAttachment> LoadPickedFileAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        string extension = info.Extension;
        bool isImage = ImageExtensions.Contains(extension);
        bool isText = TextExtensions.Contains(extension);
        if (!isImage && !isText)
            throw new InvalidDataException("Only supported text files and PNG, JPEG, GIF, or WebP images can be attached.");
        int limit = isImage ? MaxImageFileBytes : MaxTextFileBytes;
        if (!info.Exists || info.Length <= 0 || info.Length > limit)
            throw new InvalidDataException($"Attachment must be between 1 byte and {limit / 1024} KiB.");

        byte[] bytes = new byte[checked((int)info.Length)];
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                         bufferSize: 16 * 1024, useAsync: true))
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(offset), ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Attachment changed while it was being read.");
                offset += read;
            }
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("Attachment grew beyond the permitted size while it was being read.");
        }

        string mediaType;
        if (isImage)
        {
            mediaType = ImageMediaType(extension);
            if (!MatchesImageSignature(bytes, mediaType))
                throw new InvalidDataException("The image file content does not match its extension.");
        }
        else
        {
            mediaType = "text/plain";
            try { _ = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Text attachments must be valid UTF-8.", ex); }
            if (bytes.Any(b => b == 0)) throw new InvalidDataException("Binary files cannot be attached as text.");
        }
        return new AiComposerAttachment(SafeDisplayName(info.Name), mediaType, bytes, isImage);
    }

    internal static void ValidateBatch(IReadOnlyList<AiComposerAttachment> attachments, bool supportsImages)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count > MaxFiles) throw new InvalidDataException($"You can attach at most {MaxFiles} files.");
        int total = 0;
        foreach (var item in attachments)
        {
            if (item.Bytes.Length == 0 || item.Bytes.Length > (item.IsImage ? MaxImageFileBytes : MaxTextFileBytes))
                throw new InvalidDataException("An attachment exceeds its permitted size.");
            total = checked(total + item.Bytes.Length);
            if (item.IsImage && (!supportsImages || !MatchesImageSignature(item.Bytes, item.MediaType)))
                throw new InvalidDataException(item.IsImage && !supportsImages
                    ? "This AI mode does not support image attachments."
                    : "An image attachment has an unsupported or invalid format.");
            if (!item.IsImage && (item.MediaType != "text/plain" || item.Bytes.Any(b => b == 0)))
                throw new InvalidDataException("Text attachments must be valid UTF-8 text/plain files.");
            if (!item.IsImage) _ = new UTF8Encoding(false, true).GetString(item.Bytes);
        }
        if (total > MaxCombinedBytes) throw new InvalidDataException($"Attachments together must not exceed {MaxCombinedBytes / 1024} KiB.");
    }

    internal static string FormatTextForPrompt(AiComposerAttachment attachment)
    {
        if (attachment.IsImage) throw new InvalidOperationException("Image attachments are not text.");
        return $"\n\n[Attached text: {attachment.FileName}]\n```\n{attachment.Text}\n```";
    }

    internal static string SafeDisplayName(string? name)
    {
        string leaf = (name ?? string.Empty).Replace('\\', '/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
        string safe = new string(leaf.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        if (safe.Length > 120)
        {
            // IsLog uses this suffix to prevent the next turn from resending a log.
            string extension = Path.GetExtension(safe);
            if (extension.Length > 20) extension = "";
            int end = 120 - extension.Length;
            if (char.IsHighSurrogate(safe[end - 1])) end--;
            safe = safe[..end] + extension;
        }
        return string.IsNullOrWhiteSpace(safe) ? "attachment" : safe.Trim();
    }

    private static string ImageMediaType(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
        _ => throw new SecurityException("Unsupported image extension.")
    };

    private static bool MatchesImageSignature(ReadOnlySpan<byte> bytes, string mediaType) => mediaType switch
    {
        "image/png" => bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff,
        "image/gif" => bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)),
        "image/webp" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8),
        _ => false
    };
}
