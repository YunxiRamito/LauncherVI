using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 游戏归档预检。
///
/// Darner / VIctory 这类端口启动时只在 <c>game_scarlett_master.exe</c> 旁边找
/// anim.rpf / levels.rpf 这一套 Xbox 包归档，不会去父目录或子目录里翻；缺一个就打印
/// 「N of the game's archives are not beside …」然后 exit 1。启动器这一侧收到的只是
/// 「游戏异常退出（代码 1）」，用户看不出其实是游戏目录指到了包的外层。
///
/// 这里把同一份清单提前判一遍：归档一个都不在、却在某个子目录里凑齐了，就说明
/// 游戏目录选到了多套一层的文件夹（解压时很常见），启动前直接把话说清楚。
/// 反过来，一个归档都找不到、子目录里也没有 —— 那可能压根不是这份游戏的目录
/// （自定义仓库、别的游戏），不做判断，免得把能用的配置拦下来。
/// </summary>
internal static class LauncherGameAssets
{
    /// <summary>端口要求与游戏程序同目录的归档（与 Darner 的归档检查一致）。</summary>
    internal static readonly string[] Archives =
    [
        "anim.rpf", "appdata0.rpf", "audio.rpf", "common.rpf", "data.rpf", "levels.rpf",
        "movies.rpf", "navmeshes.rpf", "packs.rpf", "script.rpf", "shaders.rpf", "textures.rpf",
    ];

    /// <summary>与游戏程序同级需要的 4 个标题随附 DLL。</summary>
    internal static readonly string[] TitleDlls =
    [
        "XboxBvhBuilder.dll", "amd_fidelityfx_loader_xbox.dll", "libHttpClient.GDK.dll", "Bink2Scarlett.dll",
    ];

    /// <summary>子目录探测的目录数上限：只是给提示用，不值得为一个选错的目录扫全盘。</summary>
    private const int MaxProbeDirs = 256;
    internal const string ScarlettExecutable = "game_scarlett_master.exe";

    private static readonly string[] ProbeNoise =
    [
        "$recycle.bin", "system volume information", "windows", "program files", "program files (x86)",
        "programdata", "appdata", "node_modules", ".git",
    ];

    /// <summary>
    /// 一次归档检查的结果。
    /// <para><see cref="Ok"/> 为 true 表示「可以继续启动」—— 归档齐了，或者这里根本不是
    /// 这套游戏的目录，没有证据下结论。</para>
    /// <para><see cref="Missing"/> 是游戏程序旁边缺的归档名。</para>
    /// <para><see cref="ArchiveDir"/> 只在「整套归档在别处」时非空，指向那层目录。</para>
    /// </summary>
    internal readonly record struct ArchiveCheck(bool Ok, IReadOnlyList<string> Missing, string ArchiveDir);

    /// <summary>检查游戏程序旁边的归档；<paramref name="gameExePath"/> 为空直接放行。</summary>
    internal static ArchiveCheck Inspect(string gameExePath)
    {
        if (string.IsNullOrWhiteSpace(gameExePath))
            return new ArchiveCheck(true, [], string.Empty);

        string dir = Path.GetDirectoryName(gameExePath) ?? string.Empty;
        if (dir.Length == 0 || !Directory.Exists(dir))
            return new ArchiveCheck(true, [], string.Empty);

        var missing = MissingArchives(dir);
        if (missing.Count == 0)
            return new ArchiveCheck(true, [], string.Empty);

        // 半套包：目录里确实有归档，只是不全。这是真的残缺，不必再找别处。
        if (missing.Count < Archives.Length)
            return new ArchiveCheck(false, missing, string.Empty);

        // 一个都不在：先看看是不是解压多套了一层目录，或是否已有随附标题 DLL 证明确为半套 Scarlett 目录。
        string nested = FindNestedArchiveDir(dir);
        if (nested.Length > 0)
            return new ArchiveCheck(false, missing, nested);

        return MissingTitleDlls(dir).Count < TitleDlls.Length
            ? new ArchiveCheck(false, missing, string.Empty)
            : new ArchiveCheck(true, [], string.Empty);
    }

    /// <summary>目录里缺哪些归档；全齐时返回空表。</summary>
    internal static IReadOnlyList<string> MissingArchives(string dir) => MissingFiles(dir, Archives);

    /// <summary>目录里缺哪些随附标题 DLL；全齐时返回空表。</summary>
    internal static IReadOnlyList<string> MissingTitleDlls(string dir) => MissingFiles(dir, TitleDlls);

    private static IReadOnlyList<string> MissingFiles(string dir, IReadOnlyList<string> expected)
    {
        var missing = new List<string>(expected.Count);
        foreach (string name in expected)
        {
            if (!File.Exists(Path.Combine(dir, name)))
                missing.Add(name);
        }
        return missing;
    }

    /// <summary>
    /// 在 <paramref name="root"/> 下面两层以内找「整套归档都在」的目录，找不到返回空串。
    /// 只看目录名与文件是否存在，不读文件内容。
    /// </summary>
    internal static string FindNestedArchiveDir(string root, int maxDepth = 2)
        => FindNestedArchiveDir(root, maxDepth, requireExecutable: false);

    /// <summary>Resolve a complete nested copy only when there is one unambiguous executable.</summary>
    internal static string FindNestedGameDirectory(string root)
    {
        if (File.Exists(Path.Combine(root, ScarlettExecutable)) && MissingArchives(root).Count == 0)
            return string.Empty;
        return FindNestedArchiveDir(root, 2, requireExecutable: true);
    }

    private static string FindNestedArchiveDir(string root, int maxDepth, bool requireExecutable)
    {
        if (root.Length == 0 || !Directory.Exists(root))
            return string.Empty;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        string candidate = string.Empty;
        while (queue.Count > 0 && visited < MaxProbeDirs)
        {
            var (dir, depth) = queue.Dequeue();
            visited += 1;

            if (depth > 0 && (!requireExecutable || File.Exists(Path.Combine(dir, ScarlettExecutable)))
                && MissingArchives(dir).Count == 0)
            {
                if (!requireExecutable)
                    return dir;
                if (candidate.Length > 0)
                    return string.Empty;
                candidate = dir;
            }

            if (depth >= maxDepth)
                continue;

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(dir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                foreach (string child in children)
                {
                    string name = Path.GetFileName(child);
                    if (ProbeNoise.Contains(name, StringComparer.OrdinalIgnoreCase))
                        continue;
                    var info = new DirectoryInfo(child);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    if (requireExecutable && visited + queue.Count >= MaxProbeDirs)
                        return string.Empty;
                    queue.Enqueue((child, depth + 1));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return queue.Count == 0 ? candidate : string.Empty;
    }
}
