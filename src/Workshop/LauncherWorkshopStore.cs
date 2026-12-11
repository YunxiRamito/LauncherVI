using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum WorkshopInstallState
{
    NotInstalled,
    Installed,
    UpdateAvailable,
    BuiltIn,
    RepoExtraOnly,
}

internal sealed class WorkshopInstalledRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "plugin";

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("targetRepo")]
    public string TargetRepo { get; set; } = string.Empty;

    [JsonPropertyName("installedPath")]
    public string InstalledPath { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = [];

    [JsonPropertyName("installedAt")]
    public string InstalledAt { get; set; } = string.Empty;
}

internal sealed record WorkshopOperationResult(
    bool Ok,
    string Message,
    string? InstalledPath = null,
    WorkshopInstalledRecord? Record = null);

/// <summary>
/// Persists exact installed Workshop plugin &amp; mod records in <c>workshop-installed.json</c>
/// so updates and uninstalls only touch tracked files and never damage user-placed mod files.
/// </summary>
internal sealed class LauncherWorkshopRegistry
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _filePath;

    internal LauncherWorkshopRegistry(string filePath)
    {
        _filePath = filePath;
    }

    internal static LauncherWorkshopRegistry Default() =>
        new(Path.Combine(LauncherPaths.DataDir, "workshop-installed.json"));

    internal List<WorkshopInstalledRecord> Load()
    {
        if (!File.Exists(_filePath))
            return [];
        try
        {
            string raw = File.ReadAllText(_filePath);
            var list = JsonSerializer.Deserialize<List<WorkshopInstalledRecord>>(raw, s_jsonOptions);
            return list?.Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Id)).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    internal void Save(IReadOnlyList<WorkshopInstalledRecord> records)
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(records, s_jsonOptions);
        LauncherPaths.WriteAllTextAtomic(_filePath, json);
    }

    internal WorkshopInstalledRecord? Find(string kind, string id) =>
        Load().FirstOrDefault(r =>
            string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    internal void Upsert(WorkshopInstalledRecord record)
    {
        var list = Load();
        int idx = list.FindIndex(r =>
            string.Equals(r.Kind, record.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            list[idx] = record;
        else
            list.Add(record);
        Save(list);
    }

    internal bool Remove(string kind, string id)
    {
        var list = Load();
        int removed = list.RemoveAll(r =>
            string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
            Save(list);
        return removed > 0;
    }
}

/// <summary>
/// Safe download, SHA-256 verification, tracked extraction, update, and uninstall engine
/// for Workshop plugins and mods. Themes delegate to <see cref="LauncherThemePackStore"/>.
/// </summary>
internal static class LauncherWorkshopStore
{
    internal const long MaxPackageBytes = 128L * 1024 * 1024;

    internal static WorkshopInstallState ComputeState(
        WorkshopItem item,
        IReadOnlyList<WorkshopInstalledRecord> records,
        IReadOnlySet<string> builtInPluginIds,
        IReadOnlyDictionary<string, RecordedInstall>? themeRecords,
        IReadOnlySet<string>? installedThemeIds)
    {
        if (string.Equals(item.PackageMode, "builtin", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) && builtInPluginIds.Contains(item.Id)))
            return WorkshopInstallState.BuiltIn;

        if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
        {
            if (installedThemeIds is not null && installedThemeIds.Contains(item.Id))
            {
                if (themeRecords is not null &&
                    themeRecords.TryGetValue(item.Id, out var themeRec) &&
                    !string.IsNullOrWhiteSpace(item.Version) &&
                    !string.Equals(themeRec.Version, item.Version, StringComparison.OrdinalIgnoreCase))
                    return WorkshopInstallState.UpdateAvailable;
                return WorkshopInstallState.Installed;
            }
            return WorkshopInstallState.NotInstalled;
        }

        var existing = records.FirstOrDefault(r =>
            string.Equals(r.Kind, item.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && Directory.Exists(existing.InstalledPath))
        {
            if (!string.IsNullOrWhiteSpace(item.Version) &&
                !string.Equals(existing.Version, item.Version, StringComparison.OrdinalIgnoreCase))
                return WorkshopInstallState.UpdateAvailable;
            return WorkshopInstallState.Installed;
        }

        if (string.IsNullOrWhiteSpace(item.PackageUrl))
            return WorkshopInstallState.RepoExtraOnly;

        return WorkshopInstallState.NotInstalled;
    }

    internal static async Task<WorkshopOperationResult> InstallOrUpdateExtensionAsync(
        WorkshopItem item,
        string? requestedRepo,
        IProgress<double>? progress,
        CancellationToken cancellation,
        LauncherWorkshopRegistry? registry = null,
        string? userPluginsRootOverride = null,
        Func<string?, string>? modDestinationResolver = null,
        HttpClient? httpClientOverride = null,
        string language = "zh-CN")
    {
        if (!LauncherWorkshopCatalogParser.IsAllowedPackageUrl(item.PackageUrl, out var uri))
            return new WorkshopOperationResult(false, "该扩展没有可信下载地址。");

        var reg = registry ?? LauncherWorkshopRegistry.Default();
        string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
        string fileName = Path.GetFileName(uri!.AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            fileName = LauncherPaths.SafeSegment(item.Id) + ".zip";
        string tempFile = Path.Combine(stagingDir, $"{Guid.NewGuid():N}-{fileName}");

        try
        {
            var client = httpClientOverride ?? LauncherHttpAccess.Client;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > MaxPackageBytes)
                return new WorkshopOperationResult(false, "安装包体积超过安全上限（128 MB）。");

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var remote = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
            await using (var local = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await remote.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxPackageBytes)
                        return new WorkshopOperationResult(false, "安装包体积超过安全上限（128 MB）。");
                    sha.AppendData(buffer, 0, read);
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    if (contentLength is > 0)
                        progress?.Report(Math.Clamp((double)total / contentLength.Value, 0.0, 0.95));
                }
            }

            string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrEmpty(item.PackageSha256) &&
                !string.Equals(actualHash, item.PackageSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new WorkshopOperationResult(false, "安装包 SHA-256 校验失败，已中止导入。");
            }

            string title = item.LocalizedTitle(language);
            if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
            {
                string pluginsRoot = LauncherPaths.EnsureDir(userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot());
                string targetDir = Path.Combine(pluginsRoot, LauncherPaths.SafeSegment(item.Id));
                if (!LauncherPaths.TryResolveInside(pluginsRoot, targetDir, out string resolvedTarget))
                    return new WorkshopOperationResult(false, "插件目标路径校验失败。");

                string extractTemp = Path.Combine(stagingDir, $"extract-{Guid.NewGuid():N}");
                Directory.CreateDirectory(extractTemp);
                List<string> trackedFiles;
                try
                {
                    trackedFiles = ExtractZipSafely(tempFile, extractTemp);
                    LauncherPaths.ReplaceDirectory(extractTemp, resolvedTarget);
                }
                finally
                {
                    LauncherPaths.DeleteTree(extractTemp);
                }

                var record = new WorkshopInstalledRecord
                {
                    Id = item.Id,
                    Kind = "plugin",
                    Version = item.Version,
                    Sha256 = actualHash,
                    TargetRepo = string.Empty,
                    InstalledPath = resolvedTarget,
                    Files = trackedFiles,
                    InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
                };
                reg.Upsert(record);
                progress?.Report(1.0);
                LauncherLog.Write("workshop", $"Installed plugin {item.Id} ({item.Version}) -> {resolvedTarget}");
                return new WorkshopOperationResult(true, $"插件「{title}」已安装到用户插件目录。", resolvedTarget, record);
            }

            // Mod package: clean previous tracked files on update, then extract & track exact relative files.
            string targetRepo = requestedRepo ?? item.TargetRepos.FirstOrDefault() ?? string.Empty;
            var previous = reg.Find("mod", item.Id);
            if (previous is not null)
                CleanupTrackedModFiles(previous);

            string modsRoot = modDestinationResolver is not null
                ? modDestinationResolver(targetRepo)
                : ResolveModDestination(targetRepo, item.Id);
            LauncherPaths.EnsureDir(modsRoot);

            List<string> modFiles;
            if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                modFiles = ExtractZipSafely(tempFile, modsRoot);
            }
            else
            {
                string finalFile = Path.Combine(modsRoot, fileName);
                if (!LauncherPaths.TryResolveInside(modsRoot, finalFile, out string resolvedFile))
                    return new WorkshopOperationResult(false, "Mod 目标路径校验失败。");
                File.Move(tempFile, resolvedFile, overwrite: true);
                modFiles = [fileName];
            }

            var modRecord = new WorkshopInstalledRecord
            {
                Id = item.Id,
                Kind = "mod",
                Version = item.Version,
                Sha256 = actualHash,
                TargetRepo = targetRepo,
                InstalledPath = modsRoot,
                Files = modFiles,
                InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
            };
            reg.Upsert(modRecord);
            progress?.Report(1.0);
            LauncherLog.Write("workshop", $"Installed mod {item.Id} ({item.Version}, {modFiles.Count} files) -> {modsRoot}");
            return new WorkshopOperationResult(true, $"Mod「{title}」已安装至 {modsRoot}。", modsRoot, modRecord);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("workshop", $"Install failed for {item.Id}: {error.Message}");
            return new WorkshopOperationResult(false, $"安装失败：{error.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    internal static WorkshopOperationResult UninstallExtension(
        string kind,
        string id,
        LauncherWorkshopRegistry? registry = null,
        string? userPluginsRootOverride = null)
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        var record = reg.Find(kind, id);

        if (string.Equals(kind, "plugin", StringComparison.OrdinalIgnoreCase))
        {
            string pluginsRoot = userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot();
            string candidate = Path.Combine(pluginsRoot, LauncherPaths.SafeSegment(id));
            if (LauncherPaths.TryResolveInside(pluginsRoot, candidate, out string resolved) && Directory.Exists(resolved))
            {
                LauncherPaths.DeleteTree(resolved);
            }
            reg.Remove("plugin", id);
            LauncherLog.Write("workshop", $"Uninstalled plugin {id}");
            return new WorkshopOperationResult(true, $"已卸载插件「{id}」。");
        }

        if (record is null)
            return new WorkshopOperationResult(false, "未找到该 Mod 的安装记录。");

        CleanupTrackedModFiles(record);
        reg.Remove("mod", id);
        LauncherLog.Write("workshop", $"Uninstalled mod {id} ({record.Files.Count} tracked files)");
        return new WorkshopOperationResult(true, $"已卸载 Mod「{id}」。");
    }

    internal static string ResolveModDestination(string? repoId, string itemId)
    {
        if (!string.IsNullOrWhiteSpace(repoId))
        {
            var installed = LauncherInstalledBuilds.Load()
                .FirstOrDefault(b => string.Equals(b.Repo, repoId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(b.Directory));
            if (installed is not null)
                return Path.Combine(installed.Directory, "mods");
        }
        return Path.Combine(LauncherPaths.DownloadDir, "workshop-mods", LauncherPaths.SafeSegment(itemId));
    }

    internal static List<string> ExtractZipSafely(string zipPath, string destinationRoot)
    {
        var tracked = new List<string>();
        using var archive = ZipFile.OpenRead(zipPath);
        long totalUncompressed = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxPackageBytes * 2)
                throw new InvalidDataException("压缩包解压后体积超出安全上限。");
            string candidate = Path.Combine(destinationRoot, entry.FullName);
            if (!LauncherPaths.TryResolveInside(destinationRoot, candidate, out string resolved))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            string? dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            entry.ExtractToFile(resolved, overwrite: true);
            string relative = Path.GetRelativePath(destinationRoot, resolved).Replace('\\', '/');
            tracked.Add(relative);
        }
        return tracked;
    }

    private static void CleanupTrackedModFiles(WorkshopInstalledRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
            return;

        string rootFull = Path.GetFullPath(record.InstalledPath);
        foreach (string rel in record.Files)
        {
            if (string.IsNullOrWhiteSpace(rel))
                continue;
            string candidate = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!LauncherPaths.TryResolveInside(rootFull, candidate, out string resolved))
                continue;
            try
            {
                if (File.Exists(resolved) && !LauncherPaths.HasReparsePoint(rootFull, resolved))
                    File.Delete(resolved);
                PruneEmptyParents(Path.GetDirectoryName(resolved), rootFull);
            }
            catch
            {
                // Best-effort cleanup of individual tracked files.
            }
        }
    }

    private static void PruneEmptyParents(string? dir, string stopAtRoot)
    {
        while (!string.IsNullOrWhiteSpace(dir))
        {
            string full = Path.GetFullPath(dir);
            if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), stopAtRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                break;
            if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any())
                break;
            try { Directory.Delete(full); } catch { break; }
            dir = Path.GetDirectoryName(full);
        }
    }
}
