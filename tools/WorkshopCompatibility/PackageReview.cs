using System.IO.Compression;
using System.Security.Cryptography;
using LauncherVI;

internal static class PackageReview
{
    internal static void Check(WorkshopCompatibilityEntry entry, string path)
    {
        // Check the same open file that is inspected below. Never extract or execute a package.
        using var stream = File.OpenRead(path);
        bool subtitles = entry.Id == "community.leonidasub";
        if (stream.Length <= 0 || stream.Length > (subtitles ? 16L << 20 : 1L << 30) ||
            !Matches(stream, entry.PackageSha256))
            throw new ReviewException($"ZIP size or digest mismatch for {entry.Id} {entry.Version}.");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in zip.Entries)
        {
            string name = file.FullName.TrimEnd('/');
            int type = file.ExternalAttributes >> 16 & 0xf000;
            if (type != 0 && type != (file.Name.Length == 0 ? 0x4000 : 0x8000) ||
                (file.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                name.IndexOfAny(['\\', ':', '\0']) >= 0 ||
                name.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) ||
                !seen.Add(name))
                throw new ReviewException("Unsafe or duplicate ZIP entry.");
        }

        if (subtitles)
            CheckLeonidaSub(zip, entry);
        else if (entry.Id == "community.kerosene")
            CheckKerosene(zip);
        else
            throw new ReviewException("Unsupported compatibility entry.");
    }

    private static bool Matches(Stream stream, string digest) =>
        Convert.ToHexString(SHA256.HashData(stream)).Equals(digest, StringComparison.OrdinalIgnoreCase);

    private static void CheckLeonidaSub(ZipArchive zip, WorkshopCompatibilityEntry entry)
    {
        const string asi = "plugins/LeonidaSub.asi", example = "plugins/LeonidaSub.example.toml";
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "WORKSHOP.txt", "CHANGELOG.md", "LICENSE", "NOTICE.md", "README.en.md", "README.md",
            "THIRD-PARTY-LICENSES.txt", asi, example
        };
        if (zip.Entries.Count != expected.Count)
            throw new ReviewException("Expected the final LeonidaSub VISE archive.");
        foreach (var file in zip.Entries)
        {
            if (!expected.Remove(file.FullName) ||
                (file.FullName == asi ? file.Length != entry.AsiBytes : file.Length is <= 0 or > 512 * 1024))
                throw new ReviewException("Unexpected LeonidaSub layout or entry size.");
            if (file.FullName is asi or example)
            {
                using var content = file.Open();
                if (!Matches(content, file.FullName == asi ? entry.AsiSha256 : entry.ExampleSha256))
                    throw new ReviewException("LeonidaSub plugin or example digest mismatch.");
            }
            if (file.FullName == "WORKSHOP.txt")
            {
                using var reader = new StreamReader(file.Open());
                const string prefix = "Subtitle-Manifest-SHA256:";
                var markers = reader.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r'))
                    .Where(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (!markers.SequenceEqual([prefix + " " + entry.SubtitleManifestSha256]))
                    throw new ReviewException("LeonidaSub subtitle manifest marker mismatch.");
            }
        }
    }

    private static void CheckKerosene(ZipArchive zip)
    {
        // Match the LARP bundle layout. The loader and upstream updater are never deployed.
        if (zip.GetEntry("mods/Kerosene.asi") is not { Length: > 0 } ||
            zip.GetEntry("mods/Kerosene/locales/en-US.ini") is not { Length: > 0 })
            throw new ReviewException("Expected the Kerosene LARP archive.");
        foreach (var file in zip.Entries)
        {
            string name = file.FullName;
            if (file.Name.Length == 0 || !name.StartsWith("mods/Kerosene/", StringComparison.Ordinal) ||
                name.Split('/').Any(part => part is ".data" or "updater" or "update.bat" or "update.sh"))
                continue;
            if (Path.GetExtension(name) is not (".png" or ".txt" or ".ini" or ".json") ||
                name.Equals("mods/Kerosene/settings.ini", StringComparison.OrdinalIgnoreCase))
                throw new ReviewException("Unexpected Kerosene resource or player configuration.");
        }
    }
}
