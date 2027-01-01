using System.Globalization;
using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>日志会话快照。EndOffset 是同一次读取中已处理的字节终点，追读从这里开始。</summary>
internal sealed record LauncherLogSession(DateTime At, string Path, IReadOnlyList<string> Lines, bool Truncated, long EndOffset);

/// <summary>「上次会话 + 本次会话」，日志面板的唯一数据源。</summary>
internal sealed record LauncherLogSessions(LauncherLogSession Previous, LauncherLogSession Current);

/// <summary>日志级别。只有三级：面板的过滤勾选就是按这个分。</summary>
internal enum LauncherLogLevel
{
    Info = 0,
    Warn = 1,
    Error = 2,
}

/// <summary>
/// 启动器自己的运行日志：写盘策略（会话滚动 / 按日期清理）与限量读取。
/// <para>
/// 磁盘上就两个文件：
/// <list type="bullet">
/// <item><c>logs/launcher.log</c> —— 本次启动会话，单文件上限 2 MB。</item>
/// <item><c>logs/launcherlog_old.txt</c> —— 历史，按会话分段追加，每段开头是
/// <c>===== session yyyy-MM-dd HH:mm:ss =====</c>。这个分段头同时是「按日期清理」和
/// 「只取最后一段」两件事的唯一依据，所以格式写进文件后不要随便改。</item>
/// </list>
/// 为什么分段：日志面板只显示「上次 + 这次」，分段让读取端从文件尾部倒着扫，
/// 扫到上一个分段头就停 —— 不必把几 MB 历史读进内存。
/// </para>
/// </summary>
internal static class LauncherLog
{
    /// <summary>单次会话的文件上限。写超了就把这一段折进历史，launcher.log 从空文件继续。</summary>
    private const long MaxSessionBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 历史保留天数（含今天）。按分段头里的日期判断，不看文件时间戳：
    /// 文件时间戳会被复制、解压、同步工具改掉，分段头里的时间是写日志那一刻的真实时间。
    /// </summary>
    private const int KeepDays = 7;

    /// <summary>历史文件大小上限。7 天里开几十次启动器也能攒出很大一坨，日期之外还得有条硬线。</summary>
    private const long MaxHistoryBytes = 4 * 1024 * 1024;

    /// <summary>历史分段条数上限（同样只是兜底，正常使用远达不到）。</summary>
    private const int MaxHistorySegments = 80;

    /// <summary>连续写失败多少次后彻底放弃写日志。</summary>
    private const int MaxConsecutiveFailures = 5;

    /// <summary>分段头前缀 / 后缀 / 时间格式：写入端与读取端共用，改一处两边一起变。</summary>
    private const string SegmentHeader = "===== session ";
    private const string SegmentHeaderSuffix = " =====";
    private const string SegmentTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static bool _unavailable;
    private static bool _prepared;
    private static int _failures;
    private static bool _selfCheckFailed;
    private static string _lastFailure = string.Empty;
    private static LogWriter? _writer;
    private static Timer? _gameFlushTimer;
    private static bool _gameOutputPending;

    /// <summary>本次会话开始的时间；滚动时写进历史分段头，也给面板标「本次会话」。</summary>
    internal static DateTime SessionStartedAt { get; private set; } = DateTime.Now;

    /// <summary>
    /// 日志写不进去了吗（主动自检失败，或连续失败到彻底放弃）。
    /// <para>
    /// 这是 issue #43 里「日志完全没有新内容」那一半的补救：盘写不进去时，日志本身
    /// 没有任何地方能说出来，只能由界面主动问一句再提示用户。所以状态位留在这里，
    /// 让启动流程与主界面都能读到。
    /// </para>
    /// </summary>
    internal static bool WriteBroken => _unavailable || _selfCheckFailed;

    /// <summary>最近一次写失败的原因（给界面/日志面板显示用）；没失败过是空串。</summary>
    internal static string LastWriteFailure => _lastFailure;

    /// <summary>这次写失败的具体路径（写不进去的那个文件），供提示里说清"哪一份写不了"。</summary>
    internal static string LogFilePath => LauncherPaths.LogFile;

    /// <summary>
    /// 写一行日志。级别默认 <see cref="LauncherLogLevel.Info"/>；要标警告/错误用
    /// <see cref="Warn"/> / <see cref="Error"/>，不要在正文里自己写「警告 —— 」，格式由这里统一。
    /// </summary>
    internal static void Write(string area, string message) => TryWrite(area, message);

