using System.IO;

namespace LauncherVI.Engine;

/// <summary>Read-only observations for one installed version. Never repair files or update launch state.</summary>
internal static class RepositoryLaunchCheck
{
    internal static RepositoryVersion? FindVersion(RepositoryRecord? record, string version) =>
        string.IsNullOrWhiteSpace(version) ? null : record?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));

    internal static string ContractKey(RepositoryVersion? version) => version switch
    {
        null => "repoCheckContractUnknown",
        { Launch.IsUsable: false } => "repoCheckNoLaunch",
        { Retired: true } => "repoCheckSnapshot",
        _ => "repoCheckCatalog",
    };

    // Do not probe a network share or expand launch-only variables with guessed values.
    private static bool LocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
            return false;
        string root = Path.GetPathRoot(path)!;
        return new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable
            && !LauncherPaths.HasReparsePoint(root, path);
    }

    internal static string GameKey(RepositoryVersion? version, string gameDir, string gameExe)
    {
        if (version is null || !version.Launch.IsUsable)
            return "repoCheckGameUnknown";
        if (!LauncherVersionContract.NeedsGamePath(version))
            return "repoCheckNoGamePath";
        if (string.IsNullOrWhiteSpace(gameDir))
            return "repoCheckGameUnset";
        if (!LocalDirectory(gameDir))
            return "repoCheckGameUnknown";
        foreach (string name in new[] { gameExe, LauncherGameAssets.ScarlettExecutable })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            string candidate = Path.Combine(gameDir, name.Replace('/', Path.DirectorySeparatorChar));
            if (!LauncherPaths.IsInside(gameDir, candidate) ||
                LauncherPaths.HasReparsePoint(gameDir, Path.GetDirectoryName(candidate)!))
                return "repoCheckGameUnknown";
            if (File.Exists(candidate))
                return (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0
                    ? "repoCheckGameUnknown" : "repoCheckGameFound";
        }
        return "repoCheckGameMissing";
    }

    internal static async Task<string> RequiredKeyAsync(RepositoryVersion? version, string portDir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (version is null) return "repoCheckExtrasUnknown";
        if (version.InvalidRequiredExtras) return "repoCheckExtrasInvalid";
        var required = version.Extras.Where(item => item.Required).ToArray();
        if (required.Length == 0) return "repoCheckNoExtras";
        return await FilesAsync(required, portDir, token).ConfigureAwait(false) switch
        {
            FileState.Invalid => "repoCheckExtrasInvalid",
            FileState.Missing => "repoCheckExtrasMissing",
            FileState.Failed => "repoCheckExtrasFailed",
            FileState.Verified => "repoCheckExtrasVerified",
            _ => "repoCheckExtrasUnknown",
        };
    }

    // Earlier catalogs declare MinGW as optional. Report only file evidence without promoting the dependency.
    internal static async Task<string?> OptionalRuntimeKeyAsync(RepositoryVersion version, string portDir, CancellationToken token)
    {
        var runtime = version.Extras.Where(item => !item.Required && !item.IsMod &&
            item.Id.Equals("mingw-runtime", StringComparison.OrdinalIgnoreCase) &&
            item.Source is { Kind: "files", Files.Count: > 0 }).ToArray();
        if (runtime.Length == 0) return null;
        if (runtime.Length != 1) return "repoCheckRuntimeUnknown";
        return await FilesAsync(runtime, portDir, token).ConfigureAwait(false) switch
        {
            FileState.Missing => "repoCheckRuntimeMissing",
            FileState.Failed => "repoCheckRuntimeFailed",
            FileState.Verified => "repoCheckRuntimeVerified",
            _ => "repoCheckRuntimeUnknown",
        };
    }

    private enum FileState { Unknown, Invalid, Missing, Failed, Verified }

    private static async Task<FileState> FilesAsync(RepositoryExtra[] components, string portDir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!LocalDirectory(portDir) || !Directory.Exists(portDir) || components.Any(item =>
            !item.Target.StartsWith("{installDir}", StringComparison.OrdinalIgnoreCase) ||
            item.Target["{installDir}".Length..].Contains('{')))
            return FileState.Unknown;

        var context = new VersionContractContext { InstallDir = portDir };
        var targets = components.Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context))).ToArray();
        if (!await RepositoryExtras.RequiredTargetsValidAsync(targets, portDir, token).ConfigureAwait(false))
            return FileState.Invalid;
        bool missing = false;
        foreach (var (extra, target) in targets)
        {
            var result = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, portDir).ConfigureAwait(false);
            if (result.IntegrityFailure) return FileState.Failed;
            missing |= !result.Installed;
        }
        return missing ? FileState.Missing : FileState.Verified;
    }
}
