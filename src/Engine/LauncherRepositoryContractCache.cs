using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

/// <summary>
/// 已装版本的「启动契约」本地快照。
///
/// 站点目录（<c>repos.json</c>）会按保留策略裁掉旧版本，甚至整个仓库下架。目录里的版本条目同时是
/// 「能下载什么」和「已装版本怎么启动」——条目一没，本机那份还躺在磁盘上的旧版本就失去
/// <c>launch</c> / <c>settings</c> / <c>extras</c> / <c>shaderCache</c> 契约，既开不了游戏，仓库列表里也看不到它。
///
/// 这里把「已装版本」对应的目录条目原样存一份：
/// <list type="bullet">
/// <item>仓库和版本仍在线上目录里：线上为准（契约有修订就跟着更新），并刷新本地快照；</item>
/// <item>版本被裁、整个仓库被删、目录 404 / 服务器不可用：用本地快照补回，界面标「已下架」，
/// 只用于启动，不再提供下载与更新；</item>
/// <item>该版本在本机被卸载（磁盘上已无构建）：快照随之清掉，不留孤儿。</item>
/// </list>
/// 快照只存目录里公开的条目，不含令牌、账号或本机路径。
/// </summary>
internal static class LauncherRepositoryContractCache
{
    private const int SchemaVersion = 1;

    private static readonly object Gate = new();

    internal static string StoreFile => Path.Combine(LauncherPaths.DataDir, "repo-contract-v2-cache.json");

    /// <summary>一个已装版本的快照：仓库级字段 + 只含该版本的 <c>versions</c> 数组。</summary>
    internal sealed record Entry(string Repo, string Version, string SavedAt, JsonObject Item);

    // ------------------------------------------------------------------ 对外入口

    internal static bool MatchesBuild(InstalledBuild record, RepositoryBuild build) =>
        Same(record.BuildId, build.Id) && Same(record.FileName, build.Asset.FileName)
        && Same(record.Sha256, build.Asset.Sha256) && record.SizeBytes == build.Asset.SizeBytes;

    // 同名版本可能重新打包。只让已装构建对应的目录条目刷新契约，避免下架后丢失原来的摘要。
    private static bool MatchesInstallation(ILookup<string, InstalledBuild> installed, string repo, RepositoryVersion version) =>
        installed[repo].Any(record => Same(record.Version, version.Name)
            && version.Builds.Any(build => MatchesBuild(record, build)));

    /// <summary>
    /// 在同一把锁内先原子保存本次下载对应的契约，再登记构建。这样并行目录刷新不能在
    /// 两次写入之间把新快照当成孤儿删除。若登记失败，还原同名版本原来的启动契约。
    /// </summary>
    internal static InstalledBuild RecordInstalled(RepositoryVersion version, InstalledBuild build,
        bool alreadyRegistered = false, Action? publish = null)
    {
        if (version.Retired || !version.IsLauncherCompatible || version.ContractSource is not { } source
            || string.IsNullOrWhiteSpace(build.Version) || !Same(build.Version, version.Name)
            || !Same(TextOf(source.Repository["repo"]), build.Repo)
            || !version.Builds.Any(item => MatchesBuild(build, item)))
            throw new InvalidDataException("缺少与本次部署构建匹配的在线启动契约");

        lock (Gate)
        {
            // Only the final ownership check and rename run here. A catalog refresh must
            // never see the new executable paired with the previous build's contract.
            publish?.Invoke();
            var entries = Load(forUpdate: true);
            if (!Upsert(entries, build.Repo, version, onlyMissing: false))
                return alreadyRegistered ? build : LauncherInstalledBuilds.Record(build);

            string? previous = File.Exists(StoreFile) ? File.ReadAllText(StoreFile) : null;
            Save(entries);
            if (alreadyRegistered) return build;
            try { return LauncherInstalledBuilds.Record(build); }
            catch (Exception registration)
            {
                try
                {
                    if (previous is null) File.Delete(StoreFile);
                    else LauncherPaths.WriteAllTextAtomic(StoreFile, previous);
                }
                catch (Exception restore)
                {
                    throw new AggregateException("构建登记失败，启动契约也未能还原", registration, restore);
                }
                throw;
            }
        }
    }

