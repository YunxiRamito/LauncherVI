using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Engine;

internal enum MemoryCleanupResult { Disabled, Skipped, Completed, Declined, Unavailable, TimedOut }

internal enum MemoryHeadroomLevel { Healthy, Low, Critical }

internal readonly record struct SystemMemoryHeadroom(
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    ulong TotalPageFileBytes,
    ulong AvailablePageFileBytes)
{
    /// <summary>物理可用内存与可用提交上限中的较紧值，对应 VODKA/larp 并行编译节流阈值。</summary>
    internal ulong TightestBytes => AvailablePageFileBytes > 0
        ? Math.Min(AvailablePhysicalBytes, AvailablePageFileBytes)
        : AvailablePhysicalBytes;
}

/// <summary>One best-effort request at the game process boundary. Never elevate the game or its launch plan.</summary>
internal static class LauncherMemoryCleanup
{
    internal const string Switch = "--clean-system-memory";
    internal const int CommandTrimWorkingSets = 2;
    internal const int CommandPurgeStandbyList = 4;
    internal const ulong CriticalPhysicalBytes = 1UL << 30;
    internal const ulong LowPhysicalBytes = 2560UL << 20;
    internal const ulong CriticalCommitBytes = 2UL << 30;
    internal const ulong LowCommitBytes = 4UL << 30;
    private const int HelperSkipped = 3;
    private static string EventName(Guid ticket) => $@"Local\LauncherVI.Memory.{ticket:N}";

