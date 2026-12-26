using System.IO.Compression;
using System.Net.Http;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    private const string QuitId = "community.native-quit";
    private const string FirstPersonId = "community.native-first-person";
    internal const string KeroseneId = "community.kerosene";
    private const string ViceHookId = "community.vicehook";

    private static string? NativePlugin(string id) => id switch
    {
        QuitId => "NativeQuit",
        FirstPersonId => "NativeFirstPerson",
        _ => null
    };

    // A bundle may not quietly replace an externally disabled component, nor install
    // a second copy when the runner already discovers a different mods directory.
    private static bool ViceHookReserved(string root) =>
        ViceHookFiles.Keys.Select(Path.GetFileName).Any(name =>
            Occupied(Path.Combine(root, "mods", name + ".off")) ||
            Occupied(Path.Combine(root, "bin", "mods", name!)) ||
            Occupied(Path.Combine(root, "bin", "mods", name + DisabledSuffix)) ||
            Occupied(Path.Combine(root, "bin", "mods", name + ".off")));

    private static bool NeedsViceHookBridge(string id) =>
        id.Equals("community.leonidasub", StringComparison.OrdinalIgnoreCase) || id == KeroseneId;

    // Apply the same author preference on install, sync, update and repair. The SHA-keyed
    // cache and CC authorization still belong to the regular package downloader.
    private static Task<(bool Ok, string Error, string Sha256)> DownloadItemAsync(
        WorkshopItem item, Uri uri, string path, IProgress<double>? progress,
        CancellationToken cancellation, HttpClient? client, string language)
    {
        bool github = item.PackageHosting == "github" && item.Kind == "mod";
        bool native = github && NativePlugin(item.Id) != null;
        bool fallback = native && item.Id == QuitId && uri.AbsolutePath.Equals(
            $"/0xAuro/NativeQuit/releases/download/v{item.Version}/NativeQuit-v{item.Version}.zip",
            StringComparison.Ordinal);
        return DownloadAndVerifyAsync(uri, path, item.PackageSha256, LeonidaProgramProgress(item, progress),
            cancellation, client, language, item.SizeBytes, item.PackageHosting,
            githubFirst: native || (github && item.Id is ViceHookId or KeroseneId), allowGithubFallback: fallback);
    }

    // Pinned to 0x000NULL/vicehook v0.31.0 vicehook-bundle.json. Neither the SDK
    // nor other bin/ entries (including the proxy loader) belong in mods/.
    private static readonly Dictionary<string, (long Size, string Hash)> ViceHookFiles = new(StringComparer.Ordinal)
    {
        ["bin/ViceHook.dll"] = (3031312, "81faa8379dff5af0fbd7de00aa120a9d9850e8a6c6912f29d3ba2862ac433adc"),
        ["bin/ViceMenu.asi"] = (6561032, "70635db9961df160e433fb4684884271099dccd2faa967a7b2664d231f9f7342"),
        ["bin/ViceLua.asi"] = (2997512, "db1388792fe29ff33aa67035aea2040fac87af3a38020d723d608c9931738f11"),
        ["bin/ViceLuau.asi"] = (3243792, "e7383126f00648080f8e2deaf832ec48a7b745780bd244311b259967ce77d2af")
    };

    private static bool ValidBundle(string id, string version, string digest, ResolvedModDeployMode mode) =>
        id switch
        {
            ViceHookId => mode == ResolvedModDeployMode.NativeModsDir && version == "0.31.0" &&
                digest == "f28c4b142b94ff1127463a40ebeed7840bb9ad4f5985aed4bb51d05098b0f367",
            KeroseneId => mode == ResolvedModDeployMode.VisePlugins &&
                ModMenu.IsReviewedKeroseneRelease(version, digest),
            _ => true
        };

    // Translate only reviewed Workshop packages. Local import, migration and ordinary
    // VISE archives keep their existing layout and validation rules.
    private static void MapUpstreamEntries(string id, List<(ZipArchiveEntry Entry, string NormName)> files,
        ZipArchive archive)
    {
        if (NativePlugin(id) is { } name)
        {
            if (!files.Any(f => f.NormName.EndsWith(".asi", StringComparison.OrdinalIgnoreCase) &&
                                !f.NormName.Contains('/'))) return; // existing Workshop packages
            if (archive.Entries.Count != 2 || files.Count != 2 ||
                !files.Select(f => f.Entry.FullName).ToHashSet(StringComparer.Ordinal)
                    .SetEquals([name + ".asi", name + ".ini"]))
                throw new InvalidDataException("Invalid Native ASI package.");
            for (int i = 0; i < files.Count; i++)
                files[i] = (files[i].Entry, "plugins/" + files[i].NormName);
        }
        else if (id == KeroseneId)
        {
            files.RemoveAll(f => f.NormName != "mods/Kerosene.asi" &&
                (!f.NormName.StartsWith("mods/Kerosene/", StringComparison.Ordinal) ||
                 f.NormName.Split('/').Any(part => part is ".data" or "updater" or "update.bat" or "update.sh")));
            // 0.15 uses the game's Pricedown font. Check the plugin and resource layout instead
            // of counting glyphs. Never install bundled loaders, updaters or player settings.
            if (files.Count(f => f.NormName == "mods/Kerosene.asi") != 1 ||
                !files.Any(f => f.NormName == "mods/Kerosene/locales/en-US.ini") ||
                files.Any(f => f.NormName != "mods/Kerosene.asi" &&
                    (Path.GetExtension(f.NormName) is not (".png" or ".txt" or ".ini" or ".json") ||
                     f.NormName.Equals("mods/Kerosene/settings.ini", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Invalid Kerosene package layout.");
            for (int i = 0; i < files.Count; i++)
                files[i] = (files[i].Entry, "plugins/" + files[i].NormName["mods/".Length..]);
        }
        else if (id == ViceHookId)
        {
            files.RemoveAll(f => !ViceHookFiles.ContainsKey(f.Entry.FullName));
            if (files.Count != ViceHookFiles.Count || files.Select(f => f.Entry.FullName).Distinct().Count() != files.Count)
                throw new InvalidDataException("Incomplete ViceHook bundle.");
            for (int i = 0; i < files.Count; i++)
            {
                var entry = files[i].Entry;
                if (entry.Length != ViceHookFiles[entry.FullName].Size)
                    throw new InvalidDataException("ViceHook bundle size mismatch.");
                files[i] = (entry, "mods/" + entry.Name);
            }
        }
    }
}
