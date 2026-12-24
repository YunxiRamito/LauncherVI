using System.IO;
using LauncherVI.Engine;
using System.Text.Json.Nodes;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

internal static class McpLauncherFilePolicy
{
    private static readonly string[] DataSubdirectories = ["logs", "ports", "shader-cache", "save-backups", "downloads", "extras-cache"];
    private static readonly string[] ReadableConfigFiles = ["appearance.json", "window-bounds.json", "widgets.json", "repository-filter.json"];
    private static readonly string[] GameSubdirectories = ["repo", "cache", "shaders", "saves"];

    private static string[] BlockedRoots() =>
        [Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppContext.BaseDirectory.TrimEnd('\\'),
            .. BuiltInPrivatePaths()];

    internal static McpFilePolicy ProtectedPaths() => new([], protectedTrees: BlockedRoots());

    internal static McpFilePolicy Load()
    {
        string defaultData = LauncherPaths.DefaultDataDir;
        var blocked = BlockedRoots();
        var pinnedPolicy = new McpFilePolicy([], protectedTrees: blocked);
        McpLocalPath? root = TryParse(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")?.Trim());
        // Use the same fixed anchor as LauncherPaths, but read via our local handle rules.
        // A remote volume, redirected directory, or unverified anchor supplies no trust.
        root ??= TryParse(TryReadLocalText(Path.Combine(defaultData, "data-root.txt"), pinnedPolicy, 4096)?.Trim());
        root ??= TryParse(defaultData);
        var directories = new List<string>();
        var configFiles = new List<string>();
        if (root is not { Parts.Length: >= 2 } || pinnedPolicy.Blocks(root) || IsBroadRoot(root))
            return pinnedPolicy;

        foreach (string relative in DataSubdirectories) directories.Add(Path.Combine(root.Value, relative));
        foreach (string relative in ReadableConfigFiles) configFiles.Add(Path.Combine(root.Value, relative));
        if (TryReadLocalText(Path.Combine(root.Value, "settings.json"), pinnedPolicy, 256 * 1024) is { } config)
        {
            JsonObject? settings;
            try { settings = JsonNode.Parse(config, documentOptions: new() { MaxDepth = 32 }) as JsonObject; }
            catch (System.Text.Json.JsonException) { settings = null; }
            if (settings?["gameDir"] is JsonValue gameValue && gameValue.TryGetValue<string>(out var game) &&
                TryParse(game) is { Parts.Length: >= 2 } gameRoot && !pinnedPolicy.Blocks(gameRoot) && !IsBroadRoot(gameRoot) &&
                HasOrdinaryGameExecutable(gameRoot))
            {
                foreach (string relative in GameSubdirectories) directories.Add(Path.Combine(gameRoot.Value, relative));
            }
        }
        // DeployRoot and ShaderRoot can be changed by another tool. Only the known
        // Launcher-managed relative folders above inherit trust automatically.
        return new McpFilePolicy(directories, configFiles, blocked);
    }

    private static bool HasOrdinaryGameExecutable(McpLocalPath game)
    {
        try
        {
            using var chain = new Chain(game, game.Parts.Length);
            using var file = Open(chain.Directory, LauncherScan.GameExeName, read: true, missingOk: true);
            return file is { IsDirectory: false, Length: > 0 };
        }
        catch (McpFileFault) { return false; }
    }

    private static string? TryReadLocalText(string name, McpFilePolicy policy, int limit)
    {
        if (TryParse(name) is not { } path || path.Parts.Length < 2 || TryParse(path.Parent) is not { } parent || policy.Blocks(parent)) return null;
        try
        {
            using var chain = new Chain(path, path.Parts.Length - 1);
            using var file = Open(chain.Directory, path.Leaf, read: true, missingOk: true);
            if (file is null || file.Length is < 1 || file.Length > limit) return null;
            byte[] bytes = new byte[(int)file.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = RandomAccess.Read(file.Handle, bytes.AsSpan(offset), offset);
                if (read == 0) return null;
                offset += read;
            }
            if (file.HasStreamsRisk) return null;
            int skip = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
            return new System.Text.UTF8Encoding(false, true).GetString(bytes, skip, bytes.Length - skip);
        }
        catch (Exception ex) when (ex is McpFileFault or IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException) { return null; }
    }

    private static McpLocalPath? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return McpLocalPath.Parse(value); }
        catch (McpFileFault) { return null; }
    }

    private static IEnumerable<string> BuiltInPrivatePaths()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (local.Length > 3)
        {
            foreach (string relative in new[] { "Microsoft", "Google\\Chrome", "Mozilla", "BraveSoftware", "Packages" })
                yield return Path.Combine(local, relative);
        }
        if (roaming.Length > 3) yield return Path.Combine(roaming, "Microsoft");
    }

    internal static bool IsBroadRoot(McpLocalPath root)
    {
        string[] broad = [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)];
        // Drive aliases must not turn a profile or shell folder into a default trusted root.
        return broad.Any(directory => TryParse(directory) is { } path &&
            (path.Value[3..].Equals(root.Value[3..], StringComparison.OrdinalIgnoreCase) ||
             McpFilePolicy.AtOrBelow(path.Value[3..], root.Value[3..])));
    }
}
