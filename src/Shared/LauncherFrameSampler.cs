using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Zero-injection, zero-driver gameplay FPS & VRAM samplers for the Star-Scout crowdsourced telemetry program:
/// 1) <see cref="EtwDxgiFrameSampler"/>: native Win32 ETW real-time session subscribing to Microsoft-Windows-DXGI
///    Present events (same mechanism as Intel PresentMon; works when launcher runs elevated without injecting any DLL).
/// 2) <see cref="FallbackFpsCollector"/>: zero-privilege fallback parsing FPS / frame-time from port stdout lines and
///    game window title bars.
/// 3) <see cref="ProcessVramSampler"/>: zero-privilege native PDH counter reading per-process GPU Dedicated Usage.
/// </summary>
internal sealed class EtwDxgiFrameSampler : IBenchmarkFrameSampler
{
    private const string SessionName = "LauncherVI-StarScout-ETW";
    // Microsoft-Windows-DXGI ({CA11C036-0102-4A2D-A6AD-F03CFED5D3C9}), Event ID 42 = Present_Start
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const ushort DxgiPresentStartEventId = 42;
    private const int MaxStoredFrames = 36_000;

    private readonly int _pid;
    private readonly double _warmupSeconds;
    private readonly double _ticksToMs;
    private readonly double[] _frameTimesMs = new double[MaxStoredFrames];
    private readonly object _gate = new();

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidTraceHandle;
    private Thread? _worker;
    private EventRecordCallbackDelegate? _callbackPin;
    private long _firstTimestamp;
    private long _lastTimestamp;
    private int _writeIndex;
    private int _storedCount;
    private int _totalValidFrames;
    private bool _disposed;

    public string TelemetryMode => "etw";

    private EtwDxgiFrameSampler(int pid, double warmupSeconds, double ticksToMs)
    {
        _pid = pid;
        _warmupSeconds = Math.Max(0, warmupSeconds);
        _ticksToMs = ticksToMs;
    }

    internal static EtwDxgiFrameSampler? TryStart(int pid, double warmupSeconds)
    {
        if (pid <= 0)
            return null;

        if (!QueryPerformanceFrequency(out long qpcFreq) || qpcFreq <= 0)
            return null;

        var sampler = new EtwDxgiFrameSampler(pid, warmupSeconds, 1000.0 / qpcFreq);
        if (!sampler.StartSession())
        {
            sampler.Dispose();
            return null;
        }
        return sampler;
    }

