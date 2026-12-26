using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace LauncherVI.Engine;

/// <summary>Catalog build matched by executable SHA-256.</summary>
internal sealed record CatalogExeMatch(
    string Repo,
    string Version,
    string VersionDisplay,
    string BuildId,
    string EntryPoint,
    string Sha256);

/// <summary>One unregistered local folder discovered in the ports root or chosen by the user.</summary>
internal sealed class LocalPortCandidate
{
    internal string Directory { get; init; } = string.Empty;
    internal string ExecutablePath { get; init; } = string.Empty;
    internal IReadOnlyList<string> Executables { get; init; } = [];
    internal string RelativeExe { get; init; } = string.Empty;
    internal string Sha256 { get; init; } = string.Empty;
    internal long FileSizeBytes { get; init; }
    internal CatalogExeMatch? Match { get; init; }
    internal string SuggestedRepo { get; init; } = string.Empty;
    internal string SuggestedVersion { get; init; } = string.Empty;
    internal string SuggestedBuildId { get; init; } = string.Empty;
    internal bool MatchedByHash => Match is not null;
}

internal sealed class PortAdoptOutcome
{
    internal InstalledPort? Port { get; init; }
    internal InstalledBuild? Build { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal string? ErrorKey { get; init; }
    internal bool Ok => Port is not null && Build is not null && ErrorKey is null && Error.Length == 0;
}

/// <summary>
/// Scans unregistered local port directories (inside <c>ports/</c> or anywhere on disk),
/// matches official catalog builds by executable SHA-256, and registers them as adopted builds
/// (<c>Source = "adopt"</c>) without copying or overwriting user files.
/// </summary>
internal static class LauncherPortAdoption
{
    private const int MaxScanDepth = 3;

    internal static Dictionary<string, CatalogExeMatch> BuildSha256Index(RepositoryCatalog? catalog)
    {
        var index = new Dictionary<string, CatalogExeMatch>(StringComparer.OrdinalIgnoreCase);
        if (catalog is null)
            return index;

        foreach (var repository in catalog.Repositories)
        {
            foreach (var version in repository.Versions)
            {
                foreach (var build in version.Builds)
                {
                    string sha = build.Asset.Sha256;
                    if (!RepositoryDownloader.IsSha256(sha))
                        continue;
                    index.TryAdd(sha, new CatalogExeMatch(
                        repository.Repo,
                        version.Name,
                        version.DisplayName,
                        build.Id,
                        build.Asset.EntryPoint.Length > 0 ? build.Asset.EntryPoint : build.Asset.FileName,
                        sha.ToLowerInvariant()));
                }
            }
        }
        return index;
    }

