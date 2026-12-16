using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Ai;

// Metadata only. Never create target directories or probe writability from a model request.
internal static class AiStorageTools
{
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    private const string Page = "settings/directories";

    internal static void Advertise(JsonArray tools)
    {
        void Add(string name, string description, JsonObject properties) => tools.Add(new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false }
        });
        Add("get_storage_summary",
            "Estimate Launcher VI data, managed ports, cache and backup usage per drive, deduplicating nested folders and hard links. Read-only. Incomplete scans are lower bounds, not reclaimable space.", new());
        Add("preview_data_migration",
            "Estimate copying launcher data only. Optionally check a user-provided targetDir. This preview changes nothing. For a requested move, use migrate_launcher_data if offered or settings/directories. Local confirmation and restart required.",
            new JsonObject { ["targetDir"] = new JsonObject { ["type"] = "string", ["maxLength"] = McpLocalPath.MaxLength } });
    }

    internal static Task<(bool, string, string)> ExecuteAsync(string name, JsonObject args, CancellationToken ct) =>
        Task.Run(() =>
        {
            bool migration = name == "preview_data_migration";
            if (!migration && name != "get_storage_summary" || args.Any(a => !migration || a.Key != "targetDir"))
                return Error("invalid_arguments");
            string? target = null;
            if (args.ContainsKey("targetDir") && (args["targetDir"] is not JsonValue v ||
                !v.TryGetValue<string>(out target) || string.IsNullOrWhiteSpace(target))) return Error("invalid_target");
            try
            {
                var s = McpSaveTools.ReadSettings();
                var roots = new List<(string Category, string Path)>
                {
                    ("data", LauncherPaths.DataDir), ("ports", s.EffectivePortsDir),
                    ("shaders", s.ShaderRoot), ("saveBackups", s.Saves.BackupDir), ("saves", s.Saves.Dir)
                };
                roots.AddRange(s.Installed.Values.Select(p => ("ports", p.PortDir)));
                return Inspect(roots, s.GameDir, migration, target, McpLauncherFilePolicy.Load(), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return Error("storage_unavailable"); }
        }, ct);

    private static (bool, string, string) Error(string reason) =>
        (false, JsonSerializer.Serialize(new { ok = false, error = reason, changed = false, page = Page }), "Storage");

    internal static (bool, string, string) Inspect(IReadOnlyList<(string Category, string Path)> locations, string game,
        bool migration, string? target, McpFilePolicy policy, CancellationToken ct)
    {
        string data = LauncherPaths.DataDir;
        var scan = new SizeScan(data, ct);
        var roots = new Dictionary<string, string>(Same);
        var issues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (category, raw) in locations)
        {
            if (string.IsNullOrWhiteSpace(raw) || migration && category != "data") continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                var folder = Local(raw);
                if (policy.Blocks(folder) || Broad(folder.Value) ||
                    !string.IsNullOrEmpty(game) && LauncherPaths.IsInside(folder.Value, game))
                {
                    issues.Add("protected_" + category);
                    continue;
                }
                roots.TryAdd(folder.Value, category);
            }
            catch (McpFileFault) { issues.Add("invalid_" + category); }
        }
        if (!roots.ContainsKey(Path.TrimEndingDirectorySeparator(data))) return Error("unsafe_data_root");
        foreach (var (path, category) in roots.OrderBy(k => k.Key.Length))
        {
            if (scan.LimitReached) break;
            if (roots.Keys.Any(parent => !Same.Equals(parent, path) && McpFilePolicy.AtOrBelow(path, parent))) continue;
            try
            {
                var local = Local(path);
                using var chain = new McpWindowsFiles.Chain(local, local.Parts.Length);
                scan.Visit(local.Value, category, roots, 0);
            }
            catch (McpFileFault e) when (e.Code == "not_found" && !Same.Equals(path, data)) { }
            catch (McpFileFault e) { issues.Add(e.Code); }
        }
        if (scan.Skipped != 0) issues.Add("unreadable_or_linked_entries");
        if (scan.LimitReached) issues.Add("scan_limit");
        var drives = scan.Drives.OrderBy(d => d.Key).Select(d => new
        {
            drive = d.Key, availableBytes = Available(d.Key), bytes = d.Value.Values.Sum(), categories = d.Value
        }).ToArray();
        if (!migration)
            return (true, JsonSerializer.Serialize(new
            {
                ok = true, estimatedUniqueFileBytes = drives.Sum(d => d.bytes), partial = issues.Count > 0,
                excluded = issues, skipped = scan.Skipped, duplicateLinks = scan.DuplicateLinks, drives,
                scope = "launcher_data_and_configured_storage_excluding_application_and_game_files"
            }), "Storage");

        long? free = null;
        if (LauncherPaths.Origin == LauncherPaths.DataDirOrigin.Environment) issues.Add("environment_override");
        if (!string.IsNullOrEmpty(LauncherPaths.DataDirWarning)) issues.Add("data_root_warning");
        if (target is null) issues.Add("target_not_selected");
        else
        {
            try
            {
                var to = Local(target);
                bool Overlap(string path) => Path.IsPathFullyQualified(path) &&
                    (LauncherPaths.IsInside(path, to.Value) || LauncherPaths.IsInside(to.Value, path));
                if (policy.Blocks(to) || Broad(to.Value)) issues.Add("protected_target");
                else if (Same.Equals(to.Value, LauncherPaths.DefaultDataDir)) issues.Add("restore_default_does_not_copy");
                else if (Overlap(data) || Overlap(LauncherPaths.DefaultDataDir) || Overlap(AppContext.BaseDirectory) ||
                    Overlap(game) || locations.Any(row => Overlap(row.Path))) issues.Add("overlapping_target");
                else
                {
                    CheckDestination(to, ct);
                    free = Available(to.Root);
                    if (!free.HasValue) issues.Add("capacity_unknown");
                    else if (free.Value < scan.CopyBytes) issues.Add("insufficient_space");
                }
            }
            catch (McpFileFault e) { issues.Add(e.Code); }
        }
        return (true, JsonSerializer.Serialize(new
        {
            ok = true, previewOnly = true, changed = false, dataOnly = true, estimatedCopyBytes = scan.CopyBytes,
            availableBytes = free, partial = scan.Skipped > 0 || scan.LimitReached || drives.Length == 0,
            suitableForReview = issues.Count == 0, reasons = issues, writeAccessVerified = false,
            requiresUserConfirmation = true, page = Page, restartRequired = true, preservesOriginal = true
        }), "Storage");
    }

    private static McpLocalPath Local(string raw) => McpLocalPath.Parse(raw.Replace('/', '\\').TrimEnd('\\'));

    private static bool Broad(string path) => new[] { Environment.SpecialFolder.UserProfile,
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
        Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments }
        .Select(Environment.GetFolderPath).Any(p => p.Length > 3 && LauncherPaths.IsInside(path, p));

    private static long? Available(string root)
    {
        try { return new DriveInfo(root).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static void CheckDestination(McpLocalPath target, CancellationToken ct)
    {
        // A missing suffix is acceptable only below a verified ordinary, local directory.
        for (int depth = target.Parts.Length; depth >= 0; depth--)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var chain = new McpWindowsFiles.Chain(target, depth);
                if (depth == target.Parts.Length &&
                    McpWindowsFiles.Enumerate(chain.Directory, 4, ct).Names.Any(n => n is not ("." or "..")))
                    throw new McpFileFault("target_not_empty", "Target contains files.");
                return;
            }
            catch (McpFileFault e) when (depth > 0 && e.Code == "not_found") { }
        }
    }

    private sealed class SizeScan(string data, CancellationToken ct)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly HashSet<(string Drive, ulong Id)> _seen = [];
        private int _examined;
        internal readonly Dictionary<string, Dictionary<string, long>> Drives = new(Same);
        internal int Skipped, DuplicateLinks;
        internal long CopyBytes;
        internal bool LimitReached => _examined >= 100_000 || _clock.Elapsed > TimeSpan.FromSeconds(8);

        internal void Visit(string path, string category, Dictionary<string, string> roots, int depth)
        {
            if (depth > 48) { Skipped++; return; }
            string drive = Path.GetPathRoot(path)!;
            if (!Drives.TryGetValue(drive, out var totals)) Drives[drive] = totals = new();
            try
            {
                foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (LimitReached) return;
                    _examined++;
                    string full = entry.FullName;
                    if (LauncherPaths.IsInside(AppContext.BaseDirectory, full)) continue;
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    { Skipped++; continue; }
                    if (entry is DirectoryInfo)
                    {
                        string next = roots.GetValueOrDefault(full) ?? category;
                        if (Same.Equals(path, data))
                            next = entry.Name.ToLowerInvariant() switch
                            {
                                "ports" => "ports", "shader-cache" => "shaders", "save-backups" => "saveBackups",
                                "downloads" => "downloads", "cache" or "extras-cache" => "cache", "logs" => "logs", _ => next
                            };
                        else if (category == "ports" && Same.Equals(entry.Name, "cache") &&
                            Same.Equals(Path.GetFileName(path), "home")) next = "shaders";
                        Visit(full, next, roots, depth + 1);
                        continue;
                    }
                    // Attributes only. Never read the content of player files, even under the data root.
                    using var handle = CreateFileW(full, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                        (info.Attributes & 0x410) != 0) { Skipped++; continue; }
                    long size = ((long)info.SizeHigh << 32) | info.SizeLow;
                    // CopyDataTree copies each hard-linked name to a separate destination file.
                    if (LauncherPaths.IsInside(data, full)) CopyBytes += size;
                    if (info.Links > 1 && !_seen.Add((drive, ((ulong)info.IndexHigh << 32) | info.IndexLow)))
                    { DuplicateLinks++; continue; }
                    totals[category] = totals.GetValueOrDefault(category) + size;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Skipped++; }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out McpWindowsFiles.Information info);
}