    /// <summary>读取当前物理可用内存与虚拟提交余量（只读查询，无需管理员权限）。</summary>
    internal static SystemMemoryHeadroom? ReadMemoryHeadroom()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
            return null;
        return new SystemMemoryHeadroom(status.TotalPhys, status.AvailPhys, status.TotalPageFile, status.AvailPageFile);
    }

    internal static MemoryHeadroomLevel EvaluateMemoryHeadroom(SystemMemoryHeadroom? sample)
    {
        if (sample is not { } mem || mem.TotalPhysicalBytes == 0)
            return MemoryHeadroomLevel.Healthy;
        bool hasCommit = mem.TotalPageFileBytes > 0;
        if (mem.AvailablePhysicalBytes < CriticalPhysicalBytes
            || (hasCommit && mem.AvailablePageFileBytes < CriticalCommitBytes))
            return MemoryHeadroomLevel.Critical;
        if (mem.AvailablePhysicalBytes < LowPhysicalBytes
            || (hasCommit && mem.AvailablePageFileBytes < LowCommitBytes))
            return MemoryHeadroomLevel.Low;
        return MemoryHeadroomLevel.Healthy;
    }

    internal static string FormatGiB(ulong bytes) =>
        (bytes / (double)(1UL << 30)).ToString("0.0", CultureInfo.InvariantCulture);

    // Trimming working sets cannot raise the commit limit. Keep the broader warning policy separate.
    private static bool NeedsCleanup(SystemMemoryHeadroom? sample) =>
        sample is { TotalPhysicalBytes: > 0, AvailablePhysicalBytes: < LowPhysicalBytes } mem
        && mem.AvailablePhysicalBytes <= mem.TotalPhysicalBytes;

    internal static async Task<MemoryCleanupResult> BeforeGameAsync(bool enabled, CancellationToken token,
        Func<CancellationToken, Task<int>>? start = null, Func<SystemMemoryHeadroom?>? readMemory = null,
        Action? onStarting = null)
    {
        token.ThrowIfCancellationRequested();
        if (!enabled) return MemoryCleanupResult.Disabled;
        var sample = (readMemory ?? ReadMemoryHeadroom)();
        token.ThrowIfCancellationRequested();
        if (!NeedsCleanup(sample)) return MemoryCleanupResult.Skipped;
        onStarting?.Invoke();
        token.ThrowIfCancellationRequested();
        MemoryCleanupResult result;
        try
        {
            int exit = start != null ? await start(token).ConfigureAwait(false)
                : await Task.Run(() => OperatingSystem.IsWindows()
                    ? RequestAsync(token) : Task.FromResult(-1), token).ConfigureAwait(false);
            result = exit switch
            {
                0 => MemoryCleanupResult.Completed,
                HelperSkipped => MemoryCleanupResult.Skipped,
                _ => MemoryCleanupResult.Unavailable,
            };
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Declining the UAC prompt cancels only this optional action.
            result = MemoryCleanupResult.Declined;
        }
        catch (TimeoutException) { result = MemoryCleanupResult.TimedOut; }
        catch (Exception) { result = MemoryCleanupResult.Unavailable; }
        token.ThrowIfCancellationRequested();
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RequestAsync(CancellationToken token)
    {
        string? host = Environment.ProcessPath;
        if (host is null || !string.Equals(Path.GetFileName(host), "LauncherVI.exe", StringComparison.OrdinalIgnoreCase))
            return -1;
        // If the launch was cancelled while consent.exe was open, late approval must do nothing.
        Guid ticket = Guid.NewGuid();
        using var gate = new EventWaitHandle(true, EventResetMode.AutoReset, EventName(ticket), out bool created);
        if (!created) return -1;
        using var stop = token.Register(() => gate.Reset());
        token.ThrowIfCancellationRequested();
        using var helper = Process.Start(new ProcessStartInfo
        {
            FileName = host, WorkingDirectory = AppContext.BaseDirectory,
            Arguments = $"{Switch} {ticket:N}", Verb = "runas", UseShellExecute = true,
        });
        if (helper == null) return -1;
        // Allow the user to decide at their pace. Bound only the helper, after the prompt.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await helper.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(); }
        return helper.ExitCode;
    }

    // Dispatched before single-instance, settings, plugins and XAML. Accept no paths, PIDs or commands.
    internal static int RunHelper(string[] args, Func<bool>? purge = null, Func<SystemMemoryHeadroom?>? readMemory = null)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 2 || args[0] != Switch ||
            !Guid.TryParseExact(args[1], "N", out var ticket) || ticket == Guid.Empty) return 2;
        try
        {
            using var gate = EventWaitHandle.OpenExisting(EventName(ticket));
            if (!gate.WaitOne(0)) return 2;
            // The user may have freed memory while the consent prompt was open.
            if (!NeedsCleanup((readMemory ?? ReadMemoryHeadroom)())) return HelperSkipped;
            return (purge?.Invoke() ?? CleanSystemMemory()) ? 0 : 1;
        }
        catch (Exception) { return 1; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        internal uint Count;
        internal uint Low;
        internal int High;
        internal uint Attributes;
    }

    internal static bool RunMemoryListCommands(Func<int, int> invoke)
    {
        int trimStatus = invoke(CommandTrimWorkingSets);
        int purgeStatus = invoke(CommandPurgeStandbyList);
        return trimStatus >= 0 && purgeStatus >= 0;
    }

    [SupportedOSPlatform("windows")]
    private static bool CleanSystemMemory()
    {
        const uint AdjustPrivileges = 0x20, Enabled = 2;
        if (!OpenProcessToken(new IntPtr(-1), AdjustPrivileges, out var token)) return false;
        using (token)
        {
            if (!LookupPrivilegeValueW(null, "SeProfileSingleProcessPrivilege", out long luid)) return false;
            var privilege = new TokenPrivileges
            {
                Count = 1, Low = unchecked((uint)luid), High = (int)(luid >> 32), Attributes = Enabled,
            };
            if (!AdjustTokenPrivileges(token, false, ref privilege, 0, IntPtr.Zero, IntPtr.Zero) ||
                Marshal.GetLastPInvokeError() != 0) return false;
            // Trim system-wide process working sets first, then purge the full standby list.
            const int SystemMemoryListInformation = 80;
            return RunMemoryListCommands(command =>
            {
                int cmd = command;
                return NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int));
            });
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        internal uint Length;
        internal uint MemoryLoad;
        internal ulong TotalPhys;
        internal ulong AvailPhys;
        internal ulong TotalPageFile;
        internal ulong AvailPageFile;
        internal ulong TotalVirtual;
        internal ulong AvailVirtual;
        internal ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges state, int size, IntPtr previous, IntPtr required);
    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int informationClass, ref int command, int length);
}
