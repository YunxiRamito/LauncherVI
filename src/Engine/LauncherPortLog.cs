using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 端口自己的运行日志（darner-play-*.log 一类）里通常已经写清了退出原因：哪个游戏文件的
/// 压缩块解不开、崩在镜像的哪个偏移。以前这些只留在日志文件里，界面上只剩一句
/// 「游戏异常退出（0xC0000005）」，用户只能看到通用错误码。这里把最要紧的几行摘出来，
/// 随退出对话框一起显示。
/// </summary>
internal static class LauncherPortLog
{
    /// <summary>端口日志里摘出来的证据：来源文件名，加上给人看的两三行结论。</summary>
    internal readonly record struct Evidence(string File, string Report);

    /// <summary>「a game file looks damaged: ... file="G:\\levels.rpf" offset=18304720912」。</summary>
    private static readonly Regex Damaged = new(
        @"a game file looks damaged:[^\r\n]*?file=""(?<file>[^""]+)"" offset=(?<offset>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>「dstorage: request failed: zlib ... path="G:\\levels.rpf" ...」。</summary>
    private static readonly Regex FailedRead = new(
        @"request failed:[^\r\n]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>「first-chance exception 0xc0000005 at darner-image-….dll+0x7b619c (read 0x0…)」。</summary>
    private static readonly Regex Fault = new(
        @"first-chance exception 0x(?<code>[0-9a-fA-F]+) at (?<module>[^\s+]+)\+0x(?<offset>[0-9a-fA-F]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 找本次启动最新写过的端口日志，摘出损坏文件与崩溃点；没有值得说的内容时返回 null。
    /// 只读日志尾部，几十 MB 的运行日志也不会拖慢退出提示。
    /// </summary>
    internal static Evidence? Scan(DateTime sinceUtc)
    {
        string dir = LauncherPaths.LogDir;
        FileInfo? newest = null;
        try
        {
            if (!Directory.Exists(dir))
                return null;
            foreach (string path in Directory.EnumerateFiles(dir, "*.log"))
            {
                var info = new FileInfo(path);
                if (IsLauncherLog(info.Name) || info.LastWriteTimeUtc < sinceUtc)
                    continue;
                if (newest is null || info.LastWriteTimeUtc > newest.LastWriteTimeUtc)
                    newest = info;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (newest is null)
            return null;
        string text = ReadTail(newest.FullName);
        string report = Describe(text);
        return report.Length == 0 ? null : new Evidence(newest.Name, report);
    }

    /// <summary>把端口日志正文里「文件损坏」「崩溃点」两类行翻成两句中文；纯函数，便于测试。</summary>
    internal static string Describe(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var lines = new List<string>(2);
        var damaged = Damaged.Match(text);
        if (damaged.Success)
        {
            string raw = damaged.Groups["file"].Value;
            string file = ShortName(raw);
            string offset = long.TryParse(damaged.Groups["offset"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out long at)
                ? at.ToString("N0", CultureInfo.InvariantCulture)
                : damaged.Groups["offset"].Value;
            int failed = CountFailedReads(text, raw);
            string tail = failed > 1 ? $"，{failed} 个压缩块解不开" : "，压缩块解不开";
            lines.Add($"游戏文件有损坏：{file}（偏移 {offset}{tail}）");
            lines.Add("建议校验游戏副本，或重新获取这个文件");
        }

        var fault = Fault.Match(text);
        if (fault.Success)
        {
            string module = ShortName(fault.Groups["module"].Value);
            lines.Add($"崩溃点：{module}+0x{fault.Groups["offset"].Value}");
        }

        return string.Join("\n", lines);
    }

    private static bool IsLauncherLog(string name) =>
        name.Equals("launcher.log", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("launcherlog_old.txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>只留文件名：日志里是虚拟盘路径「G:\\levels.rpf」，对话框里不需要盘符。</summary>
    private static string ShortName(string path)
    {
        string name = Path.GetFileName(path.Replace('\\', '/'));
        return name.Length > 0 ? name : path;
    }

    private static int CountFailedReads(string text, string path)
    {
        int count = 0;
        foreach (Match match in FailedRead.Matches(text))
        {
            if (match.Value.Contains(path, StringComparison.Ordinal))
                count += 1;
        }
        return count;
    }

    private static string ReadTail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, stream.Length - 512 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
