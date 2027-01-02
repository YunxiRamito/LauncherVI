using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum PendingPluginOperation { None, Update, Remove, Rollback }

internal static partial class LauncherWorkshopStore
{
    // Never persist an absolute target, a file list, or an extracted directory to be trusted on restart.
    private sealed record PluginChange(string Id, string Folder, string ManifestHash,
        string? PackageHash, string? Version, string? DisplayName, bool Enabled, bool AllowManual);

    private static bool ValidPluginId(string id) => LauncherWorkshopCatalogParser.IsValidExtensionId(id)
        && id == id.Trim() && !IsBundledWidgetId(id);

    private static string ResolvePluginTarget(string root, string id, string folder)
    {
        if (!ValidPluginId(id) || string.IsNullOrWhiteSpace(folder) || folder.StartsWith('.') ||
            folder.EndsWith('.') || folder != folder.Trim() || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            IsBundledWidgetId(folder) || !LauncherPaths.TryResolveInside(root, folder, out var target) ||
            LauncherPaths.HasReparsePoint(root, target))
            throw new InvalidDataException("插件目标路径校验失败。");
        return target;
    }

    private static string PendingFolder(string root, string id) => Path.Combine(root, ".pending-" + id);

    internal static bool IsPluginBackup(string folder) =>
        folder.Length > 42 && folder.AsSpan(folder.Length - 42, 10).Equals(".rollback-", StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(folder.AsSpan(folder.Length - 32), "N", out _);

    internal static PendingPluginOperation GetPendingPluginOperation(string id, string? userPluginsRootOverride = null)
    {
        if (!ValidPluginId(id)) return PendingPluginOperation.None;
        string dir = PendingFolder(userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot(), id);
        if (File.Exists(Path.Combine(dir, "rollback.json"))) return PendingPluginOperation.Rollback;
        if (File.Exists(Path.Combine(dir, "remove.json"))) return PendingPluginOperation.Remove;
        return File.Exists(Path.Combine(dir, "update.json")) ? PendingPluginOperation.Update : PendingPluginOperation.None;
    }

    private static WorkshopOperationResult PendingResult(PendingPluginOperation operation, string language, bool accepted) =>
        new(accepted, operation == PendingPluginOperation.Rollback
            ? Loc(language, "重启启动器后将回退此插件。", "重新啟動啟動器後將還原此外掛。",
                "The previous version will be restored when the launcher restarts.", "ランチャーの再起動後に以前のバージョンに戻します。")
            : operation == PendingPluginOperation.Remove
            ? Loc(language, "重启启动器后将卸载此插件。", "重新啟動啟動器後將解除安裝此外掛。",
                "This plugin will be removed when the launcher restarts.", "ランチャーの再起動後にプラグインを削除します。")
            : Loc(language, "重启启动器后将更新此插件。", "重新啟動啟動器後將更新此外掛。",
                "This plugin will be updated when the launcher restarts.", "ランチャーの再起動後にプラグインを更新します。"),
            PendingRestart: true);

    // The plugin API exposes <folder>/data as writable storage. Leave a data-only folder
    // on uninstall and merge it into the next installation without following links.
    internal static bool IsPluginDataOnly(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).All(path => Directory.Exists(path) &&
            Path.GetFileName(path).Equals("data", StringComparison.OrdinalIgnoreCase));

    internal static void PreservePluginData(string original, string staged)
    {
        string data = Path.Combine(original, "data");
        if (!Occupied(data)) return;
        var dirs = new Stack<string>();
        dirs.Push(data);
        while (dirs.TryPop(out var source))
        {
            if (LauncherPaths.HasReparsePoint(original, source) || !Directory.Exists(source))
                throw new InvalidDataException("插件数据目录不安全。");
            string destination = Path.Combine(staged, Path.GetRelativePath(original, source));
            Directory.CreateDirectory(destination);
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("插件数据包含链接。");
                if (entry is DirectoryInfo) dirs.Push(entry.FullName);
                else File.Copy(entry.FullName, Path.Combine(destination, entry.Name), overwrite: true);
            }
        }
    }

    internal static WorkshopOperationResult RemovePlugin(string root, string id, string folder,
        LauncherWorkshopRegistry registry, string language, bool allowManual = true)
    {
        try
        {
            string target = ResolvePluginTarget(root, id, folder);
            var pending = ChangePlugin(root, id, target, registry, language, allowManual: allowManual);
            if (pending is not null) return pending;
            return new(true, Loc(language, $"已卸载插件「{id}」。", $"已解除安裝外掛「{id}」。",
                $"Uninstalled plugin \"{id}\".", $"プラグイン「{id}」をアンインストールしました。"));
        }
        catch (Exception error) when (InventoryError(error))
        {
            LauncherLog.Write("workshop", $"Plugin removal failed for {id}: {error.Message}");
            return new(false, Loc(language,
                "插件卸载未完成，请检查安装位置和文件权限后重试。",
                "外掛解除安裝未完成，請檢查安裝位置和檔案權限後重試。",
                "Could not remove the plugin. Check its installation folder and file permissions, then try again.",
                "プラグインを削除できませんでした。インストール先とファイルのアクセス権を確認してから、もう一度お試しください。"));
        }
    }

