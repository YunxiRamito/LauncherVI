using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>The native overlay keeps its settings id, but is never a drop-in plugin.</summary>
internal static class DanmakuWidgetPackage
{
    private const string Id = PluginStartupPolicy.DanmakuId;
    private const string AssemblyFile = "LauncherV.Danmaku.dll";
    private const string EntryType = "LauncherV.Danmaku.DanmakuPlugin";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // SHA-256 of files in historical launcher release ZIPs. Both 0.4.2 builds
    // shipped. Never infer ownership from a filename or a workshop label alone.
    private static readonly HashSet<string> OfficialAssemblies = new(StringComparer.Ordinal)
    {
        "E0524B035486DAA9ED6A58E7A79AC6D4CC61772E6FCA6DBFFC64C539AC206036", // 0.3.6
        "73775F3E56AA64ECFB9D1183385C9D03B1D91155AE6E2599E26F5E16CA8B4490", // 0.4.0
        "6747FB0D8CD18D1CD54755E8037298B606C144D8F1617DFE2EC6108FA7D95BE0",
        "BDADB41E1DF2EB217A90A8956F11560FA1B5250139753AB14F7FA120607B70EC",
        "AFF575E32894BF0E8B2CB42AAEAA6199F5904E612003188B11AFA07819A2B483",
        "CF10FCF7AD31E1E0FD9A57368A3F8D661B2D876E25BAC1D8BABB381747567C34",
        "B8B33F27CC9D7C71C329BC4655D5782BF7107B1FED8E0F6FA7FCD8F75EF42CFC",
        "4B4E5B71117BCB21D5E174BAA33A721A4E3AAFCB407707A35844DCB027EA356E",
        "16946FF5A0537C4330A6954F88E0149BF9BC76920369568F92918BFF5B63ACFC",
        "6F5DCF92D9CA7F16087EB10805AE8853B4FBFE2A7FE3FA5B5932A391A3342246",
        "23C1CF4089441AAB374E8C4D661068F71C3BB7CA8499BB73D3E2314C715ADD02", // 0.4.8
    };
    private const string OldManifest = "1C32E4FCD0E1974F9C0CA115AEE82E88C871EABFB0DCDCB3F405468250BC3857";
    private const string LastManifest = "2DF07036CB96EEC603E30AA38601448A229CD12899A25B4BF58BDABFAE9FECD6";
    private const string Dependencies = "226548BAACB307DF48A741FA3FC31BFAAD98335C8E4348C6DCC1FF92B44869B4";

    internal static string Folder(string install) => Path.Combine(install, "widgets", Id);
    internal static bool ReservedId(string? id) => string.Equals(id?.Trim(), Id, StringComparison.OrdinalIgnoreCase);

    internal static bool MayLoad(PluginManifest manifest, string folder, string install, bool isBuiltIn)
    {
        if (!string.Equals(Path.GetFullPath(folder), Path.GetFullPath(Folder(install)), StringComparison.OrdinalIgnoreCase))
            return !ReservedId(manifest.Id);
        return isBuiltIn && manifest.Id == Id && manifest.EntryAssembly == AssemblyFile &&
            manifest.EntryType == EntryType && manifest.Overlay && HasWidgetFiles(folder);
    }

    private static bool FileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or BadImageFormatException;

