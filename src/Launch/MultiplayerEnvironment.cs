using System.IO;
using System.Security.Cryptography;

namespace LauncherVI;

internal enum MultiplayerEnvironmentIssue
{
    None,
    GameMissing,
    SixMMissing,
    SixMInvalid,
    BuildMismatch,
    UrsaMissing,
    UrsaInvalid,
    VehicleInvalid,
    MenuInvalid,
    LegacyConflict,
    ExtraMods,
    Inaccessible,
}

internal sealed record MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue Issue, int? Build = null)
{
    internal bool IsReady => Issue == MultiplayerEnvironmentIssue.None;
}

/// <summary>Local files only. A valid client does not imply a reachable or compatible third-party server.</summary>
internal static class MultiplayerEnvironment
{
    internal const int OfficialBuild = 214;

    // Ursa V0.9-final (zh-r9, pioneer_2). Neither the activator nor a single-player seat is required.
    private const string Vehicles = "ursa_data/vfs/stream/vehicles/";
    private const string Su7 = Vehicles + "ursa_su7u/addon/ursa_su7u";
    private const string Zeekr = Vehicles + "ursa_zeekr001_batman/addon/ursa_zeekr001_batman";

    private static readonly (string File, string Digest)[] Core =
    [
        ("mods/UrsaBootstrap.dll", "2756754e12cdaa0eff4feb6fe28cb5766a886103256e4f364dcf5c38b14b96da"),
        ("winmm.dll", "2090f6c64b9bc77adce09cdda4184deb26314104c408ef2e20e5de840b491620"),
        ("ursa_data/ursa_engine_v061.dll", "cffdca857b64266e8df5e1debb4a646acd3a26ec54f93fe8417cef4a36dd800e"),
    ];

    private static readonly (string File, string Digest)[] Fleet =
    [
        ("ursa_data/vfs/platform/data/vehiclehandling.zmt", "d9072b1fc781ef412982158d37cf8954cff6b8e939e9726f0ea8a27bc51e2ca2"),
        (Su7 + ".zft", "41766064ef0ef83695f890eb9fe7f2b376ca6431380ccea37530e346d1935b99"),
        (Su7 + "_mid.zft", "03b85c188a5edd3d6d9d5d733450ad8c1505aab117b7cc58104323d638a75582"),
        (Su7 + "_hi.zft", "51cbbe248efdbf92e8de46f64e47a22fff17a04004bc5ca0c3e3a1fee526434b"),
        (Su7 + "_vehicleinfostr.zmt", "d95bda05710c8032c7e00105172759b3f133e5172b5dfb36e3193f40267ea8e8"),
        (Zeekr + ".zft", "292928d5b5ddcaa90b686a07fdaf1d0de7d8313a70c9878a51a95364e37ebc52"),
        (Zeekr + "_mid.zft", "490f8f4b4e06a2cf192438c5c83a4e4da2e9d98739e799d4264570da8d5b07d3"),
        (Zeekr + "_hi.zft", "af637e54730d11b810ece89a5297bf899769324e015974adf516245b93086775"),
        (Zeekr + "_vehicleinfostr.zmt", "5fa4544d9131eeeb7ced895dbc003f42fbc21147b5f6edac7bf97fd227119a99"),
    ];