    private bool StartSession()
    {
        // Stop any stale session left over from an earlier crash.
        StopNamedSession();

        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int nameBytes = (SessionName.Length + 1) * 2;
        int totalSize = propsSize + nameBytes + 64;
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(buffer, totalSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)totalSize,
                    Flags = WnodeFlagTracedGuid,
                    ClientContext = 1, // QPC clock resolution
                },
                BufferSize = 64,
                MinimumBuffers = 4,
                MaximumBuffers = 16,
                LogFileMode = EventTraceRealTimeMode,
                FlushTimer = 1,
                LoggerNameOffset = (uint)propsSize,
            };
            Marshal.StructureToPtr(props, buffer, false);
            Marshal.Copy(SessionName.ToCharArray(), 0, IntPtr.Add(buffer, propsSize), SessionName.Length);

            uint err = StartTraceW(out _sessionHandle, SessionName, buffer);
            if (err != 0)
            {
                if (err != 5) // 5 = ERROR_ACCESS_DENIED (expected when non-elevated)
                    LauncherLog.Write("telemetry", $"ETW StartTrace skipped (code={err})");
                return false;
            }

            Guid provider = DxgiProviderGuid;
            err = EnableTraceEx2(
                _sessionHandle,
                ref provider,
                EventControlCodeEnableProvider,
                TraceLevelInformation,
                0,
                0,
                0,
                IntPtr.Zero);
            if (err != 0)
            {
                LauncherLog.Write("telemetry", $"ETW EnableTraceEx2 failed (code={err})");
                return false;
            }

            _callbackPin = OnEventRecord;
            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = SessionName,
                ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackPin),
            };
            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == InvalidTraceHandle)
            {
                LauncherLog.Write("telemetry", $"ETW OpenTrace failed (err={Marshal.GetLastWin32Error()})");
                return false;
            }

            _worker = new Thread(RunTraceLoop)
            {
                Name = "LauncherVI-StarScout-ETW",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            _worker.Start();
            LauncherLog.Write("telemetry", $"ETW DXGI 帧率采样已启动（pid={_pid}）");
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void RunTraceLoop()
    {
        try
        {
            ulong handle = _traceHandle;
            if (handle != InvalidTraceHandle)
                _ = ProcessTrace(ref handle, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Ignore shutdown errors.
        }
    }

    private void OnEventRecord(IntPtr recordPtr)
    {
        if (_disposed || recordPtr == IntPtr.Zero)
            return;

        // Read ProcessId (offset 12), TimeStamp (offset 16), EventDescriptor.Id (offset 40) directly from EVENT_HEADER.
        int processId = Marshal.ReadInt32(recordPtr, 12);
        if (processId != _pid)
            return;

        ushort eventId = (ushort)Marshal.ReadInt16(recordPtr, 40);
        if (eventId != DxgiPresentStartEventId)
            return;

        long ts = Marshal.ReadInt64(recordPtr, 16);
        if (ts <= 0)
            return;

        lock (_gate)
        {
            if (_firstTimestamp == 0)
            {
                _firstTimestamp = ts;
                _lastTimestamp = ts;
                return;
            }

            double deltaMs = (ts - _lastTimestamp) * _ticksToMs;
            _lastTimestamp = ts;
            if (deltaMs < 0.5 || deltaMs > 2000.0)
                return;

            double elapsedSec = (ts - _firstTimestamp) * _ticksToMs / 1000.0;
            if (elapsedSec < _warmupSeconds)
                return;

            _frameTimesMs[_writeIndex] = deltaMs;
            _writeIndex = (_writeIndex + 1) % MaxStoredFrames;
            if (_storedCount < MaxStoredFrames)
                _storedCount++;
            _totalValidFrames++;
        }
    }

    public BenchmarkFrameStats? TryFinalize()
    {
        StopSession();

        double[] snapshot;
        int totalFrames;
        lock (_gate)
        {
            if (_storedCount < 30)
                return null;
            snapshot = new double[_storedCount];
            Array.Copy(_frameTimesMs, 0, snapshot, 0, _storedCount);
            totalFrames = _totalValidFrames;
        }

        double totalMs = 0;
        for (int i = 0; i < snapshot.Length; i++)
            totalMs += snapshot[i];
        if (totalMs <= 0)
            return null;

        double avgFps = Math.Round(snapshot.Length * 1000.0 / totalMs, 1);
        if (avgFps < 1 || avgFps > 500)
            return null;

        // Sort ascending; slowest frames are at the end.
        Array.Sort(snapshot);

        double? low1 = ComputeSlowestPercentileFps(snapshot, 0.01);
        double? low01 = snapshot.Length >= 500 ? ComputeSlowestPercentileFps(snapshot, 0.001) : null;

        return new BenchmarkFrameStats(avgFps, low1, low01, totalFrames);
    }

    private static double? ComputeSlowestPercentileFps(double[] sortedAscMs, double fraction)
    {
        int count = Math.Max(1, (int)Math.Ceiling(sortedAscMs.Length * fraction));
        int start = Math.Max(0, sortedAscMs.Length - count);
        double sum = 0;
        for (int i = start; i < sortedAscMs.Length; i++)
            sum += sortedAscMs[i];
        double meanMs = sum / (sortedAscMs.Length - start);
        if (meanMs <= 0)
            return null;
        return Math.Round(Math.Clamp(1000.0 / meanMs, 0.1, 500.0), 1);
    }

    private void StopSession()
    {
        if (_sessionHandle != 0)
        {
            StopNamedSession();
            _sessionHandle = 0;
        }
        if (_traceHandle != InvalidTraceHandle)
        {
            try { _ = CloseTrace(_traceHandle); } catch { }
            _traceHandle = InvalidTraceHandle;
        }
        try
        {
            if (_worker is { IsAlive: true })
                _worker.Join(500);
        }
        catch { }
    }

    private static void StopNamedSession()
    {
        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int totalSize = propsSize + (SessionName.Length + 1) * 2 + 64;
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(buffer, totalSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                LoggerNameOffset = (uint)propsSize,
            };
            Marshal.StructureToPtr(props, buffer, false);
            _ = ControlTraceW(0, SessionName, buffer, EventTraceControlStop);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ZeroMemory(IntPtr ptr, int size)
    {
        byte[] zeros = new byte[size];
        Marshal.Copy(zeros, 0, ptr, size);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession();
    }

    private const ulong InvalidTraceHandle = ulong.MaxValue;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public short[] StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public short[] DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ref ulong handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);
}

/// <summary>
/// Zero-privilege FPS fallback observer: extracts real-time FPS or frame-time values printed by
/// community ports to stdout or window title bars (e.g., "FPS: 29.4", "29.4 FPS", "33.5 ms/frame").
/// </summary>
internal sealed partial class FallbackFpsCollector
{
    private const int MaxSamples = 4000;
    private const long MinSampleIntervalMs = 500;
    private const double WarmupSeconds = 15.0;

    private readonly object _gate = new();
    private readonly List<(double ElapsedSec, double Fps)> _samples = new(128);
    private readonly long _startedTick = Environment.TickCount64;
    private long _lastRecordedTick;

    internal void ObserveText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (!TryExtractFps(text, out double fps))
            return;

        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (_samples.Count >= MaxSamples)
                return;
            if (_lastRecordedTick != 0 && now - _lastRecordedTick < MinSampleIntervalMs)
                return;
            _lastRecordedTick = now;
            double elapsedSec = (now - _startedTick) / 1000.0;
            _samples.Add((elapsedSec, fps));
        }
    }

    internal BenchmarkFrameStats? TryFinalize()
    {
        List<double> values;
        lock (_gate)
        {
            if (_samples.Count < 3)
                return null;

            values = new List<double>(_samples.Count);
            foreach (var (elapsedSec, fps) in _samples)
            {
                if (elapsedSec >= WarmupSeconds)
                    values.Add(fps);
            }

            // If the run was short and fewer than 3 post-warmup samples exist, drop the first 20% instead.
            if (values.Count < 3)
            {
                values.Clear();
                int skip = Math.Max(0, _samples.Count / 5);
                for (int i = skip; i < _samples.Count; i++)
                    values.Add(_samples[i].Fps);
            }
        }

        if (values.Count < 3)
            return null;

        values.Sort();
        double sum = 0;
        for (int i = 0; i < values.Count; i++)
            sum += values[i];
        double avgFps = Math.Round(sum / values.Count, 1);

        int lowCount = Math.Max(1, (int)Math.Ceiling(values.Count * 0.05));
        double lowSum = 0;
        for (int i = 0; i < lowCount; i++)
            lowSum += values[i];
        double low1Fps = Math.Round(lowSum / lowCount, 1);

        return new BenchmarkFrameStats(avgFps, low1Fps, null, values.Count);
    }

    internal static bool TryExtractFps(string text, out double fps)
    {
        fps = 0;
        var m = FpsSuffixRegex().Match(text);
        if (!m.Success)
            m = FpsPrefixRegex().Match(text);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            && v >= 1.0 && v <= 500.0)
        {
            fps = v;
            return true;
        }

        var fm = FrameTimeRegex().Match(text);
        if (fm.Success)
        {
            string msText = fm.Groups[1].Success ? fm.Groups[1].Value : fm.Groups[2].Value;
            if (double.TryParse(msText, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)
                && ms >= 2.0 && ms <= 1000.0)
            {
                fps = 1000.0 / ms;
                return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"(?<!\d)(\d{1,3}(?:\.\d{1,2})?)\s*fps\b", RegexOptions.IgnoreCase)]
    private static partial Regex FpsSuffixRegex();

    [GeneratedRegex(@"\bfps\s*[:=]\s*(\d{1,3}(?:\.\d{1,2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex FpsPrefixRegex();

    [GeneratedRegex(@"(?:frame\s*time|frametime)\s*[:=]?\s*(\d{1,4}(?:\.\d{1,2})?)\s*ms\b|(\d{1,4}(?:\.\d{1,2})?)\s*ms/frame\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrameTimeRegex();
}

/// <summary>
/// Zero-privilege native PDH sampler reading per-process GPU Dedicated Memory usage
/// (\GPU Process Memory(pid_&lt;PID&gt;_*)\Dedicated Usage) across all GPU engines/adapters.
/// </summary>
internal sealed class ProcessVramSampler : IDisposable
{
    private readonly IntPtr _query;
    private readonly IntPtr _counter;
    private bool _disposed;

    private ProcessVramSampler(IntPtr query, IntPtr counter)
    {
        _query = query;
        _counter = counter;
    }

    internal static ProcessVramSampler? TryCreate(int pid)
    {
        if (pid <= 0)
            return null;

        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0 || query == IntPtr.Zero)
                return null;

            string path = $@"\GPU Process Memory(pid_{pid}_*)\Dedicated Usage";
            if (PdhAddEnglishCounterW(query, path, IntPtr.Zero, out IntPtr counter) != 0 || counter == IntPtr.Zero)
            {
                PdhCloseQuery(query);
                return null;
            }
            return new ProcessVramSampler(query, counter);
        }
        catch
        {
            if (query != IntPtr.Zero)
                try { PdhCloseQuery(query); } catch { }
            return null;
        }
    }

    internal long SampleDedicatedBytes()
    {
        if (_disposed)
            return 0;

        try
        {
            if (PdhCollectQueryData(_query) != 0)
                return 0;

            uint bufSize = 0;
            uint itemCount = 0;
            uint status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble | PdhFmtNoCap100, ref bufSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufSize == 0 || itemCount == 0)
                return 0;

            IntPtr buffer = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble | PdhFmtNoCap100, ref bufSize, ref itemCount, buffer);
                if (status != 0)
                    return 0;

                double totalBytes = 0;
                int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                for (int i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(buffer, i * itemSize));
                    if (item.FmtValue.CStatus == 0 && item.FmtValue.DoubleValue > 0 && double.IsFinite(item.FmtValue.DoubleValue))
                        totalBytes += item.FmtValue.DoubleValue;
                }
                return totalBytes > 0 ? (long)totalBytes : 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_query != IntPtr.Zero)
            try { PdhCloseQuery(_query); } catch { }
    }

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtNoCap100 = 0x00008000;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public uint Padding;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr SzName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr counter,
        uint format,
        ref uint bufferSize,
        ref uint itemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
