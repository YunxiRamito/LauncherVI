using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LauncherVI.Updates;

internal static class UpdateParentProcess
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>Call under the installation lock. A competing user launch takes priority.</summary>
    internal static bool IsImageInUse(string executable)
    {
        string target = Path.GetFullPath(executable);
        Process[] candidates;
        try { candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target)); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return true; }
        try
        {
            foreach (Process candidate in candidates)
            {
                try
                {
                    if (candidate.HasExited) continue;
                    string? image = TryGetProcessImagePath(candidate);
                    if (candidate.HasExited) continue;
                    if (image is null || StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(image), target))
                        return true;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or ArgumentException)
                {
                    // An inaccessible live instance cannot be proven safe to overwrite.
                    return true;
                }
            }
            return false;
        }
        finally
        {
            foreach (Process candidate in candidates) candidate.Dispose();
        }
    }

    internal static async Task<bool> WaitForExitAsync(Process parent, long startTicks, string executable, CancellationToken token)
    {
        try
        {
            if (parent.HasExited) return true;
            if (parent.StartTime.ToUniversalTime().Ticks != startTicks) return false;
            string? fileName = TryGetProcessImagePath(parent);
            if (fileName is null) return parent.HasExited;
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(fileName), executable)) return false;
            await parent.WaitForExitAsync(token);
            return true;
        }
        catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && parent.HasExited)
        {
            // Process metadata can disappear after lookup but before the executable is read.
            return true;
        }
    }

    /// <summary>
    /// 优先通过内核 API <c>QueryFullProcessImageNameW</c>（仅需 <c>PROCESS_QUERY_LIMITED_INFORMATION</c>）
    /// 读取进程映像路径：不读取目标进程的用户态 PEB 模块链，彻底避开 <see cref="Process.MainModule"/>
    /// 在目标进程并发加载 DLL（如 MediaPlayer / 插件 / Defender 扫描）时偶发抛出
    /// <c>Win32Exception (299 / ERROR_PARTIAL_COPY)</c> 或 <c>ERROR_ACCESS_DENIED</c> 的缺陷。
    /// </summary>
    internal static string? TryGetProcessImagePath(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            int pid;
            try { pid = process.Id; }
            catch (InvalidOperationException) { return null; }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (TryQueryFullProcessImageName(pid, out string? imagePath))
                    return imagePath;
                try
                {
                    if (process.HasExited) return null;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                    return null;
                }
                if (attempt < 4)
                    Thread.Sleep(25 * (attempt + 1));
            }
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static bool TryQueryFullProcessImageName(int processId, out string? path)
    {
        path = null;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, processId);
        if (handle == IntPtr.Zero)
            return false;
        try
        {
            int capacity = 512;
            while (capacity <= 32768)
            {
                char[] buffer = new char[capacity];
                int size = buffer.Length;
                if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                {
                    path = new string(buffer, 0, size);
                    return true;
                }
                if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                    return false;
                capacity *= 2;
            }
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
