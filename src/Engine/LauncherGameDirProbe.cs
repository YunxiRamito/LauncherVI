using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 用户选完游戏目录之后的状态。
/// <para><see cref="ExeMissing"/> 是这次新增提示要拦住的情况：目录在，但主程序不在。</para>
/// </summary>
internal enum GameDirectoryState
{
    /// <summary>没有给目录（清空选择时）。</summary>
    Unset,

    /// <summary>不是绝对路径，或目录不存在（被移动 / 没有权限）。</summary>
    Missing,

    /// <summary>目录在，但这一层和子目录里都没有游戏主程序。</summary>
    ExeMissing,

    /// <summary>这一层没有主程序，但唯一的子目录里有（解压时多套了一层文件夹）。</summary>
    Nested,

    /// <summary>这一层没有主程序，而子目录里有两份以上：无法替用户选，只能让他指到那一层。</summary>
    Ambiguous,

    /// <summary>主程序就在这一层。</summary>
    Ready,
}

/// <summary>
/// 一次「游戏目录结构 + 主程序」检查的结果。
/// <para><see cref="Executable"/> 是找到的游戏主程序完整路径；<see cref="NestedDirectory"/>
/// 只在 <see cref="GameDirectoryState.Nested"/> 时非空，指向真正含主程序的那一层。</para>
/// <para><see cref="MissingArchives"/> / <see cref="ArchiveDirectory"/> 只在找到主程序之后才有意义：
/// 前者是主程序旁边缺的 .rpf 归档，后者是「整套归档被解到了别处」的那层目录。两者都空表示
/// 结构上没发现问题（或者这里压根不是这套游戏的目录 —— 没有证据就不下结论）。</para>
/// </summary>
internal readonly record struct GameDirectoryProbe(
    GameDirectoryState State,
    string Directory,
    string Executable,
    string NestedDirectory,
    IReadOnlyList<string> MissingArchives,
    string ArchiveDirectory)
{
    /// <summary>找到了主程序（本层或唯一子目录里）。</summary>
    internal bool HasExecutable => Executable.Length > 0;

    /// <summary>目录结构有问题（归档缺 / 归档在别处）时需要额外说一句。</summary>
    internal bool HasStructureWarning => MissingArchives.Count > 0 || ArchiveDirectory.Length > 0;
}

/// <summary>
/// 选完游戏文件夹后先判一次：主程序在不在、在的子目录是不是得多点一层、归档齐不齐。
///
/// 以前的顺序是「先落盘，点了启动才知道目录选错」：目录里没有 <c>game_scarlett_master.exe</c>
/// 时，用户看到的要么是启动前预检里一句「游戏目录里找不到游戏程序」，要么更糟 ——
/// 端口拉起后在自己的目录里找不到游戏、异常退出（代码 1），根本猜不到是目录选错了层。
///
/// 主界面「选择游戏目录」和 设置 → 游戏目录 共用这一份判定，两处不会各写一套规则。
/// 只读：不建目录、不改设置，调用方自己决定落不落盘。
/// </summary>
internal static class LauncherGameDirProbe
{
    /// <summary>子目录探测的层数上限：只是替用户少点一层，不值得为一个选错的目录扫全盘。</summary>
    private const int MaxProbeDepth = 2;

    /// <summary>子目录探测的目录数上限，和 <see cref="LauncherGameAssets"/> 的探测预算一致。</summary>
    private const int MaxProbeDirs = 256;

    /// <summary>子目录探测要跳过的目录名（系统目录、包管理目录、回收站）。</summary>
    private static readonly string[] ProbeNoise =
    [
        "$recycle.bin", "system volume information", "windows", "program files", "program files (x86)",
        "programdata", "appdata", "node_modules", ".git",
    ];

