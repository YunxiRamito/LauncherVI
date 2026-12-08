using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 标题自带的崩溃转储。零售版标题（Breakpad）在撑不住之前会自己写一份 minidump 加一份
/// crashcontext，落在端口给标题开的虚拟盘上——本机是
/// <c>%DARNER_HOME%\data\&lt;titleId&gt;\temp\*.dmp</c>。这份转储是唯一能说明「标题自己死在
/// 哪一步」的东西，可它待在端口的临时目录里：下次启动可能被清掉，用户也根本不知道它在。
/// 游戏异常退出后，这里把它抄进 <c>logs\crashes\&lt;时间&gt;\</c>，并把路径写进退出对话框。
/// </summary>
internal static class LauncherTitleDumps
{
    /// <summary>收好的转储：几个文件、多大、放在哪。</summary>
    internal readonly record struct Collected(int Count, long Bytes, string Folder)
    {
        internal string Report =>
            $"游戏自己也写了崩溃转储：{Count} 个文件（{Megabytes(Bytes):0.0} MB），已存到 {Folder}";
    }

    /// <summary>标题的临时目录里，与崩溃有关的两种文件。</summary>
    private static bool IsDump(string name) =>
        name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".crash.log", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 在 <paramref name="dataDir"/> 下每个标题的 <c>temp</c> 目录里，找本次运行之后写过的转储。
    /// 支持旧布局 data\&lt;titleId&gt;\temp 和 LARP_DATA_DIR 下的 &lt;titleId&gt;\temp，启动器只读不建。
    /// </summary>
    internal static List<FileInfo> Find(DateTime sinceUtc, string dataDir)
    {
        var found = new List<FileInfo>();
        foreach (string root in new[] { Path.Combine(dataDir, "data"), dataDir })
            FindInRoot(sinceUtc, root, found);
        found.Sort((left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
        return found;
    }

    private static void FindInRoot(DateTime sinceUtc, string root, List<FileInfo> found)
    {
        try
        {
            if (!Directory.Exists(root))
                return;
            foreach (string title in Directory.EnumerateDirectories(root))
            {
                string titleId = Path.GetFileName(title);
                if (titleId.Length != 8 || !titleId.All(Uri.IsHexDigit))
                    continue;
                string temp = Path.Combine(title, "temp");
                if (!Directory.Exists(temp))
                    continue;
                foreach (string path in Directory.EnumerateFiles(temp))
                {
                    var info = new FileInfo(path);
                    if (info.LastWriteTimeUtc < sinceUtc || !IsDump(info.Name))
                        continue;
                    found.Add(info);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 端口还在收尾、目录被占住都算正常，退出提示不该因此失败。
        }
    }

    /// <summary>
    /// 把本次运行的转储抄进 <paramref name="logDir"/>\crashes\&lt;时间&gt;\；没有就返回 null。
    /// 只保留最近 <see cref="KeepFolders"/> 份，免得几十 MB 的转储越攒越多。
    /// </summary>
    internal static Collected? Collect(DateTime sinceUtc, string dataDir, string logDir)
    {
        List<FileInfo> found = Find(sinceUtc, dataDir);
        if (found.Count == 0)
            return null;

        string folder = Path.Combine(logDir, "crashes", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        long bytes = 0;
        int copied = 0;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (FileInfo source in found)
            {
                // 同名文件（比如两次都叫 upload_file_minidump）按标题目录区分开。
                string owner = Path.GetFileName(Path.GetDirectoryName(source.DirectoryName) ?? string.Empty);
                string name = owner.Length > 0 ? $"{owner}-{source.Name}" : source.Name;
                string destination = Path.Combine(folder, name);
                // Both layouts can contain the same title and dump name. Keep both pieces
                // of evidence, including when two collections share a timestamp folder.
                for (int suffix = 1; File.Exists(destination); suffix += 1)
                    destination = Path.Combine(folder, $"{owner}-{suffix}-{source.Name}");
                File.Copy(source.FullName, destination, overwrite: false);
                bytes += source.Length;
                copied += 1;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 抄不动就算了：下面按已经抄成功的部分报，别把退出提示变成新的错误。
        }

        if (copied == 0)
            return null;
        Prune(logDir);
        return new Collected(copied, bytes, folder);
    }

    /// <summary>只留最近几份转储；老的整目录删掉。</summary>
    private const int KeepFolders = 5;

    private static void Prune(string logDir)
    {
        try
        {
            string crashes = Path.Combine(logDir, "crashes");
            if (!Directory.Exists(crashes))
                return;
            var folders = new DirectoryInfo(crashes).GetDirectories();
            Array.Sort(folders, (left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
            for (int index = KeepFolders; index < folders.Length; index += 1)
                folders[index].Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响这次的结果。
        }
    }

    private static double Megabytes(long bytes) => bytes / (1024d * 1024d);
}
