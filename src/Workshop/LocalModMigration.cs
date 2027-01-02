using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI;

internal sealed record LocalModItem(string ItemId, string File, string Status, string Sha256 = "",
    string Layout = "", string[]? Destinations = null);

internal sealed record LocalModScan(string Id, string Source, ModTargetBuild Target, LocalModItem[] Items, bool Truncated)
{
    internal DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(10);

    internal LocalModItem[] Select(string scanId, IReadOnlyList<string> ids)
    {
        if (Id != scanId || DateTimeOffset.UtcNow >= Expires || ids.Count is < 1 or > 16 ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) return [];
        var selected = Items.Where(i => i.Status == "ready" && ids.Contains(i.ItemId)).ToArray();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return selected.Length == ids.Count && selected.All(i => i.Destinations!.All(paths.Add)) ? selected : [];
    }
}

// GUI migration is additive. Reuse the package installer for both layout selection and
// deployment, but never let this workflow replace an existing ledger entry or file.
internal sealed class LocalModMigration
{
    private LocalModItem? _expected;
    private readonly List<McpWindowsFiles.Node> _created = [];
    private readonly List<(McpLocalPath Path, ulong Id)> _directories = [];
    private readonly CancellationToken _ct;
    private LocalModItem _item = new("", "", "unsupported_layout");
    internal bool Preview => _expected is null;
    private LocalModMigration(CancellationToken ct) => _ct = ct;

    internal static bool SafeRelative(string path) =>
        path.Length <= 384 && path.Split('/') is { Length: <= 10 } parts && parts.All(McpLocalPath.SafeName);

    internal WorkshopOperationResult Block(string status)
    {
        _item = _item with { Status = status };
        return new(false, status);
    }

    internal WorkshopOperationResult Check(ModTargetBuild target, LauncherWorkshopRegistry registry,
        string sha, ResolvedModDeployMode layout, string[] paths)
    {
        _ct.ThrowIfCancellationRequested();
        if (_expected is not null && (_expected.Sha256 != sha || _expected.Layout != layout.ToString() ||
            !_expected.Destinations!.SequenceEqual(paths))) return Block("source_or_target_changed");
        bool vise = layout == ResolvedModDeployMode.VisePlugins;
        if (paths.Length > (vise ? 512 : 128) || layout == ResolvedModDeployMode.ProxyRoot ||
            !paths.Any(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                (vise && (p.EndsWith(".asi", StringComparison.OrdinalIgnoreCase) ||
                          p.EndsWith(".luau", StringComparison.OrdinalIgnoreCase)))))
            return Block("unsupported_layout");

        var tracked = registry.Load().Where(r => r.Kind == "mod" && LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, target.Directory))
            .SelectMany(r => r.Files.Select(f => Path.GetFullPath(Path.Combine(r.InstalledPath, f))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in paths)
        {
            if (!SafeRelative(relative) || relative.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
                !LauncherPaths.TryResolveInside(target.Directory, relative, out var full) ||
                LauncherPaths.HasReparsePoint(target.Directory, Path.GetDirectoryName(full)!))
                return Block("unsafe_path");
            if (tracked.Contains(full) || Exists(full) || Exists(full + ".disabled")) return Block("conflict");
        }
        _item = _item with { Status = "ready", Sha256 = sha, Layout = layout.ToString(), Destinations = paths };
        return new(true, "ready");
        static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
    }