    /// <summary>
    /// 检查一个用户选中的目录。
    /// <para>
    /// 主程序只认 <see cref="LauncherGameAssets.ScarlettExecutable"/>（以及
    /// <paramref name="expectedExecutable"/> 指定的那个名字）：必须和启动前预检用的
    /// <c>LauncherRuntime.GameExePath</c> 同口径，否则会出现「检测说找到了、
    /// 点启动却说找不到游戏程序」这种自相矛盾。目录里只有 setup.exe / launcher.exe
    /// 这类别的可执行文件不算找到。
    /// </para>
    /// </summary>
    /// <param name="directory">用户选的目录（允许带首尾空白）。</param>
    /// <param name="expectedExecutable">要认的主程序文件名；空串时认 <see cref="LauncherGameAssets.ScarlettExecutable"/>。</param>
    internal static GameDirectoryProbe Inspect(string? directory, string expectedExecutable = "")
    {
        string cleaned = (directory ?? string.Empty).Trim();
        if (cleaned.Length == 0)
            return Bare(GameDirectoryState.Unset, string.Empty);

        if (!Path.IsPathFullyQualified(cleaned) || !Directory.Exists(cleaned))
            return Bare(GameDirectoryState.Missing, cleaned);

        string primary = string.IsNullOrWhiteSpace(expectedExecutable)
            ? LauncherGameAssets.ScarlettExecutable
            : expectedExecutable.Trim();

        // 1) 主程序就在这一层：正常情况。
        string exe = FindExecutable(cleaned, primary);
        if (exe.Length > 0)
            return WithStructure(GameDirectoryState.Ready, cleaned, exe, string.Empty);

        // 2) 这一层没有，但唯一的子目录里有：解压时多套了一层，替用户点进去。
        //    有两份以上时不能猜，单独说一句「请直接选到那一层」。
        var (nested, nestedCount) = FindNestedExecutableDirectories(cleaned, primary);
        if (nestedCount > 1)
            return Bare(GameDirectoryState.Ambiguous, cleaned);
        if (nested.Length > 0)
            return WithStructure(GameDirectoryState.Nested, cleaned, FindExecutable(nested, primary), nested);

        // 3) 哪儿都没有：这次不落盘，界面说清楚要检查什么。
        return Bare(GameDirectoryState.ExeMissing, cleaned);
    }

    /// <summary>目录里有没有主程序；本层找到时返回完整路径，否则空串。</summary>
    private static string FindExecutable(string directory, string primary)
    {
        try
        {
            string full = Path.Combine(directory, primary);
            if (File.Exists(full))
                return full;

            // settings.GameExe 被改成别的名字时，启动前预检仍然会回落到主程序名去找，
            // 所以这里也认一次，两边不会各说各话。
            if (!string.Equals(primary, LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase))
            {
                full = Path.Combine(directory, LauncherGameAssets.ScarlettExecutable);
                if (File.Exists(full))
                    return full;
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 非法字符 / 超长路径：当作这个目录里没有，交给调用方的提示。
        }
        return string.Empty;
    }

    /// <summary>
    /// 在 <paramref name="root"/> 下面两层以内找含主程序的子目录，返回第一个与总数（最多数到 2）。
    /// 数到 2 就够判断「有多份」了，不必为一个选错的目录扫全盘。
    /// </summary>
    private static (string Directory, int Count) FindNestedExecutableDirectories(string root, string primary)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        int count = 0;
        string candidate = string.Empty;

        while (queue.Count > 0 && visited < MaxProbeDirs && count < 2)
        {
            var (dir, depth) = queue.Dequeue();
            visited += 1;

            if (depth > 0 && FindExecutable(dir, primary).Length > 0)
            {
                if (candidate.Length == 0)
                    candidate = dir;
                count += 1;
                if (count >= 2)
                    break;
            }

            if (depth >= MaxProbeDepth)
                continue;

            List<string> children;
            try
            {
                children = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string child in children)
            {
                if (ProbeNoise.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                    continue;
                try
                {
                    if (new DirectoryInfo(child).Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                queue.Enqueue((child, depth + 1));
            }
        }

        return (candidate, count);
    }

    /// <summary>找到了主程序：顺带把归档结构判一遍（只影响提示，不拦截）。</summary>
    private static GameDirectoryProbe WithStructure(GameDirectoryState state, string directory, string executable,
        string nested)
    {
        if (executable.Length == 0)
            return Bare(state, directory) with { NestedDirectory = nested };

        LauncherGameAssets.ArchiveCheck check = LauncherGameAssets.Inspect(executable);
        return check.Ok
            ? new GameDirectoryProbe(state, directory, executable, nested, [], string.Empty)
            : new GameDirectoryProbe(state, directory, executable, nested, check.Missing, check.ArchiveDir);
    }

    private static GameDirectoryProbe Bare(GameDirectoryState state, string directory) =>
        new(state, directory, string.Empty, string.Empty, [], string.Empty);
}
