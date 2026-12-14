namespace LauncherVI.Mcp;

internal sealed class McpFileFault(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

internal sealed record McpLocalPath(string Value, string[] Parts)
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '|', '?', '*', '/', '\\'];
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    internal const int MaxLength = 1024;
    internal string Root => Value[..3];
    internal string Leaf => Parts[^1];
    internal string Parent => Parts.Length == 1 ? Root : Value[..^(Leaf.Length + 1)];

    internal static McpLocalPath Parse(string path)
    {
        if (path.Length is < 4 or > MaxLength || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw InvalidPath();
        string[] parts = path[3..].Split('\\');
        if (parts.Length > 32 || parts.Any(part => !SafeName(part))) throw InvalidPath();
        return new McpLocalPath(char.ToUpperInvariant(path[0]) + path[1..], parts);
    }

    internal static bool SafeName(string name)
    {
        if (name.Length is < 1 or > 255 || char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) ||
            name[^1] == '.' || name.IndexOfAny(Invalid) >= 0 || Devices.Contains(name.Split('.')[0].TrimEnd())) return false;
        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            if (char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format) return false;
            if (char.IsHighSurrogate(ch))
            {
                if (++i == name.Length || !char.IsLowSurrogate(name[i]) ||
                    char.GetUnicodeCategory(name, i - 1) == System.Globalization.UnicodeCategory.Format) return false;
            }
            else if (char.IsLowSurrogate(ch)) return false;
        }
        return true;
    }

    private static McpFileFault InvalidPath() => new("invalid_path", "Use an absolute local drive path with ordinary Windows names below the drive root.");
}

internal sealed class McpFilePolicy
{
    private static readonly string[] CriticalRoots = [
        "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "Recovery", "Boot",
        "EFI", "System Volume Information", "$Recycle.Bin", "$WINDOWS.~BT", "$WINDOWS.~WS", "PerfLogs"
    ];
    private static readonly string[] PrivateSegments = [
        ".ssh", ".gnupg", ".git", ".codex", ".claude", ".aws", ".azure", ".kube", "Credentials", "Credential",
        "Protect", "Vault", "Crypto", "Ngc", "Startup", "Crash-Queue", "McpSecurity", "Plugin-Settings", "ai-conversations", "ai-skill-cache", "official-memes", "ai-meme-packs"
    ];
    private static readonly string[] ProtectedFiles = [
        "account-session", "ai-settings", "connection.json", "settings.json", "data-root.txt", "mcp-policy", "mcp-permissions", "ai-skill-bundle.json",
        "file-access-policy", "launcher-policy", "launcher-builds.json", "plugins-prefs.json", "profiles.json", "proxy.json",
        "NTUSER.DAT", "UsrClass.dat", "SAM", "SECURITY", "SYSTEM", "pagefile.sys", "hiberfil.sys", "swapfile.sys",
        "bootmgr", "bootnxt", "boot.ini", "BCD", "Cookies", "Login Data", "Local State", "key4.db", "logins.json"
    ];
    private static readonly string[] ExecutableExtensions = [
        ".exe", ".dll", ".sys", ".com", ".scr", ".msi", ".msp", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".lnk", ".url", ".reg", ".hta", ".cpl", ".py", ".lua", ".asi"
    ];
    private readonly string[] _trustedDirectories;
    private readonly string[] _trustedFiles;
    private readonly string[] _protectedTrees;

    internal McpFilePolicy(IEnumerable<string> trustedDirectories, IEnumerable<string>? trustedFiles = null,
        IEnumerable<string>? protectedTrees = null)
    {
        _trustedDirectories = CanonicalPaths(trustedDirectories).Where(p => p.Parts.Length >= 2).Select(p => p.Value).ToArray();
        _trustedFiles = CanonicalPaths(trustedFiles ?? []).Where(p => p.Parts.Length >= 2).Select(p => p.Value).ToArray();
        // Relative components apply on all volumes, including aliases of the system volume.
        _protectedTrees = CanonicalPaths(protectedTrees ?? []).Select(p => p.Value[3..]).ToArray();
    }

    internal bool IsTrusted(McpLocalPath path, McpFileOperation operation, McpFileTargetRole role)
    {
        bool writes = operation is not (McpFileOperation.List or McpFileOperation.Read) &&
            !(operation == McpFileOperation.Copy && role == McpFileTargetRole.Source);
        if (writes && (ExecutableExtensions.Contains(Path.GetExtension(path.Leaf), StringComparer.OrdinalIgnoreCase) ||
            path.Leaf.Equals("version.json", StringComparison.OrdinalIgnoreCase))) return false;
        return _trustedDirectories.Any(root => AtOrBelow(path.Value, root)) ||
            (!writes && _trustedFiles.Contains(path.Value, StringComparer.OrdinalIgnoreCase));
    }

    internal bool Blocks(McpLocalPath path) =>
        CriticalRoots.Contains(path.Parts[0], StringComparer.OrdinalIgnoreCase) ||
        _protectedTrees.Any(root => AtOrBelow(path.Value[3..], root)) ||
        path.Parts.Any(PrivateName);

    private static bool PrivateName(string part)
    {
        string normalized = part.ToLowerInvariant();
        return PrivateSegments.Contains(part, StringComparer.OrdinalIgnoreCase) ||
            normalized.StartsWith(".mcp-file-", StringComparison.Ordinal) ||
            normalized.StartsWith(".env", StringComparison.Ordinal) ||
            normalized.Contains("credential", StringComparison.Ordinal) ||
            normalized.Contains("secret", StringComparison.Ordinal) ||
            normalized.Contains("token", StringComparison.Ordinal) ||
            normalized.Contains("session", StringComparison.Ordinal) ||
            normalized.Contains("dpapi", StringComparison.Ordinal) ||
            normalized.Contains("api-key", StringComparison.Ordinal) ||
            normalized.EndsWith(".pfx", StringComparison.Ordinal) || normalized.EndsWith(".p12", StringComparison.Ordinal) ||
            normalized.EndsWith(".key", StringComparison.Ordinal) || normalized.EndsWith(".pem", StringComparison.Ordinal) ||
            ProtectedFiles.Any(file => normalized.Equals(file, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(file + ".", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(file + "-", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool AtOrBelow(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        (path.Length > root.Length && path[root.Length] == '\\' && path.StartsWith(root, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<McpLocalPath> CanonicalPaths(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            McpLocalPath parsed;
            try { parsed = McpLocalPath.Parse(path); }
            catch (McpFileFault) { continue; }
            yield return parsed;
        }
    }
}
