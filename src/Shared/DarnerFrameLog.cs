using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed partial class FallbackFpsCollector
{
    private volatile string? _playLogStem;
    internal DarnerFrameLog? Darner { get; private set; }

    // The child's log is named after its parent, not after the game's PID. Never
    // use a path supplied by stdout, or pick the newest file in a shared folder.
    [GeneratedRegex(@"[\\/](darner-play-[0-9]{8}-[0-9]{6}-[0-9]{1,10})\.log\s*$")]
    private static partial Regex PlayLogName();

    private void RememberDarnerLog(string line)
    {
        var match = PlayLogName().Match(line);
        if (match.Success) _playLogStem = match.Groups[1].Value;
    }

    internal void BindDarnerNative(int wrapperPid, string portDir)
    {
        Darner = new(this, wrapperPid, portDir);
        // The coordinator keeps the activity gate closed during handoff.
        Interlocked.Exchange(ref _firstFrameTick, -1);
    }

    internal string? DarnerStem => _playLogStem;

    internal void BreakDarnerInterval()
    {
        lock (_gate) _lastRecordedTick = 0;
    }

    internal void ObserveDarnerRate(string rate, string? timing, double fps, long tick, bool continuous)
    {
        ObserveGraphicsHints(rate); // draws/frame also gates ETW and automatic in-world activation.
        Interlocked.CompareExchange(ref _firstFrameTick, Environment.TickCount64, -1);
        if (!continuous || _isRecordingActive?.Invoke() != true || !IsConfirmedInWorld)
        {
            BreakDarnerInterval();
            return;
        }

        if (timing != null) ObserveInWorldMetrics(timing);
        RecordFps(tick, fps);
    }
}

// Darner's native process has no stdout pipe. Its session::figures report
// contains original draws and FPS every five seconds, even with frame generation.
internal sealed partial class DarnerFrameLog(FallbackFpsCollector target, int wrapperPid, string portDir) : IDisposable
{
    private const int Limit = 64 * 1024;
    private FileStream? _stream;
    private byte[]? _buffer;
    private int _pending;
    private DateTimeOffset _last;
    private long _clockOffset;
    private (int Pid, long Epoch) _foreground;
    private string? _timing;
    private bool _closed;
    internal bool Generated { get; private set; }

    // A partial ETW trace (e.g. DXGI session lost) should not hide a complete native sample.
    internal static bool PreferNative(BenchmarkFrameStats? etw, BenchmarkFrameStats? native) =>
        etw is { Segments.DurationSec: null or < 30 } && native is { Segments.DurationSec: >= 30 };

    internal void Poll(string? home, DateTimeOffset started, DateTimeOffset now,
        bool active, (int Pid, long Epoch) foreground, CancellationToken token)
    {
        if (_closed || token.IsCancellationRequested) return;
        bool continuous = active && foreground.Pid > 0 && foreground == _foreground;
        _foreground = active ? foreground : default;
        if (!continuous) target.BreakDarnerInterval();
        try
        {
            if (_stream == null)
            {
                if (target.DarnerStem is not { } stem ||
                    !stem.EndsWith("-" + wrapperPid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                    return;
                string file = stem + "-native.log";
                _stream = Open(home, file, started) ?? Open(portDir, file, started)
                    ?? Open(Path.Combine(portDir, "native"), "native.log", started);
                if (_stream == null) return;
                _last = now;
                _clockOffset = Environment.TickCount64 - now.ToUnixTimeMilliseconds();
                _stream.Seek(0, SeekOrigin.End); // never process pre-attach frames
                _buffer = new byte[Limit];
                return;
            }

            var buffer = _buffer!;
            long available = _stream.Length - _stream.Position;
            if (available < 0 || available > Limit - _pending)
            {
                _stream.Seek(0, SeekOrigin.End);
                _pending = 0;
                _timing = null;
                _last = now;
                target.BreakDarnerInterval();
                return;
            }
            if (available == 0) return;
            int end = _pending + _stream.Read(buffer, _pending, (int)available);
            int start = 0;
            for (int i = 0; i < end; ++i)
            {
                if (buffer[i] != '\n') continue;
                if (token.IsCancellationRequested) return;
                if (i - start <= 1024)
                    Observe(Encoding.UTF8.GetString(buffer, start, i - start).TrimEnd('\r'), now, continuous);
                start = i + 1;
            }
            _pending = end - start;
            buffer.AsSpan(start, _pending).CopyTo(buffer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dispose(); // a failed optional log must never interrupt ETW or settlement
        }
    }

    private static FileStream? Open(string? root, string name, DateTimeOffset started)
    {
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        var folder = new DirectoryInfo(Path.Combine(root, "logs"));
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        var file = new FileInfo(Path.Combine(folder.FullName, name));
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || file.CreationTimeUtc < started.UtcDateTime.AddSeconds(-1)) return null;
        return file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    [GeneratedRegex(@"^([0-9T:.\-]+Z)\s+INFO\s+darner_gpu::host: (.+)$")]
    private static partial Regex SessionLine();

    [GeneratedRegex(@"^([0-9]{1,3}\.[0-9]) fps, [0-9]{1,5}\.[0-9] ms/frame, [0-9]{1,6} draws/frame$")]
    private static partial Regex RateLine();

    private void Observe(string line, DateTimeOffset now, bool continuous)
    {
        if (line.Contains(" fps with generated ones", StringComparison.Ordinal)) Generated = true;
        var session = SessionLine().Match(line);
        if (!session.Success || !DateTimeOffset.TryParse(session.Groups[1].Value, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var stamp) || stamp <= _last || stamp > now || now - stamp > TimeSpan.FromSeconds(10))
            return;
        string report = session.Groups[2].Value;
        if (report.StartsWith("times between presents over ", StringComparison.Ordinal))
        {
            _timing = report;
            return;
        }
        var rate = RateLine().Match(report);
        if (!rate.Success || !double.TryParse(rate.Groups[1].ValueSpan, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out double fps) || fps is < 1 or > 400) return;
        target.ObserveDarnerRate(report, _timing, fps, _clockOffset + stamp.ToUnixTimeMilliseconds(),
            continuous && (stamp - _last).TotalSeconds <= 7);
        _timing = null;
        _last = stamp;
    }

    public void Dispose()
    {
        _closed = true;
        _stream?.Dispose();
    }
}