    // Check from the volume down. A junction in either legacy root is never
    // followed, even when the final file looks exactly like our original.
    private static bool Plain(string path, bool directory = false)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string current = Path.GetPathRoot(full)!;
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                var attributes = File.GetAttributes(current);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (current == full) return attributes.HasFlag(FileAttributes.Directory) == directory;
            }
        }
        catch (Exception ex) when (FileError(ex)) { }
        return false;
    }

    internal static bool HasWidgetFiles(string folder) =>
        Plain(Path.Combine(folder, PluginContract.ManifestFileName)) && Plain(Path.Combine(folder, AssemblyFile));

    private static string Hash(string path)
    {
        if (!Plain(path)) return "";
        using var input = File.OpenRead(path);
        return input.Length is > 0 and <= 16 * 1024 * 1024 ? Convert.ToHexString(SHA256.HashData(input)) : "";
    }

    private static PluginManifest? ReadManifest(string folder)
    {
        string path = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!Plain(path)) return null;
        using var stream = File.OpenRead(path);
        return stream.Length is > 0 and <= 128 * 1024 ? JsonSerializer.Deserialize<PluginManifest>(stream, Json) : null;
    }

    // Also verify disabled widgets without executing their code or connecting to the network.
    private static bool VerifiedReplacement(string install, string widget)
    {
        if (ReadManifest(widget) is not { } manifest || !manifest.IsLoadable(out _) ||
            !MayLoad(manifest, widget, install, true) || !Plain(Path.Combine(widget, "LauncherV.Danmaku.deps.json")))
            return false;
        using var stream = File.OpenRead(Path.Combine(widget, AssemblyFile));
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return false;
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly || reader.GetString(reader.GetAssemblyDefinition().Name) != "LauncherV.Danmaku") return false;
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (reader.GetString(type.Namespace) != "LauncherV.Danmaku" || reader.GetString(type.Name) != "DanmakuPlugin") continue;
            foreach (var implementation in type.GetInterfaceImplementations())
            {
                var iface = reader.GetInterfaceImplementation(implementation).Interface;
                if (iface.Kind != HandleKind.TypeReference) continue;
                var reference = reader.GetTypeReference((TypeReferenceHandle)iface);
                if (reader.GetString(reference.Namespace) == "LauncherVI.Plugins" &&
                    reader.GetString(reference.Name) == "IOverlaySurfaceProvider") return true;
            }
        }
        return false;
    }

    internal static void Cleanup(string install, string data, Action<string> log)
    {
        string widget = Folder(install);
        try { if (!VerifiedReplacement(install, widget)) return; }
        catch (Exception ex) when (FileError(ex) || ex is InvalidOperationException) { return; }
        // Legacy settings resolution also looks in the user root first.
        foreach (string root in new[] { data, install }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string old = Path.Combine(root, PluginContract.PluginDirectoryName, Id);
                if (!HasWidgetFiles(old) || ReadManifest(old) is not { } manifest ||
                    manifest.Id != Id || manifest.Version != "1.2.0" || manifest.Name != "原生弹幕" ||
                    manifest.EntryAssembly != AssemblyFile || manifest.EntryType != EntryType || !manifest.Overlay ||
                    (manifest.Author, manifest.ContractVersion) is not (("LauncherV", 9) or ("Launcher VI", 5)))
                    continue;
                // The workshop entry labelled Launcher VI / v5 was metadata only.
                // A standalone copy with no known release digest stays on disk.
                string file = Path.Combine(old, AssemblyFile);
                string descriptor = Path.Combine(old, PluginContract.ManifestFileName);
                string assemblyHash = Hash(file), manifestHash = Hash(descriptor);
                if (!OfficialAssemblies.Contains(assemblyHash) || manifestHash is not (OldManifest or LastManifest))
                    continue;
                if (!PreserveSettings(data, old)) continue;

                // Do not enumerate or recursively delete an old plugin tree. Only
                // remove a known asset when the new copy is byte-for-byte identical.
                string assets = Path.Combine(old, "assets", "whale");
                if (Plain(assets, directory: true))
                {
                    var files = Enumerable.Range(1, 60).Select(i => $"whale_{i:000}.png")
                        .Concat(["LICENSE.txt", "README.md", "whale_2.png", "whale_3.png", "whale_4.png"]);
                    foreach (var name in files)
                    {
                        string source = Path.Combine(assets, name);
                        string shipped = Path.Combine(widget, "assets", "whale", name);
                        if (Plain(source)) DeleteMatching(source, Hash(shipped));
                    }
                    RemoveEmpty(assets);
                    RemoveEmpty(Path.Combine(old, "assets"));
                }
                DeleteMatching(Path.Combine(old, "LauncherV.Danmaku.deps.json"), Dependencies);
                if (!DeleteMatching(file, assemblyHash)) continue;
                DeleteMatching(descriptor, manifestHash);
                RemoveEmpty(old);
                log("已清理旧版官方弹幕文件，保留用户设置和其他文件。");
            }
            catch (Exception ex) when (FileError(ex)) { log($"旧版弹幕文件保留：{ex.GetType().Name}"); }
        }
    }

    private static bool PreserveSettings(string data, string old)
    {
        string legacy = Path.Combine(old, "settings.json");
        if (!File.Exists(legacy)) return true;
        if (!Plain(legacy) || !Plain(data, directory: true)) return false;
        string dir = Path.Combine(data, "plugin-settings");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        if (!Plain(dir, directory: true)) return false;
        string primary = Path.Combine(dir, Id + ".json");
        if (File.Exists(primary)) return Plain(primary);
        using (var stream = File.OpenRead(legacy))
        {
            if (stream.Length > 1024 * 1024 || JsonSerializer.Deserialize<Dictionary<string, string>>(stream, Json) is null)
                return false;
        }
        File.Copy(legacy, primary, overwrite: false);
        return true;
    }

    private static bool DeleteMatching(string file, string expected)
    {
        if (expected.Length == 0 || Hash(file) != expected) return false;
        File.Delete(file);
        return true;
    }

    private static void RemoveEmpty(string path)
    {
        if (Plain(path, directory: true) && !Directory.EnumerateFileSystemEntries(path).Any())
            Directory.Delete(path, recursive: false);
    }
}
