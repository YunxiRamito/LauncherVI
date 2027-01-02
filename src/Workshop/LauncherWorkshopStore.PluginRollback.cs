using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    private static string PreviousPlugin(string root, string id) => Path.Combine(root, ".previous-" + id);

    // Snapshot only package-owned files. User data is read from the live directory at
    // commit time, including edits made after a pending rollback was requested.
    private static void CopyPluginPayload(WorkshopInstalledRecord record, string source, string destination, bool restoring)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in record.Files)
        {
            if (string.IsNullOrEmpty(relative) || !LocalModMigration.SafeRelative(relative))
                throw new InvalidDataException("插件文件路径无效。");
            if (relative.StartsWith("data/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!LauncherPaths.TryResolveFileInside(source, relative, out var input) ||
                !LauncherPaths.TryResolveInside(destination, relative, out var output))
                throw new InvalidDataException("插件文件缺失或路径不安全。");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Copy(input, output, overwrite: false);
            string digest = ComputeFileSha256(output);
            if (!hashes.TryAdd(relative, digest) || (record.FileHashes.TryGetValue(relative, out var expected)
                    ? !string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase) : restoring))
                throw new InvalidDataException("插件文件校验失败。");
        }
        if (!hashes.ContainsKey("plugin.json") ||
            !string.Equals(ReadPluginId(destination, record.Version), record.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件清单与登记不符。");
        record.FileHashes = hashes;
    }

    private static string StagePreviousPlugin(WorkshopInstalledRecord current, string target, string stage)
    {
        string payload = Path.Combine(stage, "files");
        CopyPluginPayload(current, target, payload, restoring: false);
        current.PluginRollbackHash = null;
        string path = Path.Combine(stage, "record.json");
        File.WriteAllText(path, JsonSerializer.Serialize(current));
        return ComputeFileSha256(path);
    }

    private static (WorkshopInstalledRecord Record, string Hash, string Manifest) ReadPluginRollback(
        string root, string id, LauncherWorkshopRegistry registry)
    {
        string target = ResolvePluginTarget(root, id, id);
        string dir = PreviousPlugin(root, id);
        var current = registry.ReadInventory().SingleOrDefault(r => r.Kind == "plugin" &&
            r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (current?.SourceType != "workshop" || current.PluginRollbackHash is not { Length: 64 } hash ||
            !LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, target) ||
            !LauncherPaths.TryResolveFileInside(dir, "record.json", out var path) || new FileInfo(path).Length > 8 * 1024 * 1024)
            throw new InvalidDataException("没有可用的插件备份。");
        byte[] bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件备份登记已变化。");
        var old = JsonSerializer.Deserialize<WorkshopInstalledRecord>(bytes);
        if (old is not { Kind: "plugin", SourceType: "workshop", Files: not null, FileHashes: not null } ||
            !string.Equals(old.Id, id, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(old.Version) ||
            !LauncherWorkshopRegistry.SameNormalizedPath(old.InstalledPath, target) ||
            !LauncherPaths.TryResolveFileInside(dir, "files/plugin.json", out var manifest) ||
            !old.FileHashes.Any(pair => pair.Key.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)
                && ComputeFileSha256(manifest) == pair.Value))
            throw new InvalidDataException("插件备份不可用。");
        old.InstalledPath = target;
        old.PluginRollbackHash = null;
        return (old, hash, manifest);
    }

    internal static string? GetPluginRollbackVersion(string id, LauncherWorkshopRegistry? registry = null,
        string? userPluginsRootOverride = null)
    {
        string root = userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot();
        if (!ValidPluginId(id) || !Directory.Exists(PreviousPlugin(root, id))) return null;
        try { return ReadPluginRollback(root, id, registry ?? LauncherWorkshopRegistry.Default()).Record.Version; }
        catch (Exception e) when (InventoryError(e)) { return null; }
    }

    internal static string? GetPluginRollbackManifest(string id)
    {
        try
        {
            var backup = ReadPluginRollback(LauncherPluginHost.UserPluginRoot(), id, LauncherWorkshopRegistry.Default());
            return File.ReadAllText(backup.Manifest, Encoding.UTF8);
        }
        catch (Exception e) when (InventoryError(e)) { return null; }
    }

    internal static WorkshopOperationResult RollbackPlugin(string id, string language = "zh-CN",
        Func<string, bool>? preparePluginReplace = null, Action<string, bool>? completePluginReplace = null,
        bool? restoreEnabled = null, LauncherWorkshopRegistry? registry = null, string? userPluginsRootOverride = null)
    {
        string root = userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot();
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        string stage = Path.Combine(root, $".removed-{Guid.NewGuid():N}");
        bool prepared = false, enabled = false;
        using var batch = DownloadPackageCache.BeginBatch();
        try
        {
            var pending = GetPendingPluginOperation(id, root);
            if (pending != PendingPluginOperation.None) return PendingResult(pending, language, false);
            var (record, hash, _) = ReadPluginRollback(root, id, reg);
            CopyPluginPayload(record, Path.Combine(PreviousPlugin(root, id), "files"), stage, restoring: true);
            if (preparePluginReplace is not null)
            {
                enabled = preparePluginReplace(id);
                prepared = true;
            }
            enabled = restoreEnabled ?? (prepared ? enabled : reg.Find("plugin", id)?.Enabled ?? record.Enabled);
            record.Enabled = enabled;
            var result = ChangePlugin(root, id, record.InstalledPath, reg, language, record, stage, rollbackHash: hash);
            return result ?? new(true, Loc(language, $"已回退到 {record.Version}。", $"已還原至 {record.Version}。",
                $"Restored version {record.Version}.", $"バージョン {record.Version} に戻しました。"), record.InstalledPath, record);
        }
        catch (Exception error) when (InventoryError(error))
        {
            LauncherLog.Write("workshop", $"Plugin rollback failed for {id}: {error.Message}");
            return new(false, Loc(language, "插件回退未完成，请检查备份和文件权限。", "外掛還原未完成，請檢查備份和檔案權限。",
                "Could not restore the plugin. Check the backup and file permissions.",
                "プラグインを復元できませんでした。バックアップとファイルのアクセス権を確認してください。"));
        }
        finally
        {
            LauncherPaths.DeleteTree(stage);
            if (prepared) completePluginReplace?.Invoke(id, enabled);
        }
    }
}