    // Run off the UI thread. Recheck on the resolved executable at launch, not a cached UI selection.
    internal static MultiplayerEnvironmentResult Inspect(string gameExe, bool isOfficial,
        CancellationToken cancellationToken = default, int[]? allowedBuilds = null, bool fairPlay = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (string.IsNullOrWhiteSpace(gameExe) || !Path.IsPathFullyQualified(gameExe))
                return new(MultiplayerEnvironmentIssue.GameMissing);

            string exe = Path.GetFullPath(gameExe);
            if (Path.GetDirectoryName(exe) is not { } root || !Present(exe))
                return new(MultiplayerEnvironmentIssue.GameMissing);

            var buffer = new byte[64 * 1024];
            string? ReadHash(string relative)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = Path.Combine(root, relative);
                if (!Present(path))
                    return null;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    buffer.Length, FileOptions.SequentialScan);
                if (file.Length is <= 0 or > 128 * 1024 * 1024)
                    return string.Empty;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int bytes;
                while ((bytes = file.Read(buffer)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, bytes);
                }
                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            return Evaluate(isOfficial, ReadHash,
                () => Present(Path.Combine(root, "mods/ursa_core.asi")) ||
                      Present(Path.Combine(root, "plugins/ursa_core.asi")),
                () => HasChineseMenu(root, cancellationToken), allowedBuilds,
                fairPlay ? () => HasExtraMods(root, cancellationToken) : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or CryptographicException)
        {
            return new(MultiplayerEnvironmentIssue.Inaccessible);
        }
    }

    internal static MultiplayerEnvironmentResult Evaluate(bool isOfficial, Func<string, string?> readHash,
        Func<bool> hasLegacy, Func<bool> hasMenu, int[]? allowedBuilds = null, Func<bool>? hasExtraMods = null)
    {
        var client = readHash("mods/sixm.dll");
        var host = readHash("mods/sixm_host.dll");
        if (client is null || host is null)
            return new(MultiplayerEnvironmentIssue.SixMMissing);
        int build = MultiplayerComponentHashes.Identify(client, host);
        if (build is not (214 or 215))
            return new(MultiplayerEnvironmentIssue.SixMInvalid);
        if (allowedBuilds is not null ? !allowedBuilds.Contains(build) : isOfficial && build != OfficialBuild)
            return new(MultiplayerEnvironmentIssue.BuildMismatch, build);
        if (!isOfficial)
            return new(MultiplayerEnvironmentIssue.None, build);
        if (hasLegacy())
            return new(MultiplayerEnvironmentIssue.LegacyConflict, build);
        foreach (var (file, digest) in Core)
        {
            string? actual = readHash(file);
            if (actual is null)
                return new(MultiplayerEnvironmentIssue.UrsaMissing, build);
            if (actual != digest)
                return new(MultiplayerEnvironmentIssue.UrsaInvalid, build);
        }
        if (!hasMenu())
            return new(MultiplayerEnvironmentIssue.MenuInvalid, build);
        foreach (var (file, digest) in Fleet)
            if (readHash(file) != digest)
                return new(MultiplayerEnvironmentIssue.VehicleInvalid, build);
        if (hasExtraMods?.Invoke() == true)
            return new(MultiplayerEnvironmentIssue.ExtraMods, build);
        return new(MultiplayerEnvironmentIssue.None, build);
    }

    // The required DLLs have already passed the checks above. Match the local mod manager's
    // top-level file scope; never load, rename or report the player's additional files.
    internal static bool HasExtraMods(string root, CancellationToken cancellationToken)
    {
        int remaining = 4096;
        foreach (string folder in new[] { "mods", "plugins" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = Path.Combine(root, folder);
            if (!Present(directory, directory: true)) continue;
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new IOException("Too many entries in multiplayer mod directories.");
                if ((item.Attributes & FileAttributes.Directory) != 0 ||
                    item.Extension.ToLowerInvariant() is not (".dll" or ".asi")) continue;
                if (folder == "mods" && item.Name.ToLowerInvariant() is "sixm.dll" or "sixm_host.dll" or "ursabootstrap.dll")
                    continue;
                return true;
            }
        }
        return false;
    }

    // Probe one segment at a time, without following links or treating access errors as missing files.
    private static bool Present(string path, bool directory = false)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string current = Path.GetPathRoot(full)!;
            foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                FileAttributes flags = File.GetAttributes(current);
                if ((flags & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected reparse point in multiplayer installation.");
                if ((flags & FileAttributes.Directory) == 0 && current != full)
                    throw new IOException("Invalid multiplayer directory.");
                if (current == full)
                    return ((flags & FileAttributes.Directory) != 0) == directory;
            }
            return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // The partner specifies seven F8 assets and their types, but provides no individual digests.
    internal static bool HasChineseMenu(string root, CancellationToken cancellationToken)
    {
        string menu = Path.Combine(root, "ursa_data/f8_zh");
        if (!Present(menu, directory: true))
            return false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            MaxRecursionDepth = 8,
        };
        int count = 0;
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FileInfo file in new DirectoryInfo(menu).EnumerateFiles("*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string extension = file.Extension.ToLowerInvariant();
            if (extension is not (".js" or ".html" or ".css") || file.Length == 0)
                continue;
            extensions.Add(extension);
            if (++count >= 7 && extensions.Count == 3)
                return true;
        }
        return false;
    }
}
