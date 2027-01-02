using System.IO.Compression;
using System.Security.Cryptography;
using static LauncherVI.Updates.DeltaArchive;

namespace LauncherVI.Updates;

internal static class DeltaBuilder
{
    internal static void Canonicalize(string inputZip, string outputZip)
    {
        using var input = ZipFile.OpenRead(inputZip);
        var entries = Index(input);
        CreateNew(outputZip, stream =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var entry in entries.Values.OrderBy(e => e.FullName, StringComparer.Ordinal))
                WriteEntry(archive, entry.FullName, ReadEntry(entry), CancellationToken.None);
        });
    }

    internal static void Build(string oldZip, string targetZip, string patchPath, bool filesOnly = false,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        using var baseline = ZipFile.OpenRead(oldZip);
        using var target = ZipFile.OpenRead(targetZip);
        var sources = Index(baseline);
        var entries = Index(target);
        CreateNew(patchPath, stream =>
        {
            using (var header = new BinaryWriter(stream, Utf8, leaveOpen: true))
                header.Write(Magic);
            using (var body = new BrotliStream(stream, level, leaveOpen: true))
            using (var writer = new BinaryWriter(body, Utf8))
            {
                writer.Write(entries.Count);
                foreach (var entry in entries.Values.OrderBy(e => e.FullName, StringComparer.Ordinal))
                {
                    byte[] source = sources.TryGetValue(entry.FullName, out var old) ? ReadEntry(old) : [];
                    WriteRecord(writer, entry.FullName, ReadEntry(entry), source, filesOnly);
                }
            }
            stream.Position = 0;
            Verify(sources, targetZip, stream);
        });
    }

    private static void WriteRecord(BinaryWriter writer, string name, byte[] data, byte[] source, bool filesOnly)
    {
        byte[] path = Utf8.GetBytes(name);
        writer.Write(checked((ushort)path.Length));
        writer.Write(path);
        writer.Write(data.Length);
        if (source.Length > 0 && data.AsSpan().SequenceEqual(source))
            WriteSource(Mode.Reuse);
        else if (!filesOnly && DeltaEncoder.TryEncode(source, data) is { } delta)
        {
            WriteSource(Mode.Binary);
            writer.Write(delta);
        }
        else
        {
            writer.Write((byte)Mode.Full);
            writer.Write(data);
        }

        void WriteSource(Mode mode)
        {
            writer.Write((byte)mode);
            writer.Write(source.Length);
            writer.Write(SHA256.HashData(source));
        }
    }

    internal static void Verify(string oldZip, string targetZip, string patchPath)
    {
        using var baseline = ZipFile.OpenRead(oldZip);
        using var patch = File.OpenRead(patchPath);
        Verify(Index(baseline), targetZip, patch);
    }

    private static void Verify(Dictionary<string, ZipArchiveEntry> sources, string targetZip, Stream patch)
    {
        using var target = File.OpenRead(targetZip);
        using var rebuilt = new MemoryStream();
        Decode(patch, rebuilt, (name, size) => sources.TryGetValue(name, out var source) && source.Length == size
            ? ReadEntry(source) : throw new InvalidDataException("Missing delta base entry."), CancellationToken.None);
        rebuilt.Position = 0;
        if (target.Length != rebuilt.Length || !SHA256.HashData(target).AsSpan().SequenceEqual(SHA256.HashData(rebuilt)))
            throw new InvalidDataException("Delta did not reproduce the exact target ZIP. Canonicalize it before signing.");
    }

    private static Dictionary<string, ZipArchiveEntry> Index(ZipArchive archive)
    {
        if (archive.Entries.Count is 0 or > MaxFiles) throw new InvalidDataException("Invalid ZIP entry count.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            ValidateEntry(entry.FullName, entry.Length, names, ref expanded);
            if (((entry.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000) ||
                (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Only regular files can be included in an update.");
        }
        return archive.Entries.ToDictionary(e => e.FullName, StringComparer.Ordinal);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
        byte[] bytes = ReadBytes(input, checked((int)entry.Length));
        if (input.ReadByte() != -1) throw new InvalidDataException("ZIP entry exceeds its declared length.");
        return bytes;
    }
}
