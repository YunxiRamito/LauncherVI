using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 一个仓库「上次被看到时」的样子。只记指纹与时间，不存目录内容本身。
/// </summary>
internal sealed class RepositorySeenEntry
{
    /// <summary>见 <see cref="LauncherRepositorySeenStore.Fingerprint(RepositoryRecord)"/>。</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>最后一次被看到的时间（UTC ISO-8601），只用于排查"这标怎么还亮着"。</summary>
    public string SeenAt { get; set; } = string.Empty;
}

internal sealed class RepositorySeenState
{
    /// <summary>文件格式版本；以后指纹规则改了可以靠它整体作废旧快照。</summary>
    public int Version { get; set; } = 1;

    /// <summary>键是目录里的仓库标识 <c>owner/name</c>（不区分大小写）。</summary>
    public Dictionary<string, RepositorySeenEntry> Repos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 首页仓库列表「New」标记的快照。
/// <para>
/// 存的是"用户上次看到这个仓库时它的指纹"。每次拉目录都拿当前指纹和这里比：
/// 不一样就是这期间有更新；用户点开该仓库（进版本页）即视为已读，指纹当场写回。
/// 目录里第一次出现的仓库没有"上次"可比，只记基线、不点标记（否则首次启动满屏 New）。
/// </para>
/// <para>
/// 文件落在启动器数据目录（<see cref="LauncherPaths.DataDir"/>）下，跟 settings.json /
/// repository-filter.json 同一层，路径规则见 agent.md 第 13 节 —— 不自己拼 %LOCALAPPDATA%。
/// 读取失败、文件损坏、目录是只读的一律降级成"没有快照"（这次不打标记），不抛给界面。
/// </para>
/// </summary>
internal static class LauncherRepositorySeenStore
{
    /// <summary>仓库一多，这份文件也就几十 KB；超过这个尺寸当损坏处理，免得读一个巨型文件卡住启动。</summary>
    private const int MaxBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 8,
    };

    private static readonly object Gate = new();
    private static RepositorySeenState? _cached;

    /// <summary>快照文件：<c>&lt;数据目录&gt;\repository-seen.json</c>。</summary>
    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "repository-seen.json");

    /// <summary>
    /// 「有更新」的判定依据：版本标识、展示版本号、构建时间，以及该版本有几个可用构建。
    /// <para>
    /// 这四项覆盖了用户在首页能感知到的变化：新版本出现、同一版本被重新构建（builtAt 变）、
    /// 版本标签改名、可部署的构建从 0 变 1（例如某个显卡的包补齐了）。
    /// 刻意不放进来的：图标地址、简介、标题 —— 改文案不算"仓库有更新"，不该点亮标记。
    /// </para>
    /// </summary>
    internal static string Fingerprint(RepositoryRecord repository)
    {
        var builder = new StringBuilder(64);
        foreach (var version in repository.Versions.OrderBy(version => version.Name, StringComparer.Ordinal))
        {
            builder.Append(version.Name).Append('@')
                .Append(version.DisplayName).Append('@')
                .Append(version.BuiltAt).Append('@')
                .Append(version.Builds.Count(build => build.Asset.IsUsable).ToString(CultureInfo.InvariantCulture))
                .Append('|');
        }
        return builder.ToString();
    }

    /// <summary>取上次看到的指纹；没有记录（第一次见到这个仓库）返回 false。</summary>
    internal static bool TryGet(string repo, out string fingerprint)
    {
        fingerprint = string.Empty;
        if (string.IsNullOrWhiteSpace(repo))
            return false;

        lock (Gate)
        {
            if (!Current().Repos.TryGetValue(repo, out var entry) || entry is null)
                return false;
            fingerprint = entry.Fingerprint;
            return fingerprint.Length > 0;
        }
    }

    /// <summary>用户已经看过这个仓库的当前状态：把指纹写回，标记随之熄灭。</summary>
    internal static void Remember(string repo, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(repo) || fingerprint.Length == 0)
            return;

        lock (Gate)
        {
            var state = Current();
            state.Repos[repo] = new RepositorySeenEntry
            {
                Fingerprint = fingerprint,
                SeenAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };
            Write(state);
        }
    }

    /// <summary>一次性写入一批基线（目录里第一次出现的那些仓库），只落一次盘。</summary>
    internal static void Remember(IReadOnlyList<(string Repo, string Fingerprint)> entries)
    {
        if (entries.Count == 0)
            return;

        lock (Gate)
        {
            var state = Current();
            string seenAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var (repo, fingerprint) in entries)
            {
                if (string.IsNullOrWhiteSpace(repo) || fingerprint.Length == 0)
                    continue;
                state.Repos[repo] = new RepositorySeenEntry { Fingerprint = fingerprint, SeenAt = seenAt };
            }
            Write(state);
        }
    }

    private static RepositorySeenState Current()
    {
        lock (Gate)
            return _cached ??= Load();
    }

    private static RepositorySeenState Load()
    {
        var saved = Read();
        // 反序列化出来的 Dictionary 自带默认比较器，这里统一换成不区分大小写的那一份：
        // 目录里的 owner 大小写偶尔会变，换了写法不该让整排仓库重新变成"第一次见到"。
        var repos = new Dictionary<string, RepositorySeenEntry>(StringComparer.OrdinalIgnoreCase);
        // 文件里写成 "repos": null 也能把属性置空，别让一行坏 JSON 把取快照的地方打成 NRE。
        if (saved?.Repos is { } savedRepos)
        {
            foreach (var pair in savedRepos)
            {
                if (pair.Key.Length == 0 || pair.Value is null || pair.Value.Fingerprint.Length == 0)
                    continue;
                repos[pair.Key] = pair.Value;
            }
        }
        return new RepositorySeenState { Version = 1, Repos = repos };
    }

    private static RepositorySeenState? Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            if (new FileInfo(FilePath).Length > MaxBytes)
            {
                LauncherLog.Write("repository", $"仓库未读快照过大（>{MaxBytes} 字节），本次当作没有快照处理：{FilePath}");
                return null;
            }
            return JsonSerializer.Deserialize<RepositorySeenState>(File.ReadAllText(FilePath), Json);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            LauncherLog.Write("repository", $"读取仓库未读快照失败：{error.Message}");
            return null;
        }
    }

    private static void Write(RepositorySeenState state)
    {
        try
        {
            LauncherPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(state, Json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 写不进去只影响"这次点开算不算已读"，界面照常运行。
            LauncherLog.Write("repository", $"写入仓库未读快照失败：{error.Message}");
        }
    }
}
