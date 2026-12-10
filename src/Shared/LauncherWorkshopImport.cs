using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record WorkshopExtensionSummary(
    string Id,
    string Kind,
    string PackageMode,
    string Version,
    string Author,
    string Title,
    string Description,
    string? PackageUrl,
    string? PackageSha256,
    IReadOnlyList<string> TargetRepos,
    IReadOnlyList<string> Capabilities);

internal sealed record WorkshopThemeSummary(
    string Id,
    string Name,
    string Author,
    string Description,
    string? DownloadUrl);

internal sealed record WorkshopImportOutcome(bool Ok, string Message, string? InstalledPath = null);

/// <summary>
/// Fetches and safely imports extensions, mods, and theme metadata referenced by ramirinkovi:// deep links.
/// All remote downloads are restricted to allowlisted HTTPS hosts and verified against SHA-256 when provided.
/// </summary>
internal static class LauncherWorkshopImport
{
    private const string ExtensionsCatalogUrl = "https://vi.ramirinko.top/api/launcher/extensions";
    private const string ThemesCatalogUrl = "https://dl.ramirinko.top/theme-packs/themes.json";
    private const long MaxPackageBytes = 128L * 1024 * 1024;
    private static readonly HashSet<string> s_allowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "dl.ramirinko.top",
        "api.ramirinko.top",
    };

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
        return client;
    }

    internal static bool IsAllowedPackageUrl(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(parsed.UserInfo) || !parsed.IsDefaultPort)
            return false;
        if (!s_allowedHosts.Contains(parsed.Host))
            return false;
        uri = parsed;
        return true;
    }

    internal static async Task<WorkshopExtensionSummary?> FetchExtensionAsync(string id, CancellationToken cancellation)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(12));
        using var response = await client.GetAsync(ExtensionsCatalogUrl, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in items.EnumerateArray())
        {
            string itemId = ReadString(item, "id");
            if (!string.Equals(itemId, id, StringComparison.OrdinalIgnoreCase))
                continue;

            string? pkgUrl = null;
            string? pkgSha = null;
            if (item.TryGetProperty("package", out var pkg) && pkg.ValueKind == JsonValueKind.Object)
            {
                string rawUrl = ReadString(pkg, "url");
                if (IsAllowedPackageUrl(rawUrl, out var validUri))
                    pkgUrl = validUri!.AbsoluteUri;
                string rawSha = ReadString(pkg, "sha256");
                if (rawSha.Length == 64)
                    pkgSha = rawSha.ToLowerInvariant();
            }

            return new WorkshopExtensionSummary(
                Id: itemId,
                Kind: ReadString(item, "kind", "plugin"),
                PackageMode: ReadString(item, "packageMode", "code-plugin"),
                Version: ReadString(item, "version", "1.0.0"),
                Author: ReadString(item, "author", "Community"),
                Title: ReadLocalized(item, "title", itemId),
                Description: ReadLocalized(item, "description", string.Empty),
                PackageUrl: pkgUrl,
                PackageSha256: pkgSha,
                TargetRepos: ReadStringArray(item, "targetRepos"),
                Capabilities: ReadStringArray(item, "capabilities"));
        }
        return null;
    }

    internal static async Task<WorkshopThemeSummary?> FetchThemeAsync(string id, CancellationToken cancellation)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(12));
        using var response = await client.GetAsync(ThemesCatalogUrl, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);

        JsonElement list = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement
            : (doc.RootElement.TryGetProperty("themes", out var t) ? t : default);
        if (list.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in list.EnumerateArray())
        {
            string itemId = ReadString(item, "id");
            if (!string.Equals(itemId, id, StringComparison.OrdinalIgnoreCase))
                continue;
            string rawUrl = ReadString(item, "downloadUrl");
            if (string.IsNullOrEmpty(rawUrl))
                rawUrl = ReadString(item, "url");
            string? validUrl = IsAllowedPackageUrl(rawUrl, out var u) ? u!.AbsoluteUri : null;
            return new WorkshopThemeSummary(
                Id: itemId,
                Name: ReadLocalized(item, "name", ReadString(item, "displayName", itemId)),
                Author: ReadString(item, "author", "Community"),
                Description: ReadLocalized(item, "description", string.Empty),
                DownloadUrl: validUrl);
        }
        return null;
    }

    internal static async Task<WorkshopImportOutcome> DownloadAndInstallExtensionAsync(
        WorkshopExtensionSummary ext,
        string? requestedRepo,
        CancellationToken cancellation)
    {
        if (!IsAllowedPackageUrl(ext.PackageUrl, out var uri))
            return new WorkshopImportOutcome(false, "该扩展没有可信下载地址。");

        string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
        string fileName = Path.GetFileName(uri!.AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            fileName = LauncherPaths.SafeSegment(ext.Id) + ".zip";
        string tempFile = Path.Combine(stagingDir, $"{Guid.NewGuid():N}-{fileName}");

        try
        {
            using var client = CreateClient(TimeSpan.FromMinutes(3));
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxPackageBytes)
                return new WorkshopImportOutcome(false, "安装包体积超过安全上限（128 MB）。");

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
                        return new WorkshopImportOutcome(false, "安装包体积超过安全上限（128 MB）。");
                    sha.AppendData(buffer, 0, read);
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                }
            }

            string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrEmpty(ext.PackageSha256) &&
                !string.Equals(actualHash, ext.PackageSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new WorkshopImportOutcome(false, "安装包 SHA-256 校验失败，已中止导入。");
            }

            if (string.Equals(ext.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
            {
                string pluginsRoot = LauncherPaths.EnsureDir(Path.Combine(AppContext.BaseDirectory, "plugins"));
                string targetDir = Path.Combine(pluginsRoot, LauncherPaths.SafeSegment(ext.Id));
                if (!LauncherPaths.TryResolveInside(pluginsRoot, targetDir, out string resolvedTarget))
                    return new WorkshopImportOutcome(false, "插件目标路径校验失败。");

                string extractTemp = Path.Combine(stagingDir, $"extract-{Guid.NewGuid():N}");
                Directory.CreateDirectory(extractTemp);
                try
                {
                    ExtractZipSafely(tempFile, extractTemp);
                    LauncherPaths.ReplaceDirectory(extractTemp, resolvedTarget);
                }
                finally
                {
                    LauncherPaths.DeleteTree(extractTemp);
                }
                LauncherLog.Write("workshop", $"Imported plugin {ext.Id} ({ext.Version}) -> {resolvedTarget}");
                return new WorkshopImportOutcome(true, $"插件「{ext.Title}」已导入，请重启或在插件管理中启用。", resolvedTarget);
            }

            // Mod package: place into matching installed repository's mods/ folder if present, else downloads/mods/.
            string modsRoot = ResolveModDestination(requestedRepo ?? ext.TargetRepos.FirstOrDefault());
            LauncherPaths.EnsureDir(modsRoot);
            if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ExtractZipSafely(tempFile, modsRoot);
                LauncherLog.Write("workshop", $"Extracted mod {ext.Id} -> {modsRoot}");
                return new WorkshopImportOutcome(true, $"Mod「{ext.Title}」已解压至 {modsRoot}。", modsRoot);
            }

            string finalFile = Path.Combine(modsRoot, fileName);
            if (!LauncherPaths.TryResolveInside(modsRoot, finalFile, out string resolvedFile))
                return new WorkshopImportOutcome(false, "Mod 目标路径校验失败。");
            File.Move(tempFile, resolvedFile, overwrite: true);
            LauncherLog.Write("workshop", $"Installed mod {ext.Id} -> {resolvedFile}");
            return new WorkshopImportOutcome(true, $"Mod「{ext.Title}」已导入至 {modsRoot}。", modsRoot);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("workshop", $"Import failed for {ext.Id}: {error.Message}");
            return new WorkshopImportOutcome(false, $"导入失败：{error.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static string ResolveModDestination(string? repoId)
    {
        if (!string.IsNullOrWhiteSpace(repoId))
        {
            var installed = LauncherInstalledBuilds.Load()
                .FirstOrDefault(b => string.Equals(b.Repo, repoId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(b.Directory));
            if (installed is not null)
                return Path.Combine(installed.Directory, "mods");
        }
        return Path.Combine(LauncherPaths.DownloadDir, "workshop-mods");
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot)
    {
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
        }
    }

    private static string ReadString(JsonElement obj, string prop, string fallback = "") =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : fallback;

    private static string ReadLocalized(JsonElement obj, string prop, string fallback)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return fallback;
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? fallback;
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in new[] { "zh-CN", "zh-TW", "en", "ja" })
            {
                if (el.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(val.GetString()))
                    return val.GetString()!;
            }
        }
        return fallback;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!);
        }
        return list;
    }
}
