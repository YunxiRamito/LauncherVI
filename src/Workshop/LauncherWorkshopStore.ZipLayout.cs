using System.IO.Compression;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    // A single release folder is not sufficient evidence. Require a DLL or ASI
    // directly in the declared loader directory, not in a nested data tree.
    private static string? NativeZipRoot(string path)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        const string loader = "DLL_Loader/dlls/";
        int end = path.LastIndexOf('/') + 1;
        if (end == 0 || path.Length <= end + 4 ||
            !(path.EndsWith(".dll", comparison) || path.EndsWith(".asi", comparison))) return null;
        string root = path[..end];
        if (root.Equals(loader, comparison)) return root;
        int first = root.IndexOf('/');
        string layout = root[(first + 1)..];
        if (!layout.Equals("mods/", comparison) && !layout.Equals(loader, comparison)) return null;
        return root[..first].ToLowerInvariant() is "mods" or "dll_loader" or "proxy" or "plugins" or "scripts" or "vise" or "bin"
            ? null : root;
    }

    private static bool NativeZipDocumentation(string root, string path)
    {
        int start = path.LastIndexOf('/') + 1;
        if (!root.StartsWith(path[..start], StringComparison.OrdinalIgnoreCase)) return false;
        string name = path[start..].ToLowerInvariant();
        return Path.GetFileNameWithoutExtension(name) is "readme" or "license" or "notice" or "changelog" &&
            Path.GetExtension(name) is "" or ".txt" or ".md" or ".rst";
    }

    // Normalize the source only. Both preview and publication still route the
    // resulting mods/ paths through the target build's existing loader rules.
    private static void NormalizeNativeZip(ZipArchive archive,
        List<(ZipArchiveEntry Entry, string NormName)> files, HashSet<string> proxySet)
    {
        string? root = files.Select(f => NativeZipRoot(f.NormName)).FirstOrDefault(p => p != null);
        if (root == null) return;

        // Validate original names (including directories) before stripping any
        // prefix. A file may not double as a directory, in either entry order.
        var paths = files.Select(f => f.NormName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count != files.Count) throw new InvalidDataException("Duplicate native Mod ZIP entry.");
        foreach (var entry in archive.Entries)
        {
            string raw = entry.FullName.Replace('\\', '/');
            bool directory = raw.EndsWith('/');
            if (!LocalModMigration.SafeRelative(directory ? raw[..^1] : raw) || (directory && entry.Length != 0) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("Unsafe native Mod ZIP entry.");
            for (int i = raw.IndexOf('/'); i >= 0; i = raw.IndexOf('/', i + 1))
                if (paths.Contains(raw[..i])) throw new InvalidDataException("Conflicting native Mod ZIP paths.");
        }

        for (int i = 0; i < files.Count; i++)
        {
            var (entry, path) = files[i];
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                if (NativeZipDocumentation(root, path)) continue;
                throw new InvalidDataException("Mixed native Mod ZIP layouts.");
            }
            string relative = path[root.Length..];
            if (relative.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) || proxySet.Contains(relative))
                throw new InvalidDataException("Unexpected native Mod ZIP entry.");
            files[i] = (entry, "mods/" + relative);
        }
    }
}