    internal static (McpLocalPath[] Folders, bool Truncated) FindModFolders(
        McpLocalPath source, McpFilePolicy policy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (policy.Blocks(source)) throw new InvalidDataException();
        using var root = new McpWindowsFiles.Chain(source, source.Parts.Length);
        if (source.Leaf.Equals("mods", StringComparison.OrdinalIgnoreCase)) return ([source], false);

        // Probe only a fixed child name under each pinned directory. Never enumerate
        // package names or open files until the player chooses a candidate.
        var (names, truncated) = McpWindowsFiles.Enumerate(root.Directory, 512, ct);
        List<McpLocalPath> folders = [];
        foreach (string? name in names.Order(StringComparer.OrdinalIgnoreCase).Prepend<string?>(null))
        {
            ct.ThrowIfCancellationRequested();
            if (name is not null && (!McpLocalPath.SafeName(name) ||
                name.Equals("mods", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var parentPath = name is null ? source.Value : Path.Combine(source.Value, name);
                var candidate = McpLocalPath.Parse(Path.Combine(parentPath, "mods"));
                if (policy.Blocks(candidate)) continue;
                using var parent = name is null ? null : McpWindowsFiles.Open(root.Directory, name, directoryOnly: true);
                using var mods = McpWindowsFiles.Open(parent ?? root.Directory, "mods", directoryOnly: true, missingOk: true);
                if (mods is null) continue;
                if (folders.Count == 32) { truncated = true; break; }
                folders.Add(candidate);
            }
            catch (McpFileFault) { /* Skip non-directories, links and inaccessible entries. */ }
        }
        return (folders.ToArray(), truncated);
    }

    internal static LocalModScan Scan(McpLocalPath source, ModTargetBuild target, McpFilePolicy policy,
        LauncherWorkshopRegistry registry, CancellationToken ct)
    {
        var root = McpLocalPath.Parse(Path.TrimEndingDirectorySeparator(target.Directory));
        if (policy.Blocks(root) || policy.Blocks(source)) throw new InvalidDataException();
        using var build = new McpWindowsFiles.Chain(root, root.Parts.Length);
        using var parent = new McpWindowsFiles.Chain(source, source.Parts.Length - 1);
        using var entry = McpWindowsFiles.Open(parent.Directory, source.Leaf)!;
        bool folder = entry.IsDirectory;
        using var tree = folder ? new McpWindowsFiles.Chain(source, source.Parts.Length) : null;
        var (names, truncated) = folder ? McpWindowsFiles.Enumerate(tree!.Directory, 512, ct)
            : (new List<string> { source.Leaf }, false);
        List<LocalModItem> items = [];
        long remaining = LauncherWorkshopStore.MaxPackageBytes;
        foreach (string name in names.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!McpLocalPath.SafeName(name)) continue;
            string ext = Path.GetExtension(name).ToLowerInvariant();
            // The consent dialog covers DLL and ZIP names only, including a single picked file.
            if (ext is not (".zip" or ".dll")) continue;
            if (items.Count == 32) { truncated = true; break; }
            string file = folder ? Path.Combine(source.Value, name) : source.Value;
            var check = new LocalModMigration(ct) { _item = new($"m{items.Count + 1}", file, "unsupported_layout") };
            try
            {
                var parsed = McpLocalPath.Parse(file);
                if (policy.Blocks(parsed)) continue;
                using var pinned = McpWindowsFiles.Open(tree?.Directory ?? parent.Directory, name, read: true)!;
                if (pinned.Length is <= 0 or > LauncherWorkshopStore.MaxPackageBytes) check.Block("invalid_size");
                else if (pinned.Length > remaining) check.Block("scan_limit");
                else
                {
                    remaining -= pinned.Length;
                    LauncherWorkshopStore.ImportLocalModToRepos(file, [target], registry: registry, migration: check);
                }
            }
            catch (Exception e) when (e is McpFileFault or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                check.Block("unreadable");
            }
            items.Add(check._item);
        }
        return new(Guid.NewGuid().ToString("N"), source.Value, target, items.ToArray(), truncated);
    }

    // Each destination is created exclusively under a verified parent. Keep the handle until
    // ledger commit, so a failed batch can only undo files that it actually created.
    internal void CreateFile(string staged, string destination, string sha)
    {
        var path = McpLocalPath.Parse(destination);
        int depth = path.Parts.Length - 1;
        for (var dir = new DirectoryInfo(path.Parent); !dir.Exists && depth > 0; dir = dir.Parent!) depth--;
        for (; depth < path.Parts.Length - 1; depth++)
        {
            using var parent = new McpWindowsFiles.Chain(path, depth);
            using var folder = McpWindowsFiles.Create(parent.Directory, path.Parts[depth], directory: true);
            _directories.Add((McpLocalPath.Parse(path.Root + string.Join('\\', path.Parts.Take(depth + 1))), folder.Id));
        }
        using var chain = new McpWindowsFiles.Chain(path, depth);
        using var input = File.OpenRead(staged);
        var output = McpWindowsFiles.Create(chain.Directory, path.Leaf, directory: false);
        _created.Add(output);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[64 * 1024];
        long position = 0;
        int count;
        while ((count = input.Read(bytes)) > 0)
        {
            _ct.ThrowIfCancellationRequested();
            hash.AppendData(bytes, 0, count);
            RandomAccess.Write(output.Handle, bytes.AsSpan(0, count), position);
            position += count;
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        RandomAccess.FlushToDisk(output.Handle);
    }

    internal static string Import(LocalModScan scan, string scanId, string[] ids, McpFilePolicy policy,
        LauncherWorkshopRegistry registry, CancellationToken ct)
    {
        var selected = scan.Select(scanId, ids);
        if (selected.Length == 0) return "invalid_selection";
        var root = McpLocalPath.Parse(Path.TrimEndingDirectorySeparator(scan.Target.Directory));
        if (policy.Blocks(root)) return "unsafe_path";
        // The AI confirmation handler owns PortOperation.TryEnter. Keep one
        // write lease through shadow registration and any file compensation.
        var acquire = LauncherWorkshopStore.AcquireRepoWriteLock;
        using var lease = acquire?.Invoke(scan.Target.Repo, ct).GetAwaiter().GetResult();
        if (acquire != null && !LauncherWorkshopStore.CurrentDeploymentTarget(scan.Target)) return "target_changed";
        using var cache = DownloadPackageCache.BeginBatch();
        using var build = new McpWindowsFiles.Chain(root, root.Parts.Length);
        var batch = new LocalModMigration(ct);
        bool committed = false, restored = true;
        try
        {
            committed = registry.AddWithBackup(shadow =>
            {
                foreach (var item in selected)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = McpLocalPath.Parse(item.File);
                    if (policy.Blocks(path)) return false;
                    using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
                    using var source = McpWindowsFiles.Open(chain.Directory, path.Leaf, read: true)!;
                    if (source.Length is <= 0 or > LauncherWorkshopStore.MaxPackageBytes ||
                        LauncherWorkshopStore.ComputeFileSha256(path.Value) != item.Sha256) return false;
                    batch._expected = item;
                    if (!LauncherWorkshopStore.ImportLocalModToRepos(item.File, [scan.Target], registry: shadow,
                        migration: batch).Ok) return false;
                }
                return !ct.IsCancellationRequested;
            });
        }
        catch (Exception e) when (e is McpFileFault or IOException or UnauthorizedAccessException or InvalidDataException
            or OperationCanceledException or ArgumentException or JsonException) { }
        finally
        {
            foreach (var file in batch._created)
            {
                try { if (!committed) McpWindowsFiles.Delete(file); }
                catch (McpFileFault) { restored = false; }
                finally { file.Dispose(); }
            }
            if (!committed)
            {
                batch._directories.Reverse();
                foreach (var (path, id) in batch._directories)
                {
                    try
                    {
                        using var chain = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
                        using var folder = McpWindowsFiles.Open(chain.Directory, path.Leaf, directoryOnly: true, remove: true)!;
                        if (folder.Id == id) McpWindowsFiles.Delete(folder);
                    }
                    catch (McpFileFault) { restored = false; }
                }
            }
        }
        return committed ? "completed" : restored ? "rolled_back" : "rollback_incomplete";
    }
}

internal sealed partial class LauncherWorkshopRegistry
{
    internal bool AddWithBackup(Func<LauncherWorkshopRegistry, bool> apply)
    {
        lock (s_gate)
        {
            string pending = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool exists = File.Exists(_filePath);
            try
            {
                if (exists)
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(_filePath));
                    var rows = json.RootElement;
                    if (rows.ValueKind == JsonValueKind.Object &&
                        (!rows.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                         !schema.TryGetInt32(out int version) ||
                         version != CurrentSchemaVersion || !rows.TryGetProperty("records", out rows))) return false;
                    if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != LoadCore().Count) return false;
                    File.Copy(_filePath, pending);
                }
                if (!apply(new LauncherWorkshopRegistry(pending))) return false;
                if (exists) File.Replace(pending, _filePath, _filePath + ".pre-migration.bak");
                else File.Move(pending, _filePath);
                return true;
            }
            finally
            {
                try { File.Delete(pending); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
