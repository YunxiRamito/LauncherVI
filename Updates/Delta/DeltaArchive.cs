using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Updates;

// File-level and binary patches require the same unchanged files. If one is
// unavailable, downloading the other patch cannot repair it.
internal sealed class DeltaBaseMismatchException(Exception inner)
    : IOException("Cannot reuse an unchanged installation file.", inner);

// Only decode an authenticated patch. The caller verifies the complete output
// against the signed full-package hash before handing it to the update helper.
internal static class DeltaArchive
{
    internal const uint Magic = 0x3144564c; // LVD1, little endian
    internal const int MaxFiles = 8192;
    internal const int MaxFileBytes = 64 << 20;
    internal const int MaxExpandedBytes = 256 << 20;
    internal enum Mode : byte { Full, Reuse, Binary }
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static void Rebuild(string patchPath, string installDirectory, string destinationZip, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string output = Path.GetFullPath(destinationZip);
        string relative = Path.GetRelativePath(root, output);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Delta output must be outside the installation.");
        RejectLinks(Path.GetDirectoryName(output)!);
        RejectLinks(Path.GetFullPath(patchPath));
        using var patch = File.OpenRead(patchPath);
        CreateNew(output, zip => Decode(patch, zip, ReadInstalled, cancellationToken));

        byte[] ReadInstalled(string name, int length)
        {
            string file = Path.Combine(root, name);
            RejectLinks(file);
            using var source = File.OpenRead(file);
            if (source.Length != length) throw new InvalidDataException("Installed file length changed.");
            return ReadBytes(source, length);
        }
    }

    private static void RejectLinks(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Delta path contains a link.");
    }

    internal static void CreateNew(string path, Action<Stream> write)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using (file) write(file);
        }
        catch
        {
            TryDeleteTemporary(path);
            throw;
        }
    }

    // A temporary lock must not mask cancellation or invalidate a verified ZIP.
    internal static void TryDeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // LVD1: magic, then one Brotli stream containing the file count followed by
    // (UTF-8 name, length, mode, optional base length + hash, data) records.
    internal static void Decode(Stream patch, Stream zip, Func<string, int, byte[]> readBase, CancellationToken ct)
    {
        using var header = new BinaryReader(patch, Utf8, leaveOpen: true);
        if (header.ReadUInt32() != Magic) throw new InvalidDataException("Unknown delta format.");
        using var body = new BrotliStream(patch, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(body, Utf8, leaveOpen: true);
        using var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = reader.ReadInt32();
        if (count is < 1 or > MaxFiles) throw new InvalidDataException("Invalid delta file count.");
        long expanded = 0;
        long baseBytes = 0;
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            int nameLength = reader.ReadUInt16();
            if (nameLength is 0 or > 4096) throw new InvalidDataException("Invalid delta path length.");
            string name = Utf8.GetString(ReadBytes(body, nameLength));
            int length = reader.ReadInt32();
            ValidateEntry(name, length, names, ref expanded);
            Mode mode = (Mode)reader.ReadByte();
            byte[] data;
            if (mode == Mode.Full)
                data = ReadBytes(body, length);
            else
            {
                int oldLength = reader.ReadInt32();
                if (mode is not (Mode.Reuse or Mode.Binary) || oldLength is < 1 or > MaxFileBytes ||
                    (baseBytes += oldLength) > MaxExpandedBytes || mode == Mode.Reuse && oldLength != length)
                    throw new InvalidDataException("Invalid delta source.");
                byte[] expected = ReadBytes(body, SHA256.HashSizeInBytes);
                byte[] source;
                try
                {
                    source = readBase(name, oldLength);
                    if (source.Length != oldLength || !SHA256.HashData(source).AsSpan().SequenceEqual(expected))
                        throw new InvalidDataException("Installed file does not match the delta base.");
                }
                catch (Exception ex) when (mode == Mode.Reuse && ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    throw new DeltaBaseMismatchException(ex);
                }
                data = mode == Mode.Reuse ? source : DeltaBinary.Apply(reader, source, length, ct);
            }
            WriteEntry(archive, name, data, ct);
        }
        if (body.ReadByte() != -1) throw new InvalidDataException("Unexpected data after delta entries.");
    }

    internal static byte[] ReadBytes(Stream stream, int size)
    {
        byte[] data = new byte[size];
        stream.ReadExactly(data);
        return data;
    }

    internal static void ValidateEntry(string name, long length, HashSet<string> names, ref long expanded)
    {
        if (length is < 0 or > MaxFileBytes || (expanded += length) > MaxExpandedBytes)
            throw new InvalidDataException("Delta entry exceeds the application size limit.");
        if (name.Length > 1024 || !names.Add(name) || name.Split('/').Any(part =>
            part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.Any(c => c < ' ' || "<>:\"\\|?*".Contains(c)) ||
            Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:[.]|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new InvalidDataException("Unsafe or duplicate delta entry.");
    }

    // Make entry metadata and compression input independent of locale and disk layout.
    internal static void WriteEntry(ZipArchive archive, string name, byte[] data, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        entry.ExternalAttributes = 0;
        using Stream output = entry.Open();
        const int blockSize = 128 * 1024;
        for (int offset = 0; offset < data.Length; offset += blockSize)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(data, offset, Math.Min(blockSize, data.Length - offset));
        }
    }
}
