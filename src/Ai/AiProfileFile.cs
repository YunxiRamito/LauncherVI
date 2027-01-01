using System.IO;
using System.Text;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// Only the launcher's exact profile files are eligible. In particular, a new path supplied by a
// remote profile is not a new write authorization. Keep directory handles pinned during replacement.
internal sealed record AiProfileFile(string FileName, string? Original)
{
    internal static string Resolve(PortLaunchProfile profile, bool bindings, string data, string install)
    {
        var spec = bindings ? profile.Storage.ControlsIni : profile.Storage.SettingsIni;
        if (spec == null || spec.FallbackPaths.Count != 0 || profile.Storage.DataLayout != "direct" ||
            profile.Storage.TitleId != LauncherPortIniStore.DefaultTitleId ||
            !(bindings ? (profile.Id, spec.BaseDir, spec.RelativePath) is
                ("vodka" or "larp-d", "dataDir", "bindings.ini") or
                ("revictory", "localAppData", @"{localAppData}\revictory\bindings.txt")
                : (spec.BaseDir == "" && spec.RelativePath == @"{titleId}\settings.ini")
                  || (profile.Id == "enginehook" && spec.BaseDir == "dataDir"
                      && spec.RelativePath == @"enginehook\enginehook-settings.ini")))
            throw new InvalidDataException();
        string file = bindings
            ? LauncherPortIniStore.ResolveControlsIniPath(profile, data, install)
            : LauncherPortIniStore.ResolveSettingsIniPath(profile, data, install);
        string expected = bindings ? profile.Id switch
        {
            "vodka" or "larp-d" => Path.Combine(data, "bindings.ini"),
            "revictory" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "revictory", "bindings.txt"),
            _ => ""
        } : profile.Id == "enginehook"
            ? Path.Combine(data, "enginehook", "enginehook-settings.ini")
            : Path.Combine(data, LauncherPortIniStore.DefaultTitleId, "settings.ini");
        if (expected.Length == 0 || !file.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return file;
    }

    internal static AiProfileFile Read(string file)
    {
        var path = McpLocalPath.Parse(file);
        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
        return new(file, Read(chain.Directory, path.Leaf));
    }

    private static string? Read(McpWindowsFiles.Node dir, string leaf)
    {
        using var node = McpWindowsFiles.Open(dir, leaf, read: true, missingOk: true);
        if (node == null) return null;
        if (node.IsDirectory || node.HasStreamsRisk || node.Length > 65536) throw new InvalidDataException();
        byte[] raw = new byte[(int)node.Length];
        for (int i = 0; i < raw.Length;)
        {
            int n = RandomAccess.Read(node.Handle, raw.AsSpan(i), i);
            if (n == 0) throw new EndOfStreamException();
            i += n;
        }
        string text = new UTF8Encoding(false, true).GetString(raw);
        if (text.Contains('\0')) throw new InvalidDataException();
        return text;
    }

    internal PortIniDocument Parse() => PortIniDocument.Parse(Original ?? "");

    internal bool Apply(AiDeepSettings.Change change, Func<bool> active)
    {
        var path = McpLocalPath.Parse(FileName);
        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
        var ini = Parse();
        if (change.Remove) ini.Remove(change.Section, change.Key);
        else ini.Set(change.Section, change.Key, change.After);
        var updated = ini.Serialize();
        if (Encoding.UTF8.GetByteCount(updated) > 65536 || !active() || Read(chain.Directory, path.Leaf) != Original)
            return false;
        if (Original == null)
        {
            // Preserve a file that appeared after inspection. Rename never replaces an existing leaf.
            using var temp = McpWindowsFiles.Create(chain.Directory, $"{Guid.NewGuid():N}.tmp", directory: false);
            try
            {
                RandomAccess.Write(temp.Handle, Encoding.UTF8.GetBytes(updated), 0);
                RandomAccess.FlushToDisk(temp.Handle);
                McpWindowsFiles.Rename(temp, chain.Directory, path.Leaf);
            }
            catch { McpWindowsFiles.Delete(temp); throw; }
        }
        else ini.SaveAtomic(FileName);
        return Read(chain.Directory, path.Leaf) == updated;
    }
}