    internal static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static LocalPortCandidate? InspectDirectory(
        string directory,
        RepositoryCatalog? catalog,
        string? preferredExe = null,
        IReadOnlyDictionary<string, CatalogExeMatch>? shaIndex = null,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return null;

        string fullDir;
        try
        {
            fullDir = NormalizeDir(directory);
            if (!Directory.Exists(fullDir) || IsReparsePoint(fullDir) || IsRootDrive(fullDir))
                return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var executables = ListExecutables(fullDir);
        string? selected = string.IsNullOrWhiteSpace(preferredExe) ? executables.FirstOrDefault() : preferredExe;
        if (selected is null || !LauncherPaths.TryResolveFileInside(fullDir, selected, out string exe))
            return null;
        string relative = LauncherExe.RelativeExe(fullDir, exe).Replace('\\', '/');
        if (!executables.Contains(relative, StringComparer.OrdinalIgnoreCase))
            return null;

        string sha;
        long size;
        try
        {
            var info = new FileInfo(exe);
            if (!info.Exists)
                return null;
            size = info.Length;
            sha = ComputeSha256(exe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var index = shaIndex ?? BuildSha256Index(catalog);
        index.TryGetValue(sha, out var match);

        string suggestedRepo = match?.Repo ?? InferRepoFromDirectory(fullDir, catalog);
        string suggestedVersion = match?.Version ?? InferVersionFromDirectory(fullDir, suggestedRepo);
        string suggestedBuildId = match?.BuildId ?? "adopt";

        return new LocalPortCandidate
        {
            Directory = fullDir,
            ExecutablePath = exe,
            RelativeExe = relative,
            Executables = executables,
            Sha256 = sha,
            FileSizeBytes = size,
            Match = match,
            SuggestedRepo = suggestedRepo,
            SuggestedVersion = suggestedVersion,
            SuggestedBuildId = suggestedBuildId,
        };
    }

    internal static IReadOnlyList<LocalPortCandidate> ScanUnregisteredPorts(
        string portsRoot,
        RepositoryCatalog? catalog,
        IReadOnlyList<InstalledBuild> existingBuilds,
        IReadOnlyDictionary<string, InstalledPort> existingPorts,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(portsRoot) || !Path.IsPathFullyQualified(portsRoot) || !Directory.Exists(portsRoot))
            return [];

        string rootFull = NormalizeDir(portsRoot);
        if (IsReparsePoint(rootFull))
            return [];

        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var build in existingBuilds)
        {
            if (Path.IsPathFullyQualified(build.Directory))
                registered.Add(NormalizeDir(build.Directory));
        }
        foreach (var port in existingPorts.Values)
        {
            if (Path.IsPathFullyQualified(port.PortDir))
                registered.Add(NormalizeDir(port.PortDir));
        }

        var shaIndex = BuildSha256Index(catalog);
        var results = new List<LocalPortCandidate>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(string current, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > MaxScanDepth)
                return;

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(current);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (string child in children)
            {
                cancellation.ThrowIfCancellationRequested();
                string normalized;
                try
                {
                    normalized = NormalizeDir(child);
                    if (IsReparsePoint(normalized) || !visited.Add(normalized))
                        continue;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }

                if (registered.Contains(normalized))
                    continue;

                // Only inspect top-level executables directly inside this folder (or bin/) when scanning,
                // so a parent folder like ports/<repo>/ doesn't swallow its own <version>/<build> subfolders.
                if (HasDirectOrBinExecutable(normalized))
                {
                    if (!ContainsRegisteredDescendant(normalized, registered))
                    {
                        var candidate = InspectDirectory(normalized, catalog, preferredExe: null, shaIndex, cancellation);
                        if (candidate is not null)
                        {
                            results.Add(candidate);
                            continue;
                        }
                    }
                }

                Walk(normalized, depth + 1);
            }
        }

        Walk(rootFull, 1);
        return results;
    }

    internal static PortAdoptOutcome Adopt(
        string repo,
        string version,
        string directory,
        string? exePath,
        string? buildId,
        RepositoryCatalog? catalog,
        LauncherSettings? settings = null,
        string? expectedSha256 = null,
        Action<InstalledPort>? savePort = null)
    {
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null)
            return new PortAdoptOutcome { ErrorKey = "repoAdoptBusy" };

        string cleanRepo = (repo ?? string.Empty).Trim();
        if (cleanRepo.Length == 0)
            return new PortAdoptOutcome { Error = "请选择所属仓库" };
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            return new PortAdoptOutcome { Error = "目录不存在" };

        string fullDir = NormalizeDir(directory);
        if (IsReparsePoint(fullDir) || IsRootDrive(fullDir))
            return new PortAdoptOutcome { Error = "不支持纳管根目录或符号链接" };

        string? selected = string.IsNullOrWhiteSpace(exePath) ? LauncherExe.Find(fullDir) : exePath;
        if (selected is null || !LauncherPaths.TryResolveFileInside(fullDir, selected, out string exe)
            || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe))
            return new PortAdoptOutcome { ErrorKey = "repoAdoptChanged" };