    internal static void Warn(string area, string message) => TryWrite(area, message, LauncherLogLevel.Warn);

    internal static void Error(string area, string message) => TryWrite(area, message, LauncherLogLevel.Error);

    /// <summary>级别在行里的固定写法：等宽 5 字符，面板用等宽字体时能对齐。</summary>
    internal static string LevelTag(LauncherLogLevel level) => level switch
    {
        LauncherLogLevel.Warn => "WARN ",
        LauncherLogLevel.Error => "ERROR",
        _ => "INFO ",
    };

    /// <summary>
    /// 从一行日志里读级别。<c>yyyy-MM-dd HH:mm:ss.fff [LEVEL] [area] message</c>；
    /// 没有级别标记的旧行（以及端口输出）按 Info 处理。
    /// </summary>
    internal static bool TryParseLevel(string line, out LauncherLogLevel level)
    {
        level = LauncherLogLevel.Info;
        // 时间戳固定 23 字符（yyyy-MM-dd HH:mm:ss.fff），紧跟一个空格后是级别标记。
        int open = line.Length > 24 ? line.IndexOf('[', 24) : -1;
        if (open < 0)
            return false;
        int close = line.IndexOf(']', open + 1);
        if (close < 0)
            return false;
        ReadOnlySpan<char> tag = line.AsSpan(open + 1, close - open - 1).Trim();
        if (tag.Equals("WARN", StringComparison.OrdinalIgnoreCase))
        {
            level = LauncherLogLevel.Warn;
            return true;
        }
        if (tag.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
        {
            level = LauncherLogLevel.Error;
            return true;
        }
        return tag.Equals("INFO", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 写一行日志并**告诉调用方成不成**。失败一定不会抛（日志绝不拖垮启动器），
    /// 但会记在 <see cref="WriteBroken"/> / <see cref="LastWriteFailure"/> 上。
    /// </summary>
    internal static bool TryWrite(string area, string message, LauncherLogLevel level = LauncherLogLevel.Info)
        => WriteCore(area, message, level, gameOutput: false);

    // Only raw game stdout/stderr can wait for a batch. No unbounded queue:
    // StreamWriter drains its fixed-size buffer as it fills, even under sustained load.
    internal static void WriteGameOutput(string area, string line)
        => WriteCore(area, line, LauncherLogLevel.Info, gameOutput: true);

    private static bool WriteCore(string area, string message, LauncherLogLevel level, bool gameOutput)
    {
        if (_unavailable)
            return false;
        lock (Gate)
        {
            try
            {
                EnsurePrepared();
                string dataDir = LauncherPaths.DataDir;
                var writer = _writer;
                // 长跑会话（一次预编译能刷几十万行端口输出）中途也要封顶：用内存字节计数避免每行 stat。
                if (writer is null || !string.Equals(writer.DataDir, dataDir, StringComparison.OrdinalIgnoreCase))
                    writer = OpenWriterLocked(LauncherPaths.LogFile, dataDir);
                if (writer.EndOffset > MaxSessionBytes)
                {
                    CloseWriterLocked();
                    RollCurrentToHistory(SessionStartedAt);
                    writer = OpenWriterLocked(writer.Path, dataDir);
                }
                Span<char> prefix = stackalloc char[128];
                var now = DateTime.Now;
                int prefixBytes;
                if (prefix.TryWrite($"{now:yyyy-MM-dd HH:mm:ss.fff} [{LevelTag(level)}] [{area}] ", out int length))
                {
                    writer.Output.Write(prefix[..length]);
                    prefixBytes = Utf8.GetByteCount(prefix[..length]);
                }
                else
                {
                    string header = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{LevelTag(level)}] [{area}] ";
                    writer.Output.Write(header);
                    prefixBytes = Utf8.GetByteCount(header);
                }
                writer.Output.WriteLine(message);
                Volatile.Write(ref writer.EndOffset,
                    writer.EndOffset + prefixBytes + Utf8.GetByteCount(message.AsSpan()) + Environment.NewLine.Length);
                if (!gameOutput || message.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("fatal", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("panic", StringComparison.OrdinalIgnoreCase))
                {
                    FlushWriterLocked();
                }
                else if (!_gameOutputPending)
                {
                    // Schedule from the first line, never postpone the deadline on each new line.
                    if (_gameFlushTimer is null)
                    {
                        _gameFlushTimer = new Timer(static _ => FlushGameOutput());
                        AppDomain.CurrentDomain.ProcessExit += static (_, _) => FlushGameOutput();
                    }
                    _gameOutputPending = true;
                    _gameFlushTimer.Change(100, Timeout.Infinite);
                }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                RecordFailureLocked(error);
                return false;
            }
        }
    }

    internal static void FlushGameOutput()
    {
        lock (Gate)
        {
            if (!_gameOutputPending) return;
            try
            {
                FlushWriterLocked();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                RecordFailureLocked(error);
            }
        }
    }

    private static void FlushWriterLocked()
    {
        // Buffering a line is not yet proof that the storage is writable.
        _writer!.Output.Flush();
        _gameOutputPending = false;
        _failures = 0;
        _selfCheckFailed = false;
    }

    private static void RecordFailureLocked(Exception error)
    {
        CloseWriterLocked();
        _lastFailure = $"{error.GetType().Name}: {error.Message}";
        if (++_failures >= MaxConsecutiveFailures)
            _unavailable = true;
    }

    /// <summary>
    /// 主动自检：真写一行进日志文件，成功就把一行「自检通过」留在日志里。
    /// 启动时调用一次，失败（权限 / 安装位置 / 盘写不了）就会被界面看见并提示。
    /// </summary>
    internal static bool VerifyWritable(string note)
    {
        bool ok = TryWrite("log", $"日志写入自检：{note}");
        _selfCheckFailed = !ok;
        return ok;
    }

    internal static void Write(string area, Exception error) => Write(area, error.ToString());

    /// <summary>会话开场：把上一次的 launcher.log 滚进历史、清掉过期历史。重复调用是空操作。</summary>
    internal static void BeginSession()
    {
        lock (Gate)
        {
            try
            {
                EnsurePrepared();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 滚动失败不影响写日志：最坏情况是旧内容继续留在 launcher.log 里。
            }
        }
    }

    /// <summary>
    /// 日志面板的数据源：历史文件里的最后一段（上次会话）+ 本次会话，各自只取尾部
    /// <paramref name="maxLinesPerSession"/> 行、最多 <paramref name="maxBytesPerSession"/> 字节。
    /// 两个上限都必须给：行数决定 UI 树的规模，字节数挡住「一行几十 KB」的端口输出。
    /// </summary>
    internal static LauncherLogSessions ReadSessions(int maxLinesPerSession, int maxBytesPerSession)
    {
        FlushGameOutput();
        var previous = ReadSession(LauncherPaths.LogHistoryFile, null, lastSegmentOnly: true,
            maxLinesPerSession, maxBytesPerSession);
        var current = ReadSession(LauncherPaths.LogFile, SessionStartedAt, lastSegmentOnly: false,
            maxLinesPerSession, maxBytesPerSession);
        return new LauncherLogSessions(previous, current);
    }

    /// <summary>清屏只移动观察位置；若末尾正在写入一行，追读时跳过其余部分。</summary>
    internal static Task<(long Offset, bool Skipping)> CaptureClearCursorAsync(CancellationToken cancellationToken = default)
    {
        string path = LauncherPaths.LogFile;
        var writer = Volatile.Read(ref _writer);
        if (writer is not null && string.Equals(writer.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            long offset = Volatile.Read(ref writer.EndOffset);
            if (offset > writer.StartOffset)
            {
                // 边界包含尚未刷盘的游戏输出。后台刷盘期间的新行仍在这个边界之后。
                return Task.Run(() =>
                {
                    FlushGameOutput();
                    return (offset, false);
                }, cancellationToken);
            }
        }

        return Task.Run(() =>
        {
            try
            {
                using var stream = OpenRead(path);
                long length = stream.Length;
                // 点击时还没有本次写入，后台探测前打开的写入器追加的内容都要保留。
                var active = Volatile.Read(ref _writer);
                if (active is not null && string.Equals(active.Path, path, StringComparison.OrdinalIgnoreCase))
                    length = Math.Min(length, active.StartOffset);
                if (length == 0) return (0L, false);
                stream.Seek(length - 1, SeekOrigin.Begin);
                return (length, stream.ReadByte() != '\n');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return (0L, false);
            }
        }, cancellationToken);
    }

    /// <summary>用同一句柄量长度和取数据。返回 null 表示文件已滚动，需要重新载入会话。</summary>
    internal static (int Consumed, bool Skipping, IReadOnlyList<string> Lines)? ReadLiveChunk(
        long offset, int maxBytes, bool skipping)
    {
        using var stream = OpenRead(LauncherPaths.LogFile);
        long remaining = stream.Length - offset;
        if (remaining < 0) return null;
        if (remaining == 0) return (0, skipping, Array.Empty<string>());
        var buffer = new byte[(int)Math.Min(remaining, maxBytes)];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return ReadLiveChunk(buffer, maxBytes, skipping);
    }

    /// <summary>
    /// 实时追读按原始字节推进。半行留到下次重读，避免切开 UTF-8 字符；若整个窗口都没有换行，
    /// 这一行已超限，持续跳过到下一个 LF，不能把残片当成新日志显示。
    /// </summary>
    internal static (int Consumed, bool Skipping, IReadOnlyList<string> Lines) ReadLiveChunk(
        ReadOnlySpan<byte> bytes, int maxBytes, bool skipping)
    {
        int consumed = 0;
        var lines = new List<string>();
        while (true)
        {
            int length = bytes[consumed..].IndexOf((byte)'\n');
            if (length < 0) break;
            if (!skipping)
            {
                var line = bytes.Slice(consumed, length).TrimEnd((byte)'\r');
                if (!line.IsEmpty) lines.Add(Utf8.GetString(line));
            }
            consumed += length + 1;
            skipping = false;
        }
        if (consumed == 0 && (skipping || bytes.Length == maxBytes))
            return (bytes.Length, true, lines);
        return (consumed, false, lines);
    }

    private static LauncherLogSession ReadSession(string path, DateTime? knownAt, bool lastSegmentOnly,
        int maxLines, int maxBytes)
    {
        var (text, windowTruncated, endOffset) = ReadTailText(path, maxBytes, live: !lastSegmentOnly);

        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length > 0)
                lines.Add(line);
        }

        DateTime? at = knownAt;
        bool truncated = windowTruncated;
        if (lastSegmentOnly)
        {
            int header = -1;
            for (int index = lines.Count - 1; index >= 0; index--)
            {
                if (!TryParseSegmentHeader(lines[index], out DateTime found))
                    continue;
                header = index;
                at = found;
                break;
            }

            if (header >= 0)
            {
                // 分段头之前是更早的会话 —— 面板不显示历史，直接丢掉。
                lines.RemoveRange(0, header + 1);
                // 头在窗口里就说明本段是从头读起的，能不能读完只看行数上限。
                truncated = false;
            }
            else
            {
                // 窗口里连一个分段头都没有：要么整份文件就是一段（旧格式），
                // 要么这一段的开头被字节上限截掉了。
                truncated = windowTruncated;
            }
        }

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(0, lines.Count - maxLines);
            truncated = true;
        }

        return new LauncherLogSession(at ?? DateTime.Now, path, lines, truncated, endOffset);
    }

    /// <summary>只读文件尾部的一段 UTF-8 文本；正在写入的最后一行留给追读。</summary>
    private static (string Text, bool Truncated, long EndOffset) ReadTailText(string path, int maxBytes, bool live)
    {
        try
        {
            if (!File.Exists(path) || maxBytes <= 0)
                return (string.Empty, false, 0);

            using var stream = OpenRead(path);
            long length = stream.Length;
            if (length == 0)
                return (string.Empty, false, 0);

            int take = (int)Math.Min(length, maxBytes);
            bool truncated = take < length;
            // 窗口恰好落在行首时，前一个字节是 LF，首行要保留。
            stream.Seek(length - take - (truncated ? 1 : 0), SeekOrigin.Begin);
            bool splitFirstLine = truncated && stream.ReadByte() != '\n';

            var buffer = new byte[take];
            int read = 0;
            while (read < take)
            {
                int chunk = stream.Read(buffer, read, take - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }

            if (live)
                read = buffer.AsSpan(0, read).LastIndexOf((byte)'\n') + 1;
            int start = 0;
            if (splitFirstLine)
            {
                // 先去掉跨界的行再解码，避免读入半个 UTF-8 字符。
                int newline = buffer.AsSpan(0, read).IndexOf((byte)'\n');
                start = newline >= 0 ? newline + 1 : read;
            }
            return (Utf8.GetString(buffer, start, read - start), truncated, length - take + read);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (string.Empty, false, 0);
        }
    }

    private static void EnsurePrepared()
    {
        if (_prepared)
            return;
        // 先立标志再干活：下面任何一步失败都不该让每一次写日志都重跑一遍滚动
        // （那样会把同一份内容反复追加进历史）。
        _prepared = true;
        SessionStartedAt = DateTime.Now;
        CloseWriterLocked();
        Directory.CreateDirectory(LauncherPaths.LogDir);
        RollCurrentToHistory(null);
        PruneHistory();
        DeleteStaleLegacyBackups();
    }

    // 清屏在点击时就要取得完整行的边界，不能在 UI 线程等待正在写盘的 Gate。
    // 路径和计数属于同一个写入器；滚动或换目录后，旧读者仍只看到旧写入器的计数。
    private sealed class LogWriter(string path, string dataDir, FileStream stream, long start)
    {
        internal string Path { get; } = path;
        internal string DataDir { get; } = dataDir;
        internal StreamWriter Output { get; } = new(stream, Utf8, 4096, leaveOpen: false);
        internal long StartOffset { get; } = start;
        internal long EndOffset = start;
    }

    private static LogWriter OpenWriterLocked(string logPath, string dataDir)
    {
        CloseWriterLocked();
        string? dir = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        try
        {
            var writer = new LogWriter(logPath, dataDir, stream, stream.Length);
            Volatile.Write(ref _writer, writer);
            return writer;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void CloseWriterLocked()
    {
        var writer = _writer;
        Volatile.Write(ref _writer, null);
        _gameOutputPending = false;
        if (writer is null)
            return;
        try { writer.Output.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    /// <summary>
    /// 把当前会话文件整体追加成历史里的一个新分段，然后删掉它。
    /// 先追加再删除：中途崩溃最多让历史里多一段重复内容，绝不会丢日志。
    /// </summary>
    private static void RollCurrentToHistory(DateTime? label)
    {
        string current = LauncherPaths.LogFile;
        if (!File.Exists(current))
            return;

        var info = new FileInfo(current);
        if (info.Length == 0)
        {
            File.Delete(current);
            return;
        }

        // 启动时 caller 不知道上一次会话是什么时候开始的，用文件第一行的时间戳；
        // 读不出来（文件被写坏 / 只有一行半截）才退到文件时间。
        DateTime segmentAt = label ?? ReadFirstTimestamp(current) ?? info.LastWriteTime;

        bool endsWithNewline;
        using (var probe = OpenRead(current))
        {
            probe.Seek(-1, SeekOrigin.End);
            endsWithNewline = probe.ReadByte() == '\n';
        }

        using (var history = new FileStream(LauncherPaths.LogHistoryFile, FileMode.Append,
                   FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
        {
            byte[] header = Utf8.GetBytes(SegmentHeader +
                                           segmentAt.ToString(SegmentTimeFormat, CultureInfo.InvariantCulture) +
                                           SegmentHeaderSuffix + Environment.NewLine);
            history.Write(header, 0, header.Length);
            using (var source = OpenRead(current))
                source.CopyTo(history, 64 * 1024);
            // 上一次进程被强杀时文件末尾没有换行，补一个，
            // 否则下一段的头会和上一段的最后一行粘在同一行里，读取端就切不开了。
            if (!endsWithNewline)
                history.WriteByte((byte)'\n');
        }

        File.Delete(current);
    }

    /// <summary>按日期清理历史：只保留最近 <see cref="KeepDays"/> 天（含今天）的分段。</summary>
    private static void PruneHistory()
    {
        string path = LauncherPaths.LogHistoryFile;
        if (!File.Exists(path))
            return;

        var segments = ReadSegments(path);
        if (segments.Count == 0)
        {
            // 只剩空文件（或读不出内容）：删掉，免得每年留一个空壳。
            try
            {
                if (new FileInfo(path).Length == 0)
                    File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            return;
        }

        DateTime cutoff = DateTime.Today.AddDays(-(KeepDays - 1));
        var kept = segments.Where(segment => segment.At >= cutoff).ToList();

        // 日期之外还有两条硬上限，防止「一天开几十次」把文件撑到几十 MB。
        while (kept.Count > MaxHistorySegments)
            kept.RemoveAt(0);
        while (kept.Count > 1 && kept.Sum(segment => segment.Bytes) > MaxHistoryBytes)
            kept.RemoveAt(0);

        if (kept.Count == segments.Count)
            return;

        WriteSegmentsAtomic(path, kept);
    }

    /// <summary>
    /// 旧方案（按大小轮转）留下的 launcher.log.1 / .2 … 不在「上次 + 本次」模型里，
    /// 留着只会让 7 天策略失效；最近的一份不动，方便回退到旧版本时还能看。
    /// </summary>
    private static void DeleteStaleLegacyBackups()
    {
        DateTime cutoff = DateTime.Today.AddDays(-(KeepDays - 1));
        try
        {
            foreach (string file in Directory.EnumerateFiles(LauncherPaths.LogDir, "launcher.log.*"))
            {
                if (new FileInfo(file).LastWriteTime < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class HistorySegment
    {
        internal HistorySegment(DateTime at) => At = at;

        internal DateTime At { get; }
        internal List<string> Lines { get; } = [];
        /// <summary>估算字节数（行字符数 × 2），只用来判断要不要按大小丢最老的段。</summary>
        internal long Bytes { get; set; }
    }

    private static List<HistorySegment> ReadSegments(string path)
    {
        var segments = new List<HistorySegment>();
        DateTime fallback;
        try
        {
            fallback = new FileInfo(path).LastWriteTime;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            fallback = DateTime.Now;
        }

        HistorySegment? current = null;
        try
        {
            using var stream = OpenRead(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (TryParseSegmentHeader(line, out DateTime at))
                {
                    current = new HistorySegment(at);
                    segments.Add(current);
                    continue;
                }

                if (current is null)
                {
                    // 旧格式（整份文件就是一段，没有分段头）：整份当一段处理，
                    // 用文件时间标注，这样它也会被 7 天策略正常处理掉。
                    current = new HistorySegment(fallback);
                    segments.Add(current);
                }

                current.Lines.Add(line);
                current.Bytes += line.Length * 2L + 2;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return segments;
        }

        // 只有分段头、没有内容的段没有价值。
        segments.RemoveAll(segment => segment.Lines.Count == 0);
        return segments;
    }

    private static bool TryParseSegmentHeader(string line, out DateTime at)
    {
        at = default;
        if (!line.StartsWith(SegmentHeader, StringComparison.Ordinal))
            return false;

        string body = line[SegmentHeader.Length..];
        if (body.EndsWith(SegmentHeaderSuffix, StringComparison.Ordinal))
            body = body[..^SegmentHeaderSuffix.Length];

        return DateTime.TryParseExact(body.Trim(), SegmentTimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out at);
    }

    private static void WriteSegmentsAtomic(string path, List<HistorySegment> segments)
    {
        string directory = Path.GetDirectoryName(path) ?? LauncherPaths.LogDir;
        string temporary = Path.Combine(directory, Path.GetFileName(path) + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var segment in segments)
                {
                    byte[] header = Utf8.GetBytes(SegmentHeader +
                                                   segment.At.ToString(SegmentTimeFormat, CultureInfo.InvariantCulture) +
                                                   SegmentHeaderSuffix + Environment.NewLine);
                    stream.Write(header, 0, header.Length);
                    foreach (string line in segment.Lines)
                    {
                        byte[] bytes = Utf8.GetBytes(line + Environment.NewLine);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
            // 整份替换：读取端要么看到旧的、要么看到新的，不会看到被删一半的文件。
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败不是致命问题：下次启动再试，期间只是多留几天历史。
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>取会话文件第一行的时间戳，当作这段历史的标注时间。读不出来返回 null。</summary>
    private static DateTime? ReadFirstTimestamp(string path)
    {
        try
        {
            using var stream = OpenRead(path);
            var buffer = new byte[256];
            int read = stream.Read(buffer, 0, buffer.Length);
            string head = Encoding.UTF8.GetString(buffer, 0, read);
            int newline = head.IndexOf('\n');
            if (newline > 0)
                head = head[..newline];
            // 日志行是 "时间戳 [区域] 内容"：只取开头那 23 个字符（yyyy-MM-dd HH:mm:ss.fff），
            // 整行拿去解析必然失败（后面还有 [区域] 和正文）。
            string stamp = head.Trim();
            if (stamp.Length > 23)
                stamp = stamp[..23].TrimEnd();
            return DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime at) ? at : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>共享读：日志随时被别的线程追加，也可能正在被滚动（删/改名），所以连删除共享都要开。</summary>
    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.SequentialScan);
}
