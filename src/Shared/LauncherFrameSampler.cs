using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Low-frequency Windows process/window ownership probe used by the gate.
/// Never called from the frame callback. Root identity is pinned by process start time; child windows
/// are accepted only through a parent chain whose creation times are consistent.
/// </summary>
internal sealed class ProcessOwnershipProbe(int rootPid, long rootStartTicks)
{
    // Private to one input gate. Keep only the last foreground identity and its
    // proven ancestry, never a machine-wide process list or an unrelated image path.
    private int _windowPid;
    private long _windowStartTicks;
    private ForegroundOwnership _ownership;
    private List<OwnedProcess>? _chain;

    internal static int ForegroundProcessId()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return 0;
            if (GetWindowThreadProcessId(foreground, out uint nativePid) == 0 || nativePid == 0 ||
                nativePid > int.MaxValue)
                return 0;
            return (int)nativePid;
        }
        catch
        {
            return 0;
        }
    }

    internal static bool TryCaptureStartTicks(int pid, out long ticks)
    {
        ticks = 0;
        if (pid <= 0)
            return false;
        if (OperatingSystem.IsWindows())
        {
            const uint queryLimitedInformation = 0x1000, synchronize = 0x100000, waitTimeout = 258;
            using var handle = OpenProcess(queryLimitedInformation | synchronize, false, pid);
            if (handle.IsInvalid || !GetProcessTimes(handle, out long created, out _, out _, out _)
                || created <= 0 || WaitForSingleObject(handle, 0) != waitTimeout)
                return false;
            ticks = DateTime.FromFileTimeUtc(created).Ticks;
            return true;
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return false;
            ticks = process.StartTime.ToUniversalTime().Ticks;
            return ticks > 0;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    internal static ForegroundOwnership Probe(int rootPid, long rootStartTicks, int windowPid) =>
        new ProcessOwnershipProbe(rootPid, rootStartTicks).Probe(windowPid);

    internal ForegroundOwnership Probe(int windowPid)
    {
        if (windowPid <= 0 || rootPid <= 0 || rootStartTicks <= 0)
            return ForegroundOwnership.Unknown;
        try
        {
            if (!TryCaptureStartTicks(rootPid, out long currentRoot) || currentRoot != rootStartTicks)
                return ForegroundOwnership.Unknown;
            if (windowPid == rootPid)
                return ForegroundOwnership.Game;
            if (!TryCaptureStartTicks(windowPid, out long windowStart))
                return ForegroundOwnership.Unknown;
            if (windowStart < rootStartTicks)
                return ForegroundOwnership.Other;

            // Parent IDs cannot change during a process's lifetime. Recheck the
            // birth time of every link before trusting a previous positive result.
            if (windowPid == _windowPid && windowStart == _windowStartTicks)
            {
                if (_chain is not null)
                {
                    foreach (var parent in _chain)
                    {
                        if (parent.Pid == rootPid || parent.Pid == windowPid) continue;
                        if (!TryCaptureStartTicks(parent.Pid, out long start) || start != parent.StartTicks)
                            return ForegroundOwnership.Unknown;
                    }
                }
                return _ownership;
            }

            ForegroundOwnership Remember(ForegroundOwnership ownership, List<OwnedProcess>? chain = null)
            {
                _windowPid = windowPid;
                _windowStartTicks = windowStart;
                _ownership = ownership;
                _chain = chain;
                return ownership;
            }

            var parents = ReadProcessParents();
            if (parents is null || !parents.ContainsKey(windowPid))
                return ForegroundOwnership.Unknown;
            var seen = new HashSet<int>();
            int current = windowPid;
            while (current != rootPid)
            {
                if (current <= 0 || !seen.Add(current) || seen.Count > 64 ||
                    !parents.TryGetValue(current, out int parent) || parent <= 0)
                    return Remember(ForegroundOwnership.Other);
                current = parent;
            }
            // Only inspect processes in a proven descendant chain. An external
            // browser or tool launched by the game is not a game window.
            var chain = new List<OwnedProcess>();
            foreach (int pid in seen)
            {
                if (!TryCaptureStartTicks(pid, out long childStart) || (pid == windowPid && childStart != windowStart))
                    return ForegroundOwnership.Unknown;
                chain.Add(new OwnedProcess(pid, parents[pid], childStart));
            }
            using var root = Process.GetProcessById(rootPid);
            using var child = Process.GetProcessById(windowPid);
            if (root.StartTime.ToUniversalTime().Ticks != rootStartTicks || child.StartTime.ToUniversalTime().Ticks != windowStart)
                return ForegroundOwnership.Unknown;
            if (!IsGameImage(root.MainModule?.FileName, child.MainModule?.FileName))
                return Remember(ForegroundOwnership.Other);
            chain.Add(new OwnedProcess(rootPid, 0, rootStartTicks));
            var result = GameProcessOwnership.Resolve(rootPid, rootStartTicks, chain, windowPid);
            return result == ForegroundOwnership.OwnedChild ? Remember(result, chain) : result;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
            or System.ComponentModel.Win32Exception or NotSupportedException or OverflowException)
        {
            return ForegroundOwnership.Unknown;
        }
    }

    internal static bool IsGameImage(string? rootImage, string? childImage)
    {
        if (string.IsNullOrWhiteSpace(rootImage) || string.IsNullOrWhiteSpace(childImage) ||
            !Path.IsPathFullyQualified(rootImage) || !Path.IsPathFullyQualified(childImage))
            return false;
        string? folder = Path.GetDirectoryName(rootImage);
        if (string.IsNullOrEmpty(folder) || Path.GetDirectoryName(folder) is null)
            return false;
        string relative = Path.GetRelativePath(folder, childImage);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static Dictionary<int, int>? ReadProcessParents()
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            return null;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            var parents = new Dictionary<int, int>();
            if (!Process32FirstW(snapshot, ref entry))
                return null;
            do
            {
                int pid = (int)entry.th32ProcessID;
                if (pid > 0)
                    parents[pid] = (int)entry.th32ParentProcessID;
            } while (Process32NextW(snapshot, ref entry));
            return parents;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// Zero-injection, zero-driver gameplay FPS & VRAM samplers for the Star-Scout crowdsourced telemetry program:
/// 1) <see cref="EtwDxgiFrameSampler"/>: native Win32 ETW real-time session subscribing to Microsoft-Windows-DXGI
///    Present events (same mechanism as Intel PresentMon; works when launcher runs elevated without injecting any DLL).
/// 2) <see cref="FallbackFpsCollector"/>: zero-privilege fallback parsing FPS / frame-time from port stdout lines and
///    game window title bars, or the current Darner native run's frame reports.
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
    private readonly Func<bool>? _isRecordingActive;
    private readonly Func<bool>? _isGameForeground;
    private readonly Func<bool>? _isInWorld;
    private readonly double[] _frameTimesMs = new double[MaxStoredFrames];
    private readonly object _gate = new();
    private readonly ScoutSampleWindow _segments = new();

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidTraceHandle;
    private Thread? _worker;
    private EventRecordCallbackDelegate? _callbackPin;
    private readonly ForegroundContinuity? _foreground;
    private long _firstFrameTick = -1;
    public long? FirstFrameTick
    {
        get
        {
            long tick = Interlocked.Read(ref _firstFrameTick);
            return tick >= 0 ? tick : null;
        }
    }
    private const int MinimumFrames = 30;
    public FrameEvidence Evidence
    {
        get
        {
            lock (_gate)
                return _firstFrameTick < 0 ? FrameEvidence.None
                    : _firstTimestamp == 0 ? FrameEvidence.Filtered
                    : _storedCount < MinimumFrames ? FrameEvidence.Insufficient : FrameEvidence.Complete;
        }
    }

    private long _firstTimestamp;
    private readonly FrameIntervalTracker _interval = new();
    private int _writeIndex;
    private int _storedCount;
    private int _totalValidFrames;
    private bool _disposed;

    public string TelemetryMode => "etw";

    private EtwDxgiFrameSampler(int pid, double warmupSeconds, double ticksToMs,
        Func<bool>? isRecordingActive, Func<bool>? isGameForeground, Func<bool>? isInWorld,
        ForegroundContinuity? foreground)
    {
        _pid = pid;
        _warmupSeconds = Math.Max(0, warmupSeconds);
        _ticksToMs = ticksToMs;
        _isRecordingActive = isRecordingActive;
        _isGameForeground = isGameForeground;
        _isInWorld = isInWorld;
        _foreground = foreground;
    }

    internal static EtwDxgiFrameSampler? TryStart(int pid, double warmupSeconds) =>
        TryStart(pid, warmupSeconds, null, null, null);

    internal static EtwDxgiFrameSampler? TryStart(int pid, double warmupSeconds,
        Func<bool>? isRecordingActive, Func<bool>? isGameForeground = null, Func<bool>? isInWorld = null,
        ForegroundContinuity? foreground = null)
    {
        if (pid <= 0)
            return null;

        if (!QueryPerformanceFrequency(out long qpcFreq) || qpcFreq <= 0)
            return null;

        var sampler = new EtwDxgiFrameSampler(pid, warmupSeconds, 1000.0 / qpcFreq,
            isRecordingActive, isGameForeground, isInWorld, foreground);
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
        // Reuse the gate's single cached foreground PID. The old overload without
        // a gate accepts only the original PID. No process query happens here.
        if (!AcceptsFrameProcess(_pid, _foreground, processId, out long epoch))
            return;

        ushort eventId = (ushort)Marshal.ReadInt16(recordPtr, 40);
        if (eventId != DxgiPresentStartEventId)
            return;

        long ts = Marshal.ReadInt64(recordPtr, 16);
        if (ts <= 0)
            return;

        lock (_gate)
        {
            // First observed Present is startup timing only. It never bypasses gameplay gating.
            if (_firstFrameTick < 0)
                _firstFrameTick = Environment.TickCount64;
            // 若挂了玩家操作门控、当前切屏到后台，或端口日志表明当前处于菜单/加载画面（draws/frame < 500），
            // 暂停记帧并清空区间时间戳，避免恢复首帧带入一段巨大的等待间隔。
            if ((_isRecordingActive is not null && !_isRecordingActive())
                || (_isGameForeground is not null && !_isGameForeground())
                || (_isInWorld is not null && !_isInWorld()))
            {
                _interval.Block(epoch);
                return;
            }

            if (_firstTimestamp == 0)
            {
                _firstTimestamp = ts;
                _interval.Seed(ts, epoch);
                return;
            }

            // A new foreground epoch (background/Unknown returned, or the PID
            // changed) seeds the timestamp on its first frame and never counts
            // the gap as one fake slow frame.
            if (!_interval.Observe(ts, epoch, _ticksToMs, 2000.0, out double deltaMs))
                return;

            if (_isRecordingActive is null)
            {
                double elapsedSec = (ts - _firstTimestamp) * _ticksToMs / 1000.0;
                if (elapsedSec < _warmupSeconds)
                    return;
            }

            _segments.Record(deltaMs, 1000.0 / deltaMs);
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
        ScoutFpsSegments segments;
        lock (_gate)
        {
            if (_storedCount < MinimumFrames)
                return null;
            snapshot = new double[_storedCount];
            Array.Copy(_frameTimesMs, 0, snapshot, 0, _storedCount);
            totalFrames = _totalValidFrames;
            segments = _segments.Read();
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

        // 卡顿率：帧耗时同时超过 50ms 且超过中位帧耗时的 2 倍，即视为一次明显卡顿帧。
        double medianMs = snapshot[snapshot.Length / 2];
        double stutterThresholdMs = Math.Max(50.0, medianMs * 2.0);
        int stutterCount = 0;
        for (int i = snapshot.Length - 1; i >= 0 && snapshot[i] > stutterThresholdMs; i--)
            stutterCount++;
        double stutterPct = Math.Round(stutterCount * 100.0 / snapshot.Length, 2);

        return new BenchmarkFrameStats(avgFps, low1, low01, totalFrames, stutterPct, segments);
    }

    internal static bool AcceptsFrameProcess(int rootPid, ForegroundContinuity? foreground, int framePid, out long epoch)
    {
        // Read both fields atomically so an intervening switch cannot pair a new PID with an old interval.
        (int activePid, epoch) = foreground?.Read() ?? (rootPid, 0L);
        return activePid > 0 && framePid == activePid;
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
    private readonly ScoutSampleWindow _segments = new();
    private readonly List<(double ElapsedSec, double Fps)> _samples = new(128);
    private readonly List<double> _p99FrameTimeMsSamples = new(128);
    private readonly List<double> _gpuBusyPctSamples = new(128);
    private readonly long _startedTick = Environment.TickCount64;
    private volatile Func<bool>? _isRecordingActive;
    private long _lastRecordedTick;
    private volatile string _detectedUpscaler = string.Empty;
    private volatile string _detectedRenderResolution = string.Empty;
    private volatile string _detectedOutputResolution = string.Empty;
    private volatile string _detectedWindowMode = string.Empty;
    private volatile string _detectedConsoleProfile = string.Empty;
    private volatile string _detectedFrameGenType = string.Empty;
    private volatile string _detectedRayTracing = string.Empty;
    private volatile int _detectedHdrState; // 0=unknown, 1=off, 2=on
    private volatile int _detectedFpsCap;
    private volatile int _detectedPeakVramMb;
    private volatile int _detectedPeakSharedVramMb;
    private int _vramSignal; // 0 unavailable, 1 monitored with zero refusals, 2 refusals observed
    private volatile bool _invalidVramSignal;
    private volatile bool _invalidGpuBusy;
    private volatile bool _filteredGpuBusy;
    private long _firstWorldTick = -1;
    private long _firstFrameTick = -1;
    private volatile bool _hasDrawCountSignal;
    private volatile bool _inWorld = true;
    private volatile int _pipelinesBeingMade;
    private volatile string _detectedErrorSummary = string.Empty;

    internal string DetectedUpscaler => _detectedUpscaler;
    internal string DetectedRenderResolution => _detectedRenderResolution;
    internal string DetectedOutputResolution => _detectedOutputResolution;
    internal string DetectedWindowMode => _detectedWindowMode;
    internal string DetectedConsoleProfile => _detectedConsoleProfile;
    internal string DetectedFrameGenType => _detectedFrameGenType;
    internal string DetectedRayTracing => _detectedRayTracing;
    internal bool? DetectedHdr => _detectedHdrState switch { 2 => true, 1 => false, _ => null };
    internal int? DetectedFpsCap => _detectedFpsCap > 0 ? _detectedFpsCap : null;
    internal long DetectedPeakVramBytes => _detectedPeakVramMb > 0 ? (long)_detectedPeakVramMb * 1024L * 1024L : 0;
    internal long DetectedPeakSharedVramBytes => _detectedPeakSharedVramMb > 0 ? (long)_detectedPeakSharedVramMb * 1024L * 1024L : 0;
    internal bool? DetectedVramStreamPressure => Volatile.Read(ref _vramSignal) switch { 1 => false, 2 => true, _ => null };
    internal volatile StartupWindowObservation StartupWindow = StartupWindowObservation.Unknown;
    private const int MinimumSamples = 3;
    internal FrameEvidence Evidence
    {
        get
        {
            lock (_gate)
                return Interlocked.Read(ref _firstFrameTick) < 0 ? FrameEvidence.None
                    : _samples.Count == 0 ? FrameEvidence.Filtered
                    : _samples.Count < MinimumSamples ? FrameEvidence.Insufficient : FrameEvidence.Complete;
        }
    }
    internal string? GpuBusyMissingReason => ComputeAverageGpuBusyPct().HasValue ? null
        : _filteredGpuBusy ? "filtered" : _invalidGpuBusy ? "invalid-signal" : "no-signal";
    internal string? VramPressureMissingReason => DetectedVramStreamPressure.HasValue ? null
        : _invalidVramSignal ? "invalid-signal" : "no-signal";
    internal bool? EnteredWorld => _hasDrawCountSignal ? Interlocked.Read(ref _firstWorldTick) >= 0 : null;
    internal int? TimeToGameplaySec => ElapsedSeconds(Interlocked.Read(ref _firstWorldTick));

    internal int? FirstFrameSeconds(long? presentTick)
    {
        long fallback = Interlocked.Read(ref _firstFrameTick);
        return ElapsedSeconds(presentTick is long present && (fallback < 0 || present < fallback) ? present : fallback);
    }

    private int? ElapsedSeconds(long tick) => tick < 0 ? null : (int)Math.Max(0, (tick - _startedTick) / 1000);
    internal string DetectedErrorSummary => _detectedErrorSummary;
    /// <summary>当端口输出 draws/frame 时，&lt; 500 或后台仍有大量管线在编译（&gt; 50）代表加载/菜单/编译期；无该信号时默认 true。</summary>
    internal bool IsInWorld => (!_hasDrawCountSignal || _inWorld) && _pipelinesBeingMade <= 50;
    /// <summary>仅当端口日志明确回报 draws/frame &gt;= 500 且管线编译稳定时为 true，可用于非 XInput 手柄或子进程渲染时的自动解锁。</summary>
    internal bool IsConfirmedInWorld => _hasDrawCountSignal && _inWorld && _pipelinesBeingMade <= 50;

    internal double? ComputeAverageGpuBusyPct()
    {
        lock (_gate)
        {
            if (_gpuBusyPctSamples.Count == 0)
                return null;
            double sum = 0;
            for (int i = 0; i < _gpuBusyPctSamples.Count; i++)
                sum += _gpuBusyPctSamples[i];
            return Math.Round(sum / _gpuBusyPctSamples.Count, 1);
        }
    }

    internal void AttachActivityGate(Func<bool> isRecordingActive) => _isRecordingActive = isRecordingActive;

    internal void ObserveText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (text.IndexOf('\x1b') >= 0)
            text = AnsiEscapeRegex().Replace(text, string.Empty);

        // Darner's wrapper prints the play-log name before we see the game child.
        if (text.StartsWith("log ", StringComparison.Ordinal) && text.Contains("darner-play-", StringComparison.Ordinal))
            RememberDarnerLog(text);
        if (Darner != null) return; // No wrapper, title-bar or generated FPS in the native sample.

        ObserveGraphicsHints(text);
        ObserveErrorHints(text);

        bool hasFps = TryExtractIntervalFps(text, out double fps) || TryExtractFps(text, out fps);
        long now = Environment.TickCount64;
        if (hasFps)
            Interlocked.CompareExchange(ref _firstFrameTick, now, -1);

        // A first FPS signal is startup timing only. Do not count menu/background frames.
        bool recording = (_isRecordingActive is null || _isRecordingActive()) && IsInWorld;
        if (text.Contains("the card about", StringComparison.OrdinalIgnoreCase))
            ObserveGpuBusy(text, recording);
        if (!recording)
        {
            lock (_gate) _lastRecordedTick = 0;
            return;
        }

        ObserveInWorldMetrics(text);
        if (!hasFps) return;
        RecordFps(now, fps);
    }

    private void RecordFps(long now, double fps)
    {
        lock (_gate)
        {
            if (_lastRecordedTick != 0)
            {
                if (now - _lastRecordedTick < MinSampleIntervalMs) return;
                // Continue the rolling tail even after the bounded percentile sample list fills up.
                _segments.Record(now - _lastRecordedTick, fps);
            }
            _lastRecordedTick = now;
            if (_samples.Count >= MaxSamples) return;
            double elapsedSec = (now - _startedTick) / 1000.0;
            _samples.Add((elapsedSec, fps));
        }
    }

    internal BenchmarkFrameStats? TryFinalize()
    {
        List<double> values;
        ScoutFpsSegments segments;
        lock (_gate)
        {
            if (_samples.Count < MinimumSamples)
                return null;

            segments = _segments.Read();
            values = new List<double>(_samples.Count);
            bool gatedByInput = _isRecordingActive is not null;
            foreach (var (elapsedSec, fps) in _samples)
            {
                if (gatedByInput || elapsedSec >= WarmupSeconds)
                    values.Add(fps);
            }

            // If the run was short and fewer than 3 post-warmup samples exist, drop the first 20% instead.
            if (values.Count < MinimumSamples)
            {
                values.Clear();
                int skip = Math.Max(0, _samples.Count / 5);
                for (int i = skip; i < _samples.Count; i++)
                    values.Add(_samples[i].Fps);
            }
        }

        if (values.Count < MinimumSamples)
            return null;

        values.Sort();
        double sum = 0;
        for (int i = 0; i < values.Count; i++)
            sum += values[i];
        double avgFps = Math.Round(sum / values.Count, 1);

        double low1Fps;
        List<double>? p99Snapshot = null;
        lock (_gate)
        {
            if (_p99FrameTimeMsSamples.Count >= 3)
                p99Snapshot = new List<double>(_p99FrameTimeMsSamples);
        }
        if (p99Snapshot is not null)
        {
            p99Snapshot.Sort();
            double medianP99Ms = p99Snapshot[p99Snapshot.Count / 2];
            low1Fps = medianP99Ms > 0
                ? Math.Round(Math.Clamp(1000.0 / medianP99Ms, 0.1, 500.0), 1)
                : avgFps;
        }
        else
        {
            int lowCount = Math.Max(1, (int)Math.Ceiling(values.Count * 0.05));
            double lowSum = 0;
            for (int i = 0; i < lowCount; i++)
                lowSum += values[i];
            low1Fps = Math.Round(lowSum / lowCount, 1);
        }

        if (low1Fps > avgFps)
            low1Fps = avgFps;

        return new BenchmarkFrameStats(avgFps, low1Fps, null, values.Count, Segments: segments);
    }

    private void ObserveGpuBusy(string text, bool recording)
    {
        var match = GpuBusyRegex().Match(text);
        if (!match.Success
            || !double.TryParse(match.Groups[1].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct)
            || pct is < 0 or > 100)
        {
            _invalidGpuBusy = true;
            return;
        }
        if (!recording)
        {
            _filteredGpuBusy = true;
            return;
        }
        lock (_gate)
        {
            if (_gpuBusyPctSamples.Count < MaxSamples)
                _gpuBusyPctSamples.Add(pct);
        }
    }

    private void ObserveInWorldMetrics(string text)
    {
        // larp_gpu::host 每 5 秒打印 "times between presents ... 99th 139.0"（无管理员 ETW 时的精准 1% Low 兜底）
        if (text.Contains("times between presents", StringComparison.OrdinalIgnoreCase))
        {
            var p99Match = PresentP99Regex().Match(text);
            if (p99Match.Success
                && double.TryParse(p99Match.Groups[1].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double p99Ms)
                && p99Ms is >= 2.0 and <= 2000.0)
            {
                lock (_gate)
                {
                    if (_p99FrameTimeMsSamples.Count < MaxSamples)
                        _p99FrameTimeMsSamples.Add(p99Ms);
                }
            }
        }
    }

    private void ObserveGraphicsHints(string text)
    {
        if (text.Contains("display mode:", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Contains("borderless", StringComparison.OrdinalIgnoreCase))
                _detectedWindowMode = "borderless";
            else if (text.Contains("fullscreen", StringComparison.OrdinalIgnoreCase))
                _detectedWindowMode = "fullscreen";
            else if (text.Contains("windowed", StringComparison.OrdinalIgnoreCase))
                _detectedWindowMode = "windowed";
        }

        if (text.Contains("neither DLSS, FSR nor DittoSR is there", StringComparison.OrdinalIgnoreCase)
            || text.Contains("falls back to title TAA2", StringComparison.OrdinalIgnoreCase))
        {
            if (_detectedUpscaler.Length == 0)
                _detectedUpscaler = "off";
        }
        else if (text.Contains("dlss", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("enabled", StringComparison.OrdinalIgnoreCase) || text.Contains("active", StringComparison.OrdinalIgnoreCase))
            && !text.Contains("not there", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("not available", StringComparison.OrdinalIgnoreCase))
        {
            _detectedUpscaler = "dlss";
        }
        else if (text.Contains("fsr", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("enabled", StringComparison.OrdinalIgnoreCase) || text.Contains("active", StringComparison.OrdinalIgnoreCase))
            && !text.Contains("not there", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("falls back", StringComparison.OrdinalIgnoreCase))
        {
            _detectedUpscaler = "fsr";
        }

        if (text.Contains("console=", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("settings menu:", StringComparison.OrdinalIgnoreCase) && text.Contains("console", StringComparison.OrdinalIgnoreCase)))
        {
            if (text.Contains("series_s", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series-s", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series s", StringComparison.OrdinalIgnoreCase)
                || text.Contains("lockhart", StringComparison.OrdinalIgnoreCase))
                _detectedConsoleProfile = "series-s";
            else if (text.Contains("series_x", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series-x", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series x", StringComparison.OrdinalIgnoreCase)
                || text.Contains("anaconda", StringComparison.OrdinalIgnoreCase))
                _detectedConsoleProfile = "series-x";
        }
        else if (_detectedConsoleProfile.Length == 0)
        {
            if (text.Contains("Series S", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series_s", StringComparison.OrdinalIgnoreCase)
                || text.Contains("lockhart", StringComparison.OrdinalIgnoreCase))
                _detectedConsoleProfile = "series-s";
            else if (text.Contains("Series X", StringComparison.OrdinalIgnoreCase)
                || text.Contains("series_x", StringComparison.OrdinalIgnoreCase)
                || text.Contains("anaconda", StringComparison.OrdinalIgnoreCase))
                _detectedConsoleProfile = "series-x";
        }

        if (_detectedFrameGenType.Length == 0 &&
            (text.Contains("dlss", StringComparison.OrdinalIgnoreCase)
                || text.Contains("fsr", StringComparison.OrdinalIgnoreCase)))
        {
            bool looksDisabledOrUnsupported =
                text.Contains("not available", StringComparison.OrdinalIgnoreCase)
                || text.Contains("not supported", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                || text.Contains("disabled", StringComparison.OrdinalIgnoreCase)
                || text.Contains("skipped", StringComparison.OrdinalIgnoreCase)
                || text.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || text.Contains("=off", StringComparison.OrdinalIgnoreCase)
                || text.Contains("=0", StringComparison.OrdinalIgnoreCase)
                || text.Contains("=false", StringComparison.OrdinalIgnoreCase);

            bool looksActivated =
                text.Contains("enabled", StringComparison.OrdinalIgnoreCase)
                || text.Contains("active", StringComparison.OrdinalIgnoreCase)
                || text.Contains("initialized", StringComparison.OrdinalIgnoreCase)
                || text.Contains("created", StringComparison.OrdinalIgnoreCase)
                || text.Contains("feature made", StringComparison.OrdinalIgnoreCase);

            if (!looksDisabledOrUnsupported && looksActivated)
            {
                if (text.Contains("dlssg", StringComparison.OrdinalIgnoreCase) || text.Contains("dlss-g", StringComparison.OrdinalIgnoreCase))
                    _detectedFrameGenType = "dlss";
                else if (text.Contains("frame generation", StringComparison.OrdinalIgnoreCase)
                    && text.Contains("fsr", StringComparison.OrdinalIgnoreCase))
                    _detectedFrameGenType = "fsr";
            }
        }

        if (_detectedFpsCap == 0 && text.Contains("frame_rate", StringComparison.OrdinalIgnoreCase))
        {
            var capMatch = FrameRateCapRegex().Match(text);
            if (capMatch.Success && int.TryParse(capMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cap)
                && cap is >= 15 and <= 360)
            {
                _detectedFpsCap = cap;
            }
        }

        // larp_gpu::dlss 精确输出内部渲染分辨率、输出分辨率与 perf_quality 档位：
        // "DLSS: feature made render=1280x720 output=2560x1440 perf_quality=0 preset=\"M\""
        if (text.Contains("DLSS: feature made", StringComparison.OrdinalIgnoreCase))
        {
            var m = DlssFeatureMadeRegex().Match(text);
            if (m.Success)
            {
                _detectedRenderResolution = $"{m.Groups[1].Value}x{m.Groups[2].Value}";
                _detectedOutputResolution = $"{m.Groups[3].Value}x{m.Groups[4].Value}";
                string tier = m.Groups[5].Value switch
                {
                    "0" => "dlss-performance",
                    "1" => "dlss-balanced",
                    "2" => "dlss-quality",
                    "3" => "dlss-ultra-performance",
                    "4" => "dlss-ultra-quality",
                    "5" => "dlss-dlaa",
                    _ => "dlss",
                };
                _detectedUpscaler = tier;
            }
        }
        else if (text.Contains("max_render=", StringComparison.OrdinalIgnoreCase))
        {
            var m = FidelityFxContextRegex().Match(text);
            if (m.Success)
            {
                string tech = m.Groups[1].Value.Trim().ToLowerInvariant();
                if (_detectedUpscaler.Length == 0 || _detectedUpscaler is "dlss" or "fsr" or "xess")
                {
                    if (tech.Contains("dlss")) _detectedUpscaler = "dlss";
                    else if (tech.Contains("fsr")) _detectedUpscaler = "fsr";
                    else if (tech.Contains("xess")) _detectedUpscaler = "xess";
                }
                if (_detectedRenderResolution.Length == 0)
                    _detectedRenderResolution = $"{m.Groups[3].Value}x{m.Groups[4].Value}";
                if (_detectedOutputResolution.Length == 0)
                    _detectedOutputResolution = $"{m.Groups[5].Value}x{m.Groups[6].Value}";
                if (m.Groups[2].Success)
                    _detectedHdrState = m.Groups[2].Value.Equals("true", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            }
        }

        // larp_gpu::rt 精确输出光追实际开启状态
        if (text.Contains("host ray tracing:", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Contains("host ray tracing: on", StringComparison.OrdinalIgnoreCase))
                _detectedRayTracing = "on";
            else if (text.Contains("host ray tracing: off", StringComparison.OrdinalIgnoreCase))
                _detectedRayTracing = "off";
        }

        // larp_gpu::frame 精确输出游戏请求的帧间隔（如 interval=16.667ms -> 60fps）
        if (text.Contains("asked by the title interval=", StringComparison.OrdinalIgnoreCase))
        {
            var intervalMatch = FrameIntervalRegex().Match(text);
            if (intervalMatch.Success
                && double.TryParse(intervalMatch.Groups[1].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double intervalMs)
                && intervalMs is >= 2.5 and <= 100.0)
            {
                int cap = (int)Math.Round(1000.0 / intervalMs);
                if (cap is >= 15 and <= 360)
                    _detectedFpsCap = cap;
            }
        }

        // larp 局内菜单实时切换帧生成：settings menu: frame_generator ... -> dlss / fsr / off
        if (text.Contains("frame_generator", StringComparison.OrdinalIgnoreCase) && text.Contains("->", StringComparison.Ordinal))
        {
            var fgMenuMatch = MenuFrameGenRegex().Match(text);
            if (fgMenuMatch.Success)
            {
                string targetFg = fgMenuMatch.Groups[1].Value.Trim().ToLowerInvariant();
                if (targetFg is "off" or "none" or "0" or "false")
                    _detectedFrameGenType = string.Empty;
                else if (targetFg.Contains("dlss"))
                    _detectedFrameGenType = "dlss";
                else if (targetFg.Contains("fsr"))
                    _detectedFrameGenType = "fsr";
            }
        }

        // larp 系端口每 5 秒打印 "<N> draws/frame" 和 "(<M> being made)"：
        // 少于 500 draws 代表加载/菜单/黑屏，>= 500 代表真正进入 3D 世界；> 50 being made 代表仍在后台预编译管线。
        if (text.Contains("draws/frame", StringComparison.OrdinalIgnoreCase))
        {
            var drawMatch = DrawsPerFrameRegex().Match(text);
            if (drawMatch.Success && int.TryParse(drawMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int draws))
            {
                _inWorld = draws >= 500;
                _hasDrawCountSignal = true;
            }

            var pipeMatch = PipelinesBeingMadeRegex().Match(text);
            if (pipeMatch.Success && int.TryParse(pipeMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int making))
                _pipelinesBeingMade = making;
            if (IsConfirmedInWorld)
                Interlocked.CompareExchange(ref _firstWorldTick, Environment.TickCount64, -1);
        }

        // larp_gpu::host 每 5 秒和 larp_gpu::sessionwatch 每分钟打印独立显存与共享内存占用（MB）
        if (text.Contains("the card's own in use", StringComparison.OrdinalIgnoreCase))
        {
            var vramMatch = SessionWatchVramRegex().Match(text);
            if (vramMatch.Success && int.TryParse(vramMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vramMb)
                && vramMb > _detectedPeakVramMb && vramMb <= 262_144)
            {
                _detectedPeakVramMb = vramMb;
            }

            var sharedMatch = SharedVramRegex().Match(text);
            if (sharedMatch.Success && int.TryParse(sharedMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sharedMb)
                && sharedMb > _detectedPeakSharedVramMb && sharedMb <= 524_288)
            {
                _detectedPeakSharedVramMb = sharedMb;
            }
        }

        if (Volatile.Read(ref _vramSignal) != 2)
            ObserveStreamRefusals(text);

        // larp_gpu::sessionwatch 每分钟打印光线追踪池和帧生成池大小（MB）。
        if (text.Contains("session watch", StringComparison.OrdinalIgnoreCase))
        {
            if (_detectedRayTracing.Length == 0)
            {
                var rtMatch = SessionWatchRtRegex().Match(text);
                if (rtMatch.Success && int.TryParse(rtMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rtMb) && rtMb > 0)
                    _detectedRayTracing = "on";
            }

            if (_detectedFrameGenType.Length == 0)
            {
                var fgMatch = SessionWatchFgRegex().Match(text);
                if (fgMatch.Success && int.TryParse(fgMatch.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fgMb) && fgMb > 0)
                    _detectedFrameGenType = "lossless"; // 端口自报帧生成池存在，且日志帧率仍为原帧率，按不除倍率的原生帧率口径处理
            }
        }
    }

    private void ObserveStreamRefusals(string text)
    {
        // cardmem reports the whole sampling window and, on level changes, two
        // cumulative counters. The bare "refused" field is only the latest frame.
        Match counts;
        if (text.Contains("card memory summary", StringComparison.OrdinalIgnoreCase)
            && text.Contains("window_refused", StringComparison.OrdinalIgnoreCase))
            counts = WindowRefusalsRegex().Match(text);
        else if (text.Contains("streaming pressure: far streamed textures", StringComparison.OrdinalIgnoreCase)
            && text.Contains("_refused_total", StringComparison.OrdinalIgnoreCase))
            counts = TotalRefusalsRegex().Match(text);
        else if (text.Contains("streamed memory:", StringComparison.OrdinalIgnoreCase)
            && text.Contains("refusal", StringComparison.OrdinalIgnoreCase))
            // The pager also logs allocator setup and host commit failures under
            // this prefix. Neither is a measurement of streaming pressure.
            counts = StreamedRefusalsRegex().Match(text);
        else
            return;

        ulong space = 0;
        if (!counts.Success || !ulong.TryParse(counts.Groups[1].ValueSpan, NumberStyles.None,
                CultureInfo.InvariantCulture, out ulong budgetOrWindow)
            || (counts.Groups[2].Success && !ulong.TryParse(counts.Groups[2].ValueSpan,
                NumberStyles.None, CultureInfo.InvariantCulture, out space)))
        {
            _invalidVramSignal = true;
            return;
        }
        if (budgetOrWindow > 0 || space > 0) Interlocked.Exchange(ref _vramSignal, 2);
        else Interlocked.CompareExchange(ref _vramSignal, 1, 0);
    }

    private void ObserveErrorHints(string text)
    {
        if (text.Length < 6 || text.Contains("draws/frame", StringComparison.OrdinalIgnoreCase)
            || text.Contains("session watch", StringComparison.OrdinalIgnoreCase)
            || text.Contains("0 errors", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no error", StringComparison.OrdinalIgnoreCase))
            return;

        if (!ErrorLineHintRegex().IsMatch(text))
            return;

        string cleaned = LauncherBenchmarkCollector.SanitizeErrorSummary(text);
        if (cleaned.Length > 0)
            _detectedErrorSummary = cleaned.Length > 300 ? cleaned[..300] : cleaned;
    }

    [GeneratedRegex(@"\b(?:panic|fatal|error:|dxgi_error_[a-z0-9_]+|vk_error_[a-z0-9_]+|access violation|out of memory|device lost|device hung|assertion failed|unhandled exception|failed to (?:open|load|create|init|compile|allocate)|file not found|missing required)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLineHintRegex();

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"render=(\d{3,5})x(\d{3,5})\s+output=(\d{3,5})x(\d{3,5})\s+perf_quality=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DlssFeatureMadeRegex();

    [GeneratedRegex(@"upscaler=""([^""]+)"".*?(?:hdr=(true|false).*?)?max_render=(\d{3,5})x(\d{3,5})\s+max_upscale=(\d{3,5})x(\d{3,5})", RegexOptions.IgnoreCase)]
    private static partial Regex FidelityFxContextRegex();

    [GeneratedRegex(@"interval=(\d{1,3}(?:\.\d{1,3})?)ms\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrameIntervalRegex();

    [GeneratedRegex(@"frame_generator\b.*?->\s*([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MenuFrameGenRegex();

    [GeneratedRegex(@"\bframe_rate\s*[:=]?\s*(\d{2,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrameRateCapRegex();

    [GeneratedRegex(@"\b(\d{1,6})\s+draws/frame\b", RegexOptions.IgnoreCase)]
    private static partial Regex DrawsPerFrameRegex();

    [GeneratedRegex(@"\((\d{1,7})\s+being made\)", RegexOptions.IgnoreCase)]
    private static partial Regex PipelinesBeingMadeRegex();

    [GeneratedRegex(@"\bthe card about\s+(\d{1,3}(?:\.\d{1,2})?)\s*%\s+busy\b", RegexOptions.IgnoreCase)]
    private static partial Regex GpuBusyRegex();

    [GeneratedRegex(@"\b99th(?:\s+percentile)?\s+(\d{1,4}(?:\.\d{1,2})?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PresentP99Regex();

    [GeneratedRegex(@"\btimes between presents over\s+(\d{1,9})\s+frames:.*\btotal interval\s+(\d{1,15})\s*us\b", RegexOptions.IgnoreCase)]
    private static partial Regex PresentIntervalRegex();

    [GeneratedRegex(@"the card's own in use\s+(\d{1,6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SessionWatchVramRegex();

    [GeneratedRegex(@"shared with the card in use\s+(\d{1,6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SharedVramRegex();

    [GeneratedRegex(@"\bwindow_refused\s*=\s*([0-9]+)(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowRefusalsRegex();

    [GeneratedRegex(@"\bbudget_refused_total\s*=\s*([0-9]+)\s+space_refused_total\s*=\s*([0-9]+)(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TotalRefusalsRegex();

    [GeneratedRegex(@"\bstreamed memory:\s*([0-9]+)\s+refusals?\b" +
        @"(?:\s+of\s+[0-9]+(?:\.[0-9]+)? MB in all for the title's budget and ([0-9]+) of " +
        @"[0-9]+(?:\.[0-9]+)? MB for room in the arena\b|(?!\s+of\b))", RegexOptions.IgnoreCase)]
    private static partial Regex StreamedRefusalsRegex();

    [GeneratedRegex(@"(?:光线追踪|ray\s*tracing)\s+(\d{1,6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SessionWatchRtRegex();

    [GeneratedRegex(@"(?:帧生成|frame\s*gen(?:eration)?)\s+(\d{1,6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SessionWatchFgRegex();

    internal static bool TryExtractFps(string text, out double fps)
    {
        fps = 0;
        // Check only mandatory literals. A line without FPS can still carry
        // frame timing, graphics, crash or activity gate signals.
        if (text.Contains("fps", StringComparison.OrdinalIgnoreCase))
        {
            var m = FpsSuffixRegex().Match(text);
            if (!m.Success)
                m = FpsPrefixRegex().Match(text);
            if (m.Success && double.TryParse(m.Groups[1].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                && v >= 1.0 && v <= 500.0)
            {
                fps = v;
                return true;
            }
        }

        if (!text.Contains("frame", StringComparison.OrdinalIgnoreCase) ||
            !text.Contains("ms", StringComparison.OrdinalIgnoreCase))
            return false;
        var fm = FrameTimeRegex().Match(text);
        if (fm.Success)
        {
            var msText = fm.Groups[1].Success ? fm.Groups[1].ValueSpan : fm.Groups[2].ValueSpan;
            if (double.TryParse(msText, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)
                && ms >= 2.0 && ms <= 1000.0)
            {
                fps = 1000.0 / ms;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Parses the larp "times between presents over N frames: ... total interval U us" report.
    /// Only this explicit frame-count + microsecond-total format is accepted as an average FPS
    /// fallback; shorter lines without a total interval and unit are ignored.
    /// </summary>
    internal static bool TryExtractIntervalFps(string text, out double fps)
    {
        fps = 0;
        if (!text.Contains("times between presents", StringComparison.OrdinalIgnoreCase))
            return false;
        var match = PresentIntervalRegex().Match(text);
        if (!match.Success)
            return false;
        if (!long.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out long frames)
            || !long.TryParse(match.Groups[2].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds)
            || frames <= 0 || microseconds <= 0)
        {
            return false;
        }
        double value = frames * 1_000_000.0 / microseconds;
        if (!double.IsFinite(value) || value < 1.0 || value > 500.0)
            return false;
        fps = value;
        return true;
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

/// <summary>
/// 玩家实际游玩门控：零注入、零全局钩子，通过轮询前台游戏窗口期间的键盘与 XInput 手柄按键上升沿，
/// 在玩家首次于 5 秒内输入至少 3 次按键/手柄操作后才开启性能帧率采样，直到游戏结束。
/// 这样管线预编译、着色器预热、挂机等待等阶段不会污染实测帧率；一旦触发即停止轮询，零游戏期开销。
/// </summary>
internal sealed class PlayerActivityGate : IDisposable
{
    private const int DefaultRequiredInputs = 4;
    private const int DefaultWindowMs = 6000;
    private const int WasdHoldMs = 800;
    private const int PadStickHoldMs = 600;
    private const int InWorldAutoArmMs = 20_000;
    private const int CursorMoveThresholdPx = 32;
    private const long CursorInputCooldownMs = 300;
    private const int PollIntervalMs = 100;
    private const int ForegroundPollIntervalMs = 500;
    private const short StickDeadzone = 12000;
    private const byte TriggerThreshold = 40;

    // 监听常用游戏操控键：WASD、方向键、空格、Shift、E/F 以及鼠标左右键，兼顾键鼠与非 WASD 操控习惯。
    private static readonly int[] WatchedVirtualKeys =
    [
        0x57, 0x41, 0x53, 0x44, // W, A, S, D
        0x20, 0x10, 0x45, 0x46, // Space, Shift, E, F
        0x25, 0x26, 0x27, 0x28, // Left, Up, Right, Down
        0x01, 0x02,             // Mouse Left, Right
    ];

    private readonly int _gamePid;
    private readonly long _rootStartTicks;
    private readonly int _requiredInputs;
    private readonly int _windowMs;
    private readonly Func<bool>? _isConfirmedInWorld;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _worker;
    private readonly ActivityGateState _state;
    internal ForegroundContinuity Foreground { get; } = new();
    private bool _disposed;

    public bool IsActive => _state.IsArmed;
    public bool SawForeground => _state.SawForeground;
    public bool IsGameForeground => Foreground.Read().Pid > 0;
    public int ActiveGameplaySeconds => _state.ActiveSeconds;

    private PlayerActivityGate(int gamePid, int requiredInputs, int windowMs, Func<bool>? isConfirmedInWorld)
    {
        _gamePid = gamePid;
        _rootStartTicks = ProcessOwnershipProbe.TryCaptureStartTicks(gamePid, out long rootStart)
            ? rootStart
            : 0;
        _requiredInputs = Math.Max(1, requiredInputs);
        _windowMs = Math.Max(1000, windowMs);
        _isConfirmedInWorld = isConfirmedInWorld;
        _state = new ActivityGateState(_requiredInputs, _windowMs, InWorldAutoArmMs);
        _worker = new Thread(PollLoop)
        {
            Name = "LauncherVI-StarScout-InputGate",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        _worker.Start();
    }

    internal static PlayerActivityGate? Start(
        int gamePid,
        int requiredInputs = DefaultRequiredInputs,
        int windowMs = DefaultWindowMs,
        Func<bool>? isConfirmedInWorld = null) =>
        gamePid > 0 ? new PlayerActivityGate(gamePid, requiredInputs, windowMs, isConfirmedInWorld) : null;

    private void PollLoop()
    {
        bool[] prevKeys = new bool[WatchedVirtualKeys.Length];
        long[] keyHoldStartTick = new long[WatchedVirtualKeys.Length];
        long[] padStickHoldStartTick = new long[4];
        ushort[] prevPadButtons = new ushort[4];
        bool[] prevPadTriggers = new bool[4];
        bool xinput14Available = true;
        bool xinput910Available = true;
        bool hasLastCursor = false;
        POINT lastCursor = default;
        long lastCursorInputTick = 0;
        int cachedWindowPid = -1;
        ForegroundOwnership cachedOwnership = ForegroundOwnership.Unknown;
        long cachedProbeTick = 0;
        var processProbe = new ProcessOwnershipProbe(_gamePid, _rootStartTicks);

        ForegroundOwnership ProbeOwnership(long now, out int foregroundPid)
        {
            int windowPid = ProcessOwnershipProbe.ForegroundProcessId();
            if (windowPid <= 0)
            {
                cachedWindowPid = 0;
                cachedOwnership = ForegroundOwnership.Unknown;
                cachedProbeTick = 0;
                foregroundPid = 0;
                return ForegroundOwnership.Unknown;
            }
            if (windowPid == cachedWindowPid && now - cachedProbeTick < ForegroundPollIntervalMs)
            {
                foregroundPid = cachedOwnership is ForegroundOwnership.Game or ForegroundOwnership.OwnedChild
                    ? windowPid
                    : 0;
                return cachedOwnership;
            }
            var ownership = processProbe.Probe(windowPid);
            if (ProcessOwnershipProbe.ForegroundProcessId() != windowPid)
            {
                cachedWindowPid = 0;
                foregroundPid = 0;
                return ForegroundOwnership.Unknown;
            }
            cachedWindowPid = windowPid;
            cachedOwnership = ownership;
            cachedProbeTick = now;
            foregroundPid = ownership is ForegroundOwnership.Game or ForegroundOwnership.OwnedChild
                ? windowPid
                : 0;
            return ownership;
        }

        try
        {
            while (!_cts.IsCancellationRequested && !_state.IsArmed)
            {
                long now = Environment.TickCount64;
                var ownership = ProbeOwnership(now, out int foregroundPid);
                Foreground.Publish(foregroundPid);
                bool confirmedInWorld = _isConfirmedInWorld is not null && _isConfirmedInWorld();
                if (_state.Update(now, ownership, confirmedInWorld))
                {
                    LogGateArmed(_state.ArmReason);
                    break;
                }
                if (!_state.IsForeground)
                {
                    Array.Clear(prevKeys);
                    Array.Clear(keyHoldStartTick);
                    Array.Clear(padStickHoldStartTick);
                    Array.Clear(prevPadButtons);
                    Array.Clear(prevPadTriggers);
                    hasLastCursor = false;
                    if (_cts.Token.WaitHandle.WaitOne(PollIntervalMs))
                        break;
                    continue;
                }

                int newInputCount = 0;
                bool holdTrigger = false;
                bool padStickTrigger = false;

                // 1. 键盘与鼠标按键：6 秒内按下 4 次，或单次长按 ≥ 0.8 秒
                for (int i = 0; i < WatchedVirtualKeys.Length; i++)
                {
                    bool down = (GetAsyncKeyState(WatchedVirtualKeys[i]) & 0x8000) != 0;
                    if (down)
                    {
                        if (!prevKeys[i])
                        {
                            newInputCount++;
                            keyHoldStartTick[i] = now;
                        }
                        else if (i < 4 && keyHoldStartTick[i] > 0 && now - keyHoldStartTick[i] >= WasdHoldMs)
                        {
                            holdTrigger = true;
                        }
                    }
                    else
                    {
                        keyHoldStartTick[i] = 0;
                    }
                    prevKeys[i] = down;
                }

                // 2. 鼠标视角位移检测（仅在游戏处于前台时）
                if (GetCursorPos(out POINT cursor))
                {
                    if (hasLastCursor)
                    {
                        int dx = Math.Abs(cursor.X - lastCursor.X);
                        int dy = Math.Abs(cursor.Y - lastCursor.Y);
                        if ((dx >= CursorMoveThresholdPx || dy >= CursorMoveThresholdPx)
                            && now - lastCursorInputTick >= CursorInputCooldownMs)
                        {
                            newInputCount++;
                            lastCursorInputTick = now;
                            lastCursor = cursor;
                        }
                    }
                    else
                    {
                        lastCursor = cursor;
                        hasLastCursor = true;
                    }
                }

                // 3. XInput 手柄：摇杆长推 ≥ 0.6 秒，或按键/扳机上升沿计入操作
                if (xinput14Available || xinput910Available)
                {
                    for (uint slot = 0; slot < 4; slot++)
                    {
                        if (!TryReadXInput(slot, ref xinput14Available, ref xinput910Available, out XINPUT_STATE state))
                        {
                            padStickHoldStartTick[slot] = 0;
                            prevPadButtons[slot] = 0;
                            prevPadTriggers[slot] = false;
                            continue;
                        }

                        ushort buttons = state.Gamepad.wButtons;
                        if ((buttons & ~prevPadButtons[slot]) != 0)
                            newInputCount++;
                        prevPadButtons[slot] = buttons;

                        bool triggerDown = state.Gamepad.bLeftTrigger > TriggerThreshold
                                           || state.Gamepad.bRightTrigger > TriggerThreshold;
                        if (triggerDown && !prevPadTriggers[slot])
                            newInputCount++;
                        prevPadTriggers[slot] = triggerDown;

                        bool stickActive = Math.Abs((int)state.Gamepad.sThumbLX) > StickDeadzone
                                           || Math.Abs((int)state.Gamepad.sThumbLY) > StickDeadzone
                                           || Math.Abs((int)state.Gamepad.sThumbRX) > StickDeadzone
                                           || Math.Abs((int)state.Gamepad.sThumbRY) > StickDeadzone;
                        if (stickActive)
                        {
                            if (padStickHoldStartTick[slot] == 0)
                            {
                                padStickHoldStartTick[slot] = now;
                                newInputCount++;
                            }
                            else if (now - padStickHoldStartTick[slot] >= PadStickHoldMs)
                            {
                                padStickTrigger = true;
                            }
                        }
                        else
                        {
                            padStickHoldStartTick[slot] = 0;
                        }
                    }
                }

                if (_state.RecordInputs(now, newInputCount, holdTrigger || padStickTrigger))
                {
                    LogGateArmed(_state.ArmReason);
                    break;
                }

                if (_cts.Token.WaitHandle.WaitOne(PollIntervalMs))
                    break;
            }

            // 触发后切到超低频（500ms）监控游戏是否在前台，用于切屏暂停记帧和统计真实游玩时长。
            while (_state.IsArmed && !_cts.IsCancellationRequested)
            {
                if (_cts.Token.WaitHandle.WaitOne(ForegroundPollIntervalMs))
                    break;
                long now = Environment.TickCount64;
                var ownership = ProbeOwnership(now, out int foregroundPid);
                Foreground.Publish(foregroundPid);
                _state.Update(now, ownership, false);
            }
        }
        catch
        {
            // 输入检测失败不影响游戏运行
        }
        finally
        {
            Foreground.Publish(0);
        }
    }

    private void LogGateArmed(ActivityArmReason reason)
    {
        switch (reason)
        {
            case ActivityArmReason.ConfirmedInWorld:
                LauncherLog.Write("telemetry",
                    $"端口日志连续确认进入 3D 世界 ≥ {InWorldAutoArmMs / 1000} 秒，自动开始帧率性能采样");
                break;
            case ActivityArmReason.InputHold:
                LauncherLog.Write("telemetry",
                    "检测到玩家操作（按键/摇杆长按），正式开始帧率性能采样");
                break;
            case ActivityArmReason.Input:
                LauncherLog.Write("telemetry",
                    $"检测到玩家操作（{_windowMs / 1000} 秒内 {_requiredInputs} 次键鼠/手柄输入），正式开始帧率性能采样");
                break;
        }
    }

    private static bool TryReadXInput(uint slot, ref bool use14, ref bool use910, out XINPUT_STATE state)
    {
        state = default;
        if (use14)
        {
            try
            {
                return XInputGetState14(slot, out state) == 0;
            }
            catch (DllNotFoundException)
            {
                use14 = false;
            }
            catch
            {
                return false;
            }
        }
        if (use910)
        {
            try
            {
                return XInputGetState910(slot, out state) == 0;
            }
            catch (DllNotFoundException)
            {
                use910 = false;
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        bool workerStopped = false;
        try
        {
            if (_worker.IsAlive)
                workerStopped = _worker.Join(300);
        }
        catch { }
        // 线程还活着就别释放 CTS：它下一轮会访问 _cts.Token.WaitHandle，
        // 提前释放只会把「正常退出」变成 ObjectDisposedException —— 而后台线程上的
        // 未捕获异常会终止整个进程。没释放的 CTS 交给 GC（每个启动只建一个）。
        if (workerStopped)
            _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint dwUserIndex, out XINPUT_STATE pState);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint dwUserIndex, out XINPUT_STATE pState);
}