        string cleanVersion = string.IsNullOrWhiteSpace(version) ? "local" : version.Trim();
        string cleanBuildId = string.IsNullOrWhiteSpace(buildId) ? "adopt" : buildId.Trim();
        string relativeExe = LauncherExe.RelativeExe(fullDir, exe).Replace('\\', '/');
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        FileStream executable;
        try
        {
            executable = File.OpenRead(exe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new PortAdoptOutcome { Error = $"无法读取主程序文件：{error.Message}" };
        }

        // 从复核到两份登记写完都持有只读句柄，防止提交途中替换入口。
        using var pin = executable;
        long exeSize;
        string sha;
        try
        {
            exeSize = pin.Length;
            sha = Convert.ToHexString(SHA256.HashData(pin)).ToLowerInvariant();
        }
        catch (IOException)
        {
            return new PortAdoptOutcome { ErrorKey = "repoAdoptChanged" };
        }
        if (expectedSha256 is not null && !string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase))
            return new PortAdoptOutcome { ErrorKey = "repoAdoptChanged" };
        var matched = catalog?.Find(cleanRepo)?.Versions
            .FirstOrDefault(v => string.Equals(v.Name, cleanVersion, StringComparison.OrdinalIgnoreCase));
        if (matched is { IsLauncherCompatible: false })
            return new PortAdoptOutcome { ErrorKey = "repositoryNeedsLauncherUpdate" };
        if (cleanBuildId != "adopt" && matched?.Builds
                .Any(b => string.Equals(b.Id, cleanBuildId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(b.Asset.Sha256, sha, StringComparison.OrdinalIgnoreCase)) != true)
            return new PortAdoptOutcome { ErrorKey = "repoAdoptChanged" };

        var activeSettings = settings ?? LauncherSettingsStore.Current;
        var adapter = LauncherRuntime.AdapterFor(cleanRepo);
        var build = new InstalledBuild
        {
            Repo = cleanRepo,
            Version = cleanVersion,
            BuildId = cleanBuildId,
            Directory = fullDir,
            FileName = relativeExe,
            SizeBytes = exeSize,
            Sha256 = sha,
            InstalledAt = now,
            Source = "adopt",
        };
        var port = new InstalledPort
        {
            Repo = cleanRepo,
            PortDir = fullDir,
            Exe = relativeExe,
            Version = cleanVersion,
            DeployedAt = now,
            SizeBytes = LauncherPaths.DirSize(fullDir),
            AdapterId = adapter?.Id ?? activeSettings.FindInstalled(cleanRepo)?.AdapterId ?? string.Empty,
            Source = "adopt",
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };

        try
        {
            bool registered = LauncherInstalledBuilds.TryRecordAdoption(build, () =>
            {
                if (savePort is not null)
                    savePort(port);
                else
                    LauncherSettingsStore.SaveInstallation(port);
            });
            if (!registered)
                return new PortAdoptOutcome { ErrorKey = "repoAdoptConflict" };

            return new PortAdoptOutcome { Port = port, Build = build };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new PortAdoptOutcome { Error = error.Message };
        }
    }

    internal static IReadOnlyList<string> ListExecutables(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return [];

        return LauncherExe.Candidates(directory)
            .Where(file => LauncherPaths.TryResolveFileInside(directory, file, out _))
            .Select(file => LauncherExe.RelativeExe(directory, file).Replace('\\', '/')).ToList();
    }

    private static bool HasDirectOrBinExecutable(string directory)
    {
        try
        {
            if (Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly).Any())
                return true;
            string binDir = Path.Combine(directory, "bin");
            if (Directory.Exists(binDir) && !IsReparsePoint(binDir) &&
                Directory.EnumerateFiles(binDir, "*.exe", SearchOption.TopDirectoryOnly).Any())
                return true;
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ContainsRegisteredDescendant(string directory, HashSet<string> registered)
    {
        string prefix = directory + Path.DirectorySeparatorChar;
        return registered.Any(item => item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string InferRepoFromDirectory(string fullDir, RepositoryCatalog? catalog)
    {
        if (catalog is null || catalog.Repositories.Count == 0)
            return string.Empty;

        var segments = fullDir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = segments.Length - 1; i >= Math.Max(0, segments.Length - 3); i--)
        {
            string seg = segments[i];
            foreach (var repo in catalog.Repositories)
            {
                string slug = LauncherPaths.RepoSegment(repo.Repo);
                string shortName = repo.Repo.Contains('/') ? repo.Repo[(repo.Repo.IndexOf('/') + 1)..] : repo.Repo;
                if (string.Equals(seg, slug, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(seg, shortName, StringComparison.OrdinalIgnoreCase))
                {
                    return repo.Repo;
                }
            }
        }
        return string.Empty;
    }

    private static string InferVersionFromDirectory(string fullDir, string suggestedRepo)
    {
        string leaf = Path.GetFileName(fullDir);
        if (string.IsNullOrWhiteSpace(leaf))
            return "local";
        if (suggestedRepo.Length > 0)
        {
            string slug = LauncherPaths.RepoSegment(suggestedRepo);
            string shortName = suggestedRepo.Contains('/') ? suggestedRepo[(suggestedRepo.IndexOf('/') + 1)..] : suggestedRepo;
            if (string.Equals(leaf, slug, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(leaf, shortName, StringComparison.OrdinalIgnoreCase))
            {
                return "local";
            }
        }
        return leaf;
    }

    private static string NormalizeDir(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsRootDrive(string normalizedPath)
    {
        string? root = Path.GetPathRoot(normalizedPath);
        return root is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(root),
            normalizedPath,
            StringComparison.OrdinalIgnoreCase);
    }
}