    private static WorkshopOperationResult? ChangePlugin(string root, string id, string target,
        LauncherWorkshopRegistry registry, string language, WorkshopInstalledRecord? record = null,
        string? extracted = null, string? package = null, PluginChange? replay = null, bool allowManual = false,
        string? rollbackHash = null, List<WorkshopInstalledRecord>? updated = null)
    {
        lock (LauncherWorkshopRegistry.MutationGate)
        {
            var pending = GetPendingPluginOperation(id, root);
            if (replay is null && pending != PendingPluginOperation.None) return PendingResult(pending, language, false);
            var matches = registry.ReadInventory().Where(r => r.Kind == "plugin" &&
                r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new InvalidDataException("插件安装记录不唯一。");
            var current = matches.FirstOrDefault();
            if (rollbackHash is not null && current?.PluginRollbackHash != rollbackHash)
                throw new InvalidDataException("待回退插件已变更。");
            if (current is not null && !string.IsNullOrWhiteSpace(current.InstalledPath) &&
                !LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, target))
                throw new InvalidDataException("插件安装位置已变化。");
            bool exists = Directory.Exists(target) && !IsPluginDataOnly(target);
            if (!exists && rollbackHash is not null) throw new InvalidDataException("原插件已不存在。");
            string manifestHash = "";
            if (exists)
            {
                // A matching ID alone is not proof of Workshop ownership. Only an explicit
                // removal from the plugin host may target a manually installed folder.
                bool manualRemoval = record is null && allowManual;
                if (!manualRemoval && (current?.SourceType != "workshop" ||
                    string.IsNullOrWhiteSpace(current.InstalledPath) || string.IsNullOrWhiteSpace(current.Version)))
                    throw new InvalidDataException(Loc(language,
                        "同名插件未由工坊管理，已保留原文件。", "同名外掛未由工坊管理，已保留原檔案。",
                        "A plugin with this ID is not managed by the Workshop. Its files were kept.",
                        "同じ ID のプラグインはワークショップの管理外のため、元のファイルを保持しました。"));
                if (!LauncherPaths.TryResolveFileInside(target, "plugin.json", out var manifest) ||
                    !string.Equals(ReadPluginId(target, manualRemoval ? null : current?.Version), id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("现有插件与目标不匹配。");
                manifestHash = ComputeFileSha256(manifest);
            }
            if (replay is not null && (!exists || replay.ManifestHash != manifestHash))
                throw new InvalidDataException("待处理插件已被替换。");
            if (!exists && record is null)
            {
                registry.Remove("plugin", id);
                if (current?.PluginRollbackHash is not null) LauncherPaths.DeleteTree(PreviousPlugin(root, id));
                return null;
            }

            string stage = extracted ?? Path.Combine(root, $".removed-{Guid.NewGuid():N}");
            string previous = PreviousPlugin(root, id);
            string? snapshot = null;
            bool committing = false;
            bool swapping = false;
            try
            {
                Directory.CreateDirectory(stage);
                if (exists && record is not null && rollbackHash is null)
                {
                    if (current!.Version.Equals(record.Version, StringComparison.OrdinalIgnoreCase))
                        record.PluginRollbackHash = current.PluginRollbackHash;
                    else
                    {
                        if (Occupied(previous) && (current.PluginRollbackHash is null ||
                            LauncherPaths.HasReparsePoint(root, previous)))
                            throw new InvalidDataException("插件备份目录已被其他文件占用。");
                        snapshot = Path.Combine(root, $".removed-{Guid.NewGuid():N}");
                        record.PluginRollbackHash = StagePreviousPlugin(current, target, snapshot);
                    }
                }
                PreservePluginData(target, stage);
                swapping = true;
                LauncherPaths.ReplaceDirectory(stage, target, () =>
                {
                    committing = true;
                    if (record is null) registry.Remove("plugin", id);
                    else if (snapshot is not null)
                        LauncherPaths.ReplaceDirectory(snapshot, previous, () => registry.Upsert(record));
                    else registry.Upsert(record);
                });
                if ((record is null || rollbackHash is not null) && current?.PluginRollbackHash is not null)
                    LauncherPaths.DeleteTree(previous);
                if (snapshot is not null && record is not null) updated?.Add(record);
                if (record is null)
                {
                    try { Directory.Delete(target, recursive: false); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Keep user data. */ }
                }
                return null;
            }
            catch (Exception e) when (!committing && exists && replay is null && Directory.Exists(target) &&
                (swapping && (e is UnauthorizedAccessException || e is IOException && (e.HResult & 0xffff) == 5) ||
                 e is IOException && (e.HResult & 0xffff) is 32 or 33))
            {
                var change = new PluginChange(id, Path.GetFileName(target), manifestHash,
                    rollbackHash ?? record?.Sha256, record?.Version, record?.DisplayName, record?.Enabled ?? false, allowManual);
                var operation = rollbackHash is not null ? PendingPluginOperation.Rollback :
                    record is null ? PendingPluginOperation.Remove : PendingPluginOperation.Update;
                string temp = Path.Combine(root, $".removed-{Guid.NewGuid():N}");
                try
                {
                    Directory.CreateDirectory(temp);
                    if (package is not null) File.Copy(package, Path.Combine(temp, "package.zip"));
                    File.WriteAllText(Path.Combine(temp, operation.ToString().ToLowerInvariant() + ".json"), JsonSerializer.Serialize(change));
                    Directory.Move(temp, PendingFolder(root, id));
                }
                finally { LauncherPaths.DeleteTree(temp); }
                return PendingResult(operation, language, true);
            }
            finally
            {
                if (extracted is null) LauncherPaths.DeleteTree(stage);
                if (snapshot is not null) LauncherPaths.DeleteTree(snapshot);
            }
        }
    }

    internal static void ApplyPendingPluginOperations(string root, LauncherWorkshopRegistry registry,
        List<WorkshopInstalledRecord>? updated = null)
    {
        if (!Directory.Exists(root) || LauncherPaths.HasReparsePoint(root, root)) return;
        string[] folders;
        try
        {
            // A crash between the two renames leaves only the old copy. Restore it before
            // checking the pinned manifest. Never remove an unrelated or newer directory.
            foreach (string backup in Directory.GetDirectories(root, "*.rollback-*"))
            {
                if (!IsPluginBackup(Path.GetFileName(backup)) || LauncherPaths.HasReparsePoint(root, backup)) continue;
                string target = backup[..^42];
                if (Occupied(target) || !LauncherPaths.TryResolveFileInside(backup, "plugin.json", out _)) continue;
                try
                {
                    string? id = ReadPluginId(backup);
                    if (id is not null && ResolvePluginTarget(root, id, Path.GetFileName(target)) == target)
                        Directory.Move(backup, target);
                }
                catch (Exception e) when (InventoryError(e)) { LauncherLog.Write("plugins", e.Message); }
            }
            folders = Directory.GetDirectories(root, ".pending-*");
        }
        catch (Exception e) when (InventoryError(e)) { LauncherLog.Write("plugins", e.Message); return; }
        if (folders.Length == 0) return;
        using var batch = DownloadPackageCache.BeginBatch();
        foreach (string dir in folders)
        {
            string stage = Path.Combine(root, $".removed-{Guid.NewGuid():N}");
            try
            {
                string id = Path.GetFileName(dir)[".pending-".Length..];
                var operation = GetPendingPluginOperation(id, root);
                if (operation == PendingPluginOperation.None || LauncherPaths.HasReparsePoint(root, dir)) continue;
                bool update = operation == PendingPluginOperation.Update;
                bool rollback = operation == PendingPluginOperation.Rollback;
                string marker = operation.ToString().ToLowerInvariant() + ".json";
                if (!LauncherPaths.TryResolveFileInside(dir, marker, out var metadata) ||
                    new FileInfo(metadata).Length > 16384) continue;
                var change = JsonSerializer.Deserialize<PluginChange>(File.ReadAllText(metadata));
                if (change is null || change.Id != id || (update || rollback) != (change.PackageHash is not null))
                    throw new InvalidDataException("待处理插件信息不匹配。");
                string target = ResolvePluginTarget(root, id, change.Folder);
                WorkshopInstalledRecord? record = null;
                if (update)
                {
                    if (!LauncherPaths.TryResolveFileInside(dir, "package.zip", out var zip) ||
                        string.IsNullOrEmpty(change.Version) || ComputeFileSha256(zip) != change.PackageHash)
                        throw new InvalidDataException("待更新插件包校验失败。");
                    Directory.CreateDirectory(stage);
                    var files = ExtractZipSafely(zip, stage);
                    if (!string.Equals(ReadPluginId(stage, change.Version), id, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("待更新插件清单不匹配。");
                    record = new WorkshopInstalledRecord
                    {
                        Id = id, Kind = "plugin", SourceType = "workshop", DisplayName = change.DisplayName ?? id,
                        Version = change.Version, Sha256 = change.PackageHash!, InstalledPath = target, Files = files,
                        Enabled = change.Enabled, InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
                    };
                }
                else if (rollback)
                {
                    var backup = ReadPluginRollback(root, id, registry);
                    if (backup.Hash != change.PackageHash) throw new InvalidDataException("待回退插件备份已变化。");
                    record = backup.Record;
                    CopyPluginPayload(record, Path.Combine(PreviousPlugin(root, id), "files"), stage, restoring: true);
                    record.Enabled = change.Enabled;
                }
                ChangePlugin(root, id, target, registry, "zh-CN", record, stage, replay: change,
                    allowManual: change.AllowManual, rollbackHash: rollback ? change.PackageHash : null, updated: updated);
                LauncherPaths.DeleteTree(dir);
            }
            catch (Exception e) when (InventoryError(e))
            {
                LauncherLog.Write("plugins", $"启动时处理插件变更失败：{e.Message}");
                if (e is JsonException or InvalidDataException) LauncherPaths.DeleteTree(dir);
            }
            finally { LauncherPaths.DeleteTree(stage); }
        }
    }
}
