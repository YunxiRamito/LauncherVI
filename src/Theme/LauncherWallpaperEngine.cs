using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

internal enum WallpaperMediaKind
{
    Image,
    Video,
    Scene,
    Web,
}

internal sealed record WallpaperEngineInfo(
    bool Installed,
    string ExePath,
    string InstallDir,
    string AssetsDir,
    string ConfigFile,
    IReadOnlyList<string> WorkshopRoots,
    IReadOnlyList<string> LocalProjectRoots);

internal sealed record WallpaperEngineItem(
    string Id,
    string Title,
    string Type,
    WallpaperMediaKind Kind,
    string ProjectDir,
    string MainPath,
    string MainName,
    string PreviewPath,
    long SizeBytes,
    DateTime ModifiedUtc,
    bool IsDesktopCurrent);

/// <summary>
/// Local Wallpaper Engine (Steam App 431960) library scanner.
/// Reads Steam libraries, Wallpaper Engine install/config metadata, and workshop/local
/// project folders so the launcher can show thumbnails and render video, scene (.pkg via
/// WebWallGL), web (index.html), and image wallpapers directly inside the window.
/// </summary>
internal static class LauncherWallpaperEngine
{
    private const string WorkshopAppId = "431960";
    private const int MaxProjects = 500;
    private static readonly TimeSpan LibraryCacheTtl = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaterialCacheTtl = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov", ".m4v", ".mkv"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"
    };

    private static readonly Regex LibraryPathRegex = new(
        "\"path\"\\s+\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PreviewNameRegex = new(
        @"^preview\.(jpe?g|png|gif|webp|bmp)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly object CacheGate = new();
    private static DateTime _libraryCachedAtUtc;
    private static WallpaperEngineInfo? _cachedInfo;
    private static IReadOnlyList<WallpaperEngineItem>? _cachedItems;

    private static DateTime _materialsCachedAtUtc;
    private static string _materialsCachedDir = string.Empty;
    private static IReadOnlyList<string> _cachedMaterialNames = Array.Empty<string>();

    internal static bool IsVideoFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) && VideoExtensions.Contains(Path.GetExtension(path));

    internal static bool IsImageFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) && ImageExtensions.Contains(Path.GetExtension(path));

    private static string FindInstallDirectory(IReadOnlyList<string>? steamRoots = null)
    {
        string exe = ReadRegistryString(@"Software\WallpaperEngine", "installPath");
        string installDir = string.Empty;
        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            installDir = Path.GetDirectoryName(exe) ?? string.Empty;

        if (installDir.Length == 0)
        {
            foreach (string steam in steamRoots ?? DiscoverSteamRoots())
            {
                foreach (string folderName in new[] { "wallpaper_engine", "Wallpaper Engine", "wallpaper engine" })
                {
                    string candidate = Path.Combine(steam, "steamapps", "common", folderName);
                    if (File.Exists(Path.Combine(candidate, "wallpaper64.exe")) ||
                        File.Exists(Path.Combine(candidate, "wallpaper32.exe")))
                    {
                        installDir = candidate;
                        break;
                    }
                }
                if (installDir.Length > 0)
                    break;
            }
        }

        return installDir;
    }

    private static string AssetsDirectory(string installDir) =>
        installDir.Length > 0 && Directory.Exists(Path.Combine(installDir, "assets", "materials"))
            ? Path.Combine(installDir, "assets") : string.Empty;

    // Playback only needs bundled resources, never workshop roots or the library index.
    internal static string FindAssetsDirectory() => AssetsDirectory(FindInstallDirectory());

    internal static WallpaperEngineInfo Detect()
    {
        var steamRoots = DiscoverSteamRoots();
        string installDir = FindInstallDirectory(steamRoots);
        var workshopRoots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddWorkshopRoot(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                    return;
                string full = Path.GetFullPath(path);
                if (seenRoots.Add(full))
                    workshopRoots.Add(full);
            }
            catch (Exception error) when (IsFsError(error)) { }
        }

        foreach (string steam in steamRoots)
        {
            TryAddWorkshopRoot(Path.Combine(steam, "steamapps", "workshop", "content", WorkshopAppId));
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf))
                continue;
            foreach (string lib in ParseLibraryFolders(ReadUtf8Safe(vdf)))
                TryAddWorkshopRoot(Path.Combine(lib, "steamapps", "workshop", "content", WorkshopAppId));
        }

        if (installDir.Length > 0)
        {
            try
            {
                string lib = Path.GetFullPath(Path.Combine(installDir, "..", "..", ".."));
                TryAddWorkshopRoot(Path.Combine(lib, "workshop", "content", WorkshopAppId));
                TryAddWorkshopRoot(Path.Combine(lib, "steamapps", "workshop", "content", WorkshopAppId));
            }
            catch (Exception error) when (IsFsError(error)) { }
        }

        var localProjectRoots = new List<string>();
        if (installDir.Length > 0)
        {
            foreach (string sub in new[] { Path.Combine("projects", "myprojects"), Path.Combine("projects", "defaultprojects") })
            {
                string candidate = Path.Combine(installDir, sub);
                if (Directory.Exists(candidate))
                    localProjectRoots.Add(candidate);
            }
        }

        string resolvedExe = installDir.Length > 0
            ? (File.Exists(Path.Combine(installDir, "wallpaper64.exe"))
                ? Path.Combine(installDir, "wallpaper64.exe")
                : Path.Combine(installDir, "wallpaper32.exe"))
            : string.Empty;
        string assetsDir = AssetsDirectory(installDir);
        string configFile = installDir.Length > 0 ? Path.Combine(installDir, "config.json") : string.Empty;

        return new WallpaperEngineInfo(
            Installed: installDir.Length > 0 || workshopRoots.Count > 0,
            ExePath: resolvedExe,
            InstallDir: installDir,
            AssetsDir: assetsDir,
            ConfigFile: configFile,
            WorkshopRoots: workshopRoots,
            LocalProjectRoots: localProjectRoots);
    }

    internal static (WallpaperEngineInfo Info, IReadOnlyList<WallpaperEngineItem> Items) ScanLibrary(bool force = false)
    {
        DateTime now = DateTime.UtcNow;
        lock (CacheGate)
        {
            if (!force && _cachedInfo is not null && _cachedItems is not null && now - _libraryCachedAtUtc < LibraryCacheTtl)
                return (_cachedInfo, _cachedItems);
        }

        WallpaperEngineInfo info = Detect();
        HashSet<string> currentDesktopFiles = ReadSelectedDesktopFiles(info);

        var items = new List<WallpaperEngineItem>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanRoot(string root)
        {
            IEnumerable<string> folders;
            try
            {
                folders = Directory.EnumerateDirectories(root);
            }
            catch (Exception error) when (IsFsError(error))
            {
                return;
            }

            foreach (string dir in folders)
            {
                if (items.Count >= MaxProjects)
                    return;
                string canonical;
                try { canonical = Path.GetFullPath(dir); }
                catch (Exception error) when (IsFsError(error)) { continue; }
                if (!seenDirs.Add(canonical))
                    continue;
                if (TryReadProject(canonical, currentDesktopFiles) is { } item)
                    items.Add(item);
            }
        }

        foreach (string root in info.WorkshopRoots)
            ScanRoot(root);
        foreach (string root in info.LocalProjectRoots)
            ScanRoot(root);

        items.Sort((a, b) =>
        {
            if (a.IsDesktopCurrent != b.IsDesktopCurrent)
                return a.IsDesktopCurrent ? -1 : 1;
            int timeCmp = b.ModifiedUtc.CompareTo(a.ModifiedUtc);
            return timeCmp != 0 ? timeCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
        });

        lock (CacheGate)
        {
            _cachedInfo = info;
            _cachedItems = items;
            _libraryCachedAtUtc = now;
        }

        LauncherLog.Write("wallpaper", $"扫描 Wallpaper Engine：installed={info.Installed} roots={info.WorkshopRoots.Count}+{info.LocalProjectRoots.Count} items={items.Count}");
        return (info, items);
    }

    internal static WallpaperEngineItem? TryReadProject(string dir, HashSet<string>? desktopFiles = null)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return null;

        string projectFile = Path.Combine(dir, "project.json");
        if (!File.Exists(projectFile) || !IsInsideDirectory(dir, projectFile))
            return null;

        string declaredFile = string.Empty;
        string declaredPreview = string.Empty;
        string title = string.Empty;
        string type = string.Empty;
        try
        {
            string raw = ReadUtf8Safe(projectFile);
            if (raw.Length == 0)
                return null;
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 32,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            title = ReadJsonString(doc.RootElement, "title").Trim();
            type = ReadJsonString(doc.RootElement, "type").Trim().ToLowerInvariant();
            declaredFile = ReadJsonString(doc.RootElement, "file").Trim();
            declaredPreview = ReadJsonString(doc.RootElement, "preview").Trim();
        }
        catch (Exception error) when (error is JsonException || IsFsError(error))
        {
            return null;
        }

        string[] names;
        try
        {
            names = Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToArray()!;
        }
        catch (Exception error) when (IsFsError(error))
        {
            return null;
        }

        string FindRelative(string declared)
        {
            if (string.IsNullOrWhiteSpace(declared))
                return string.Empty;
            string normalized = declared.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            try
            {
                string full = Path.GetFullPath(Path.Combine(dir, normalized));
                if (IsInsideDirectory(dir, full) && File.Exists(full))
                    return full;
            }
            catch (Exception error) when (IsFsError(error)) { }
            return string.Empty;
        }

        string mainPath = FindRelative(declaredFile);
        if (mainPath.Length == 0)
        {
            string? fallback = names.FirstOrDefault(n => VideoExtensions.Contains(Path.GetExtension(n)))
                ?? names.FirstOrDefault(n => string.Equals(n, "scene.pkg", StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault(n => string.Equals(n, "index.html", StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault(n => n.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase));
            if (fallback is not null)
                mainPath = Path.Combine(dir, fallback);
        }

        string previewPath = FindRelative(declaredPreview);
        if (previewPath.Length == 0)
        {
            string? fallbackPreview = names.FirstOrDefault(n => PreviewNameRegex.IsMatch(n))
                ?? names.FirstOrDefault(n => ImageExtensions.Contains(Path.GetExtension(n)));
            if (fallbackPreview is not null)
                previewPath = Path.Combine(dir, fallbackPreview);
        }

        if (mainPath.Length > 0 && !IsInsideDirectory(dir, mainPath)) mainPath = string.Empty;
        if (previewPath.Length > 0 && !IsInsideDirectory(dir, previewPath)) previewPath = string.Empty;
        if (mainPath.Length == 0 && previewPath.Length == 0)
            return null;

        string mainName = mainPath.Length > 0 ? Path.GetFileName(mainPath) : string.Empty;
        WallpaperMediaKind kind = ClassifyKind(type, mainPath, mainName, previewPath);
        if (kind == WallpaperMediaKind.Image && mainPath.Length == 0)
            mainPath = previewPath;

        long bytes = 0;
        DateTime modifiedUtc = DateTime.MinValue;
        try
        {
            var info = new FileInfo(mainPath.Length > 0 ? mainPath : projectFile);
            if (info.Exists)
            {
                bytes = info.Length;
                modifiedUtc = info.LastWriteTimeUtc;
            }
        }
        catch (Exception error) when (IsFsError(error)) { }

        string id = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (title.Length == 0)
            title = id;
        if (type.Length == 0)
            type = kind switch
            {
                WallpaperMediaKind.Video => "video",
                WallpaperMediaKind.Web => "web",
                WallpaperMediaKind.Image => "image",
                _ => "scene",
            };

        bool isCurrent = false;
        if (desktopFiles is { Count: > 0 })
        {
            if (mainPath.Length > 0 && desktopFiles.Contains(mainPath))
                isCurrent = true;
            else if (desktopFiles.Contains(projectFile))
                isCurrent = true;
        }

        return new WallpaperEngineItem(
            Id: id,
            Title: title,
            Type: type,
            Kind: kind,
            ProjectDir: dir,
            MainPath: mainPath,
            MainName: mainName,
            PreviewPath: previewPath,
            SizeBytes: bytes,
            ModifiedUtc: modifiedUtc,
            IsDesktopCurrent: isCurrent);
    }

    internal static IReadOnlyList<string> GetLocalAssetMaterialNames(string assetsDir)
    {
        if (string.IsNullOrWhiteSpace(assetsDir))
            return Array.Empty<string>();
        string materialsDir = Path.Combine(assetsDir, "materials");
        if (!Directory.Exists(materialsDir))
            return Array.Empty<string>();

        DateTime now = DateTime.UtcNow;
        lock (CacheGate)
        {
            if (string.Equals(_materialsCachedDir, assetsDir, StringComparison.OrdinalIgnoreCase) &&
                now - _materialsCachedAtUtc < MaterialCacheTtl)
            {
                return _cachedMaterialNames;
            }
        }

        var names = new List<string>();
        void Walk(string currentDir, string prefix, int depth)
        {
            if (depth > 4)
                return;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(currentDir))
                {
                    string name = Path.GetFileName(entry);
                    string rel = prefix.Length == 0 ? name : prefix + "/" + name;
                    if (Directory.Exists(entry))
                        Walk(entry, rel, depth + 1);
                    else if (name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                        names.Add(rel[..^4]);
                }
            }
            catch (Exception error) when (IsFsError(error)) { }
        }

        Walk(materialsDir, string.Empty, 0);
        names.Sort(StringComparer.OrdinalIgnoreCase);

        lock (CacheGate)
        {
            _materialsCachedDir = assetsDir;
            _cachedMaterialNames = names;
            _materialsCachedAtUtc = now;
        }
        return names;
    }

    internal static bool IsInsideDirectory(string rootDir, string candidatePath)
    {
        try
        {
            string root = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(candidatePath);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                full.AsSpan(root.Length + 1).Contains(':')) return false;
            // Treat a link inside a wallpaper project as outside its asset root.
            for (string? path = full; path is not null; path = Path.GetDirectoryName(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch (Exception error) when (IsFsError(error))
        {
            return false;
        }
    }

    private static WallpaperMediaKind ClassifyKind(string type, string mainPath, string mainName, string previewPath)
    {
        if (IsVideoFile(mainPath))
            return WallpaperMediaKind.Video;
        if (type == "web" || mainName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            mainName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            return WallpaperMediaKind.Web;
        if (type is "scene" or "application" || mainName.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mainName, "scene.json", StringComparison.OrdinalIgnoreCase))
            return WallpaperMediaKind.Scene;
        if (IsImageFile(mainPath) || IsImageFile(previewPath))
            return WallpaperMediaKind.Image;
        return WallpaperMediaKind.Scene;
    }

    private static List<string> DiscoverSteamRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                string cleaned = path.Trim().Replace('/', Path.DirectorySeparatorChar);
                if (!Directory.Exists(cleaned))
                    return;
                string full = Path.GetFullPath(cleaned);
                if (seen.Add(full))
                    roots.Add(full);
            }
            catch (Exception error) when (IsFsError(error)) { }
        }

        TryAdd(ReadRegistryString(@"Software\Valve\Steam", "SteamPath"));
        TryAdd(ReadRegistryString(@"Software\Valve\Steam", "InstallPath"));
        foreach (string guess in new[]
        {
            @"C:\Program Files (x86)\Steam",
            @"C:\Program Files\Steam",
            @"D:\Steam",
            @"D:\SteamLibrary",
            @"E:\Steam",
            @"E:\SteamLibrary",
            @"F:\Steam",
            @"F:\SteamLibrary",
            @"G:\Steam",
            @"G:\SteamLibrary",
            @"H:\SteamLibrary",
        })
        {
            TryAdd(guess);
        }

        return roots;
    }

    private static IEnumerable<string> ParseLibraryFolders(string vdfText)
    {
        if (string.IsNullOrWhiteSpace(vdfText))
            yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in LibraryPathRegex.Matches(vdfText))
        {
            string value = match.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (value.Length > 0 && seen.Add(value))
                yield return value;
        }
    }

    private static HashSet<string> ReadSelectedDesktopFiles(WallpaperEngineInfo info)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(info.ConfigFile) || !File.Exists(info.ConfigFile))
            return files;

        try
        {
            string raw = ReadUtf8Safe(info.ConfigFile);
            if (raw.Length == 0)
                return files;
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 32,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return files;

            string userName = Environment.UserName ?? string.Empty;
            JsonElement? userBlock = null;
            foreach (string key in new[] { userName, "defaultuser1", "Administrator" })
            {
                if (!string.IsNullOrWhiteSpace(key) &&
                    doc.RootElement.TryGetProperty(key, out var candidate) &&
                    candidate.ValueKind == JsonValueKind.Object)
                {
                    userBlock = candidate;
                    break;
                }
            }

            if (userBlock is null)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("general", out var general) &&
                        general.ValueKind == JsonValueKind.Object &&
                        general.TryGetProperty("wallpaperconfig", out _))
                    {
                        userBlock = prop.Value;
                        break;
                    }
                }
            }

            if (userBlock is { } block &&
                block.TryGetProperty("general", out var gen) && gen.ValueKind == JsonValueKind.Object &&
                gen.TryGetProperty("wallpaperconfig", out var wpCfg) && wpCfg.ValueKind == JsonValueKind.Object &&
                wpCfg.TryGetProperty("selectedwallpapers", out var selected) && selected.ValueKind == JsonValueKind.Object)
            {
                foreach (var monitor in selected.EnumerateObject())
                {
                    if (monitor.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    string file = ReadJsonString(monitor.Value, "file").Trim();
                    if (file.Length == 0)
                        continue;
                    try
                    {
                        files.Add(Path.GetFullPath(file.Replace('/', Path.DirectorySeparatorChar)));
                    }
                    catch (Exception error) when (IsFsError(error)) { }
                }
            }
        }
        catch (Exception error) when (error is JsonException || IsFsError(error)) { }

        return files;
    }

    private static string ReadRegistryString(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string ?? string.Empty;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return string.Empty;
        }
    }

    private static string ReadUtf8Safe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 8 * 1024 * 1024)
                return string.Empty;
            return File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF');
        }
        catch (Exception error) when (IsFsError(error))
        {
            return string.Empty;
        }
    }

    private static string ReadJsonString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static bool IsFsError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