    /// <summary>旧版在登记之后没有立即保存快照。即使目录未变，也补齐本机已有的安装。</summary>
    internal static void Backfill(RepositoryCatalog current)
    {
        try
        {
            lock (Gate)
            {
                var entries = Load(forUpdate: true);
                var installed = LauncherInstalledBuilds.CapturePresentBuilds();
                bool changed = false;
                foreach (var repo in current.Repositories)
                    foreach (var version in repo.Versions)
                        if (!version.Retired && MatchesInstallation(installed, repo.Repo, version))
                            changed |= Upsert(entries, repo.Repo, version, onlyMissing: true);
                if (changed)
                    Save(entries);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidDataException or InvalidOperationException)
        {
            LauncherLog.Write("repository", $"补存启动契约快照失败，继续使用当前目录：{error.Message}");
        }
    }

    /// <summary>
    /// 线上目录拉取成功后调用：刷新已装版本的快照，再把「线上已没有、本机还装着」的版本并回目录。
    /// 任何缓存读写失败都只记日志，绝不影响目录本身。
    /// </summary>
    internal static RepositoryCatalog Apply(RepositoryCatalog live)
    {
        try
        {
            lock (Gate)
            {
                var cache = Load(forUpdate: true);
                var installed = LauncherInstalledBuilds.CapturePresentBuilds();
                var refreshed = Refresh(cache, live, installed);
                if (!SameEntries(cache, refreshed))
                {
                    try { Save(refreshed); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        LauncherLog.Write("repository", $"保存启动契约快照失败，仍合并本地已装版本：{error.Message}");
                    }
                }
                return Merge(live, refreshed, (repo, version) => installed[repo].Any(item => Same(item.Version, version)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidDataException or InvalidOperationException)
        {
            LauncherLog.Write("repository", $"启动契约快照处理失败（沿用线上目录）：{error.Message}");
            return live;
        }
    }

    /// <summary>
    /// 断网时用本地快照拼出已装目录。只有选择器会传入仅供浏览的缓存，合并不改写快照。
    /// </summary>
    internal static RepositoryCatalog? LoadOffline(RepositoryCatalog? listing = null)
    {
        try
        {
            lock (Gate)
            {
                var cache = Load();
                if (cache.Count == 0)
                    return listing;
                var merged = Merge(listing ?? new RepositoryCatalog(), cache, LauncherInstalledBuilds.CaptureInstalledVersions());
                return merged.Repositories.Count > 0 ? merged : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidDataException or InvalidOperationException)
        {
            LauncherLog.Write("repository", $"读取启动契约快照失败：{error.Message}");
            return listing;
        }
    }

    // ------------------------------------------------------------------ 纯逻辑（测试直接调）

    /// <summary>卸载后立即清理选择器里的旧快照，断网或目录请求仍在途中时也不再显示已卸载的下架版本。</summary>
    internal static void PruneUninstalledVersions(List<RepositoryRecord> repositories,
        Func<string, string, bool> isInstalled)
    {
        for (int index = repositories.Count - 1; index >= 0; index--)
        {
            var repo = repositories[index];
            bool Removed(RepositoryVersion version) => version.Retired && !isInstalled(repo.Repo, version.Name);
            if (!repo.Versions.Any(Removed))
                continue;

            var remaining = repo.Versions.Where(version => !Removed(version)).ToList();
            if (remaining.Count == 0)
                repositories.RemoveAt(index);
            else
                repositories[index] = repo.WithVersions(remaining);
        }
    }

    /// <summary>
    /// 清除已卸载版本的快照。在线构建仍与登记相符时更新契约，下架或同名换包时保留旧快照。
    /// </summary>
    internal static IReadOnlyList<Entry> Refresh(IReadOnlyList<Entry> cache, RepositoryCatalog live,
        ILookup<string, InstalledBuild> installed)
    {
        var result = new List<Entry>();
        foreach (Entry entry in cache)
            if (installed[entry.Repo].Any(item => Same(item.Version, entry.Version)))
                result.Add(entry);

        foreach (var repo in live.Repositories)
            foreach (var version in repo.Versions)
                if (!version.Retired && MatchesInstallation(installed, repo.Repo, version))
                    Upsert(result, repo.Repo, version, onlyMissing: false);
        return result;
    }

    /// <summary>
    /// 把「线上目录里已经没有」的快照版本并回目录，并标记 <see cref="RepositoryVersion.Retired"/>。
    /// 仓库还在线上：把下架的版本追加进该仓库；整个仓库不在：用快照里的仓库信息整仓补回。
    /// </summary>
    internal static RepositoryCatalog Merge(RepositoryCatalog live, IReadOnlyList<Entry> cache,
        Func<string, string, bool> isInstalled)
    {
        var missing = cache
            .Where(entry => isInstalled(entry.Repo, entry.Version))
            .Where(entry => live.Find(entry.Repo)?.Versions.Any(version => Same(version.Name, entry.Version)) != true)
            .ToList();
        if (missing.Count == 0)
            return live;

        // 同仓库的多个下架版本合并成一个条目，再交给同一个容错解析器。
        var grouped = new JsonArray();
        foreach (var group in missing.GroupBy(entry => entry.Repo, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            var item = (JsonObject)first.Item.DeepClone();
            var versions = new JsonArray();
            foreach (Entry entry in group)
                if (entry.Item["versions"] is JsonArray array)
                    foreach (JsonNode? node in array)
                        if (node is not null)
                            versions.Add(node.DeepClone());
            item["versions"] = versions;
            grouped.Add(item);
        }

        RepositoryCatalog retired = RepositoryCatalog.Parse(grouped.ToJsonString());
        var repositories = new List<RepositoryRecord>(live.Repositories);
        foreach (RepositoryRecord record in retired.Repositories)
        {
            foreach (RepositoryVersion version in record.Versions)
                version.Retired = true;

            int index = repositories.FindIndex(item => Same(item.Repo, record.Repo));
            if (index >= 0)
                repositories[index] = repositories[index].WithVersions(
                    repositories[index].Versions.Concat(record.Versions).ToList());
            else
                repositories.Add(record);
        }
        return RepositoryCatalog.Create(repositories, live.Previews);
    }

    // ------------------------------------------------------------------ 内部

    private static bool Upsert(List<Entry> entries, string repo, RepositoryVersion version, bool onlyMissing)
    {
        if (version.ContractSource is not { } source || version.Name.Length == 0)
            return false;
        int index = entries.FindIndex(entry => Same(entry.Repo, repo) && Same(entry.Version, version.Name));
        if (onlyMissing && index >= 0)
            return false;
        var item = new JsonObject();
        foreach (var field in source.Repository)
            if (field.Key != "versions")
                item[field.Key] = field.Value?.DeepClone();
        item["versions"] = new JsonArray(source.Version.DeepClone());
        if (index >= 0 && entries[index].Item.ToJsonString() == item.ToJsonString())
            return false;
        string now = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        var entry = new Entry(repo, version.Name, now, item);
        if (index < 0)
            entries.Add(entry);
        else
            entries[index] = entry;
        return true;
    }

    private static string TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text ?? string.Empty : string.Empty;

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameEntries(IReadOnlyList<Entry> left, IReadOnlyList<Entry> right)
    {
        if (left.Count != right.Count)
            return false;
        for (int index = 0; index < left.Count; index++)
            if (!Same(left[index].Repo, right[index].Repo) || !Same(left[index].Version, right[index].Version)
                || left[index].Item.ToJsonString() != right[index].Item.ToJsonString())
                return false;
        return true;
    }

    private static List<Entry> Load(bool forUpdate = false)
    {
        try
        {
            // Import existing installations on first use. Older launchers ignore
            // requirements, so never write new contracts to their snapshot file.
            string path = File.Exists(StoreFile) ? StoreFile : Path.Combine(LauncherPaths.DataDir, "repo-contract-cache.json");
            JsonNode? root = JsonNode.Parse(File.ReadAllText(path));
            var list = new List<Entry>();
            if (root is JsonObject obj && obj["entries"] is JsonArray entries)
            {
                foreach (JsonNode? node in entries)
                {
                    if (node is not JsonObject entry || entry["item"] is not JsonObject item)
                        continue;
                    string repo = TextOf(entry["repo"]);
                    string version = TextOf(entry["version"]);
                    if (repo.Length > 0 && version.Length > 0)
                        list.Add(new Entry(repo, version, TextOf(entry["savedAt"]), (JsonObject)item.DeepClone()));
                }
            }
            else if (forUpdate)
                throw new InvalidDataException("启动契约快照格式异常，已保留原文件");
            return list;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (forUpdate)
                throw new IOException("启动契约快照不可读，已保留原文件", error);
            // 快照坏了就当没有：宁可退回线上目录，也不让坏文件拦住启动。
            LauncherLog.Write("repository", $"启动契约快照不可读，已忽略：{error.Message}");
            return [];
        }
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static void Save(IReadOnlyList<Entry> entries)
    {
        var array = new JsonArray();
        foreach (Entry entry in entries)
        {
            array.Add(new JsonObject
            {
                ["repo"] = entry.Repo,
                ["version"] = entry.Version,
                ["savedAt"] = entry.SavedAt,
                ["item"] = entry.Item.DeepClone(),
            });
        }
        var root = new JsonObject { ["schema"] = SchemaVersion, ["entries"] = array };
        Directory.CreateDirectory(Path.GetDirectoryName(StoreFile)!);
        LauncherPaths.WriteAllTextAtomic(StoreFile,
            root.ToJsonString(IndentedJson));
    }
}
