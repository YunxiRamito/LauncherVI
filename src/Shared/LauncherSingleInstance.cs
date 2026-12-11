using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI;

/// <summary>
/// 把协议激活交给已经在运行的那个进程。
///
/// <see cref="LauncherProtocol.TryReturnToRunningWindow"/> 只能把窗口前置，无法告诉它
/// 「这次是 account 激活」。因此第二个进程会先把激活意图通过命名管道发过去，再退出；
/// 否则 <c>ramirinkovi://account</c> 会新开一个主窗口，而登录令牌是进程内静态字段，
/// 两个进程各持一份，同一账号出现两套互相覆盖的状态。
///
/// 管道名按可执行文件完整路径派生，同一台机器上的不同安装目录不会互相串线；
/// 服务端使用 <see cref="PipeOptions.CurrentUserOnly"/>，其它用户无法投递激活。
///
/// 一个命名互斥体把「谁拥有窗口」这件事定下来：只有拿到互斥体的进程才开窗口，
/// 没拿到的进程即使管道还没就绪也只会重试投递，不会再开第二个窗口。
/// </summary>
internal static class LauncherSingleInstance
{
    private const string PayloadPrefix = "activate ";
    private const int MaxPayloadBytes = 2048;
    private const int ConnectTimeoutMilliseconds = 500;
    private const int DefaultDeliveryBudgetMilliseconds = 6000;
    private const int RetryIntervalMilliseconds = 80;

    private static readonly string s_pipeName = BuildPipeName();
    private static Mutex? s_owner;

    internal static string PipeName => s_pipeName;

    /// <summary>
    /// 声明本进程是唯一的窗口宿主。返回 false 表示已有实例持有它（可能还在启动中）。
    /// </summary>
    internal static bool TryBecomeOwner()
    {
        if (s_owner is not null)
            return true;
        try
        {
            var mutex = new Mutex(initiallyOwned: true, PipeName + ".owner", out bool createdNew);
            if (createdNew)
            {
                AllowMediumIntegrityAccess(mutex.SafeWaitHandle);
                s_owner = mutex;
                return true;
            }
            // 已存在同名互斥体：如果上一个宿主是崩溃退出的，它会处于 abandoned 状态，
            // 这里能立刻拿到所有权；否则说明确实有实例在跑。
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (acquired)
            {
                AllowMediumIntegrityAccess(mutex.SafeWaitHandle);
                s_owner = mutex;
                return true;
            }
            mutex.Dispose();
            return false;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // 无法创建互斥体（受限环境）时退回「能开就开」，不因此拒绝启动。
            Trace.TraceWarning("Launcher instance mutex unavailable: {0}", error.Message);
            return true;
        }
    }

    private static string BuildPipeName()
    {
        string path = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LauncherVI.exe");
        string normalized = Path.GetFullPath(path).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "LauncherVI.Activation." + Convert.ToHexString(hash, 0, 8);
    }

    /// <summary>
    /// 通知已运行的实例切换激活目标。返回 false 表示在预算内没有送达（对端未确认），
    /// 调用方应记日志并退出，而不是再开一个窗口。
    /// </summary>
    internal static bool TrySendActivation(LauncherProtocolActivation activation,
        int budgetMilliseconds = DefaultDeliveryBudgetMilliseconds) =>
        TrySendRequest(new LauncherProtocolRequest(activation), budgetMilliseconds);

    internal static bool TrySendRequest(LauncherProtocolRequest request,
        int budgetMilliseconds = DefaultDeliveryBudgetMilliseconds)
    {
        byte[] payload = Encoding.ASCII.GetBytes(PayloadPrefix + SerializeRequest(request) + "\n");
        if (payload.Length >= MaxPayloadBytes)
            return false;
        long deadline = Environment.TickCount64 + Math.Max(RetryIntervalMilliseconds, budgetMilliseconds);
        string? lastError = null;
        while (true)
        {
            if (TrySendOnce(payload, out lastError))
                return true;
            // 对端可能仍在启动：管道服务端要等主窗口构造完才会创建。
            if (Environment.TickCount64 >= deadline)
            {
                if (!string.IsNullOrEmpty(lastError))
                    Engine.LauncherLog.Write("protocol", $"激活投递最后一次错误：{lastError}");
                return false;
            }
            Thread.Sleep(RetryIntervalMilliseconds);
        }
    }

    private static bool TrySendOnce(byte[] payload, out string? errorMessage)
    {
        errorMessage = null;
        bool acknowledged = false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", s_pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(ConnectTimeoutMilliseconds);

            // Grant foreground rights to the already-running primary instance while this
            // browser-spawned helper process still holds Windows foreground permission.
            _ = AllowSetForegroundWindow(AsfwAny);

            using var ioTimeoutCts = new CancellationTokenSource(ConnectTimeoutMilliseconds * 4);
            pipe.WriteAsync(payload.AsMemory(), ioTimeoutCts.Token).AsTask().GetAwaiter().GetResult();
            pipe.FlushAsync(ioTimeoutCts.Token).GetAwaiter().GetResult();

            // 等服务端确认：只前置窗口而没打开设置页时，用户会以为协议链接没生效。
            // Windows/.NET 8 下 NamedPipeClientStream.CanTimeout 为 false，设置 ReadTimeout 会直接抛
            // InvalidOperationException，因此必须通过 PipeOptions.Asynchronous + CancellationToken 控时。
            byte[] ack = new byte[3];
            int read = 0;
            while (read < ack.Length)
            {
                int count = pipe.ReadAsync(ack.AsMemory(read, ack.Length - read), ioTimeoutCts.Token)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                if (count <= 0)
                {
                    errorMessage = "EOF waiting for ACK";
                    return false;
                }
                read += count;
            }

            if (ack[0] == (byte)'O' && ack[1] == (byte)'K' && ack[2] == (byte)'\n')
            {
                acknowledged = true;
                return true;
            }

            errorMessage = $"Unexpected ACK: {Encoding.ASCII.GetString(ack)}";
            return false;
        }
        catch when (acknowledged)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            errorMessage = "TimeoutException: Timed out waiting for ACK";
            return false;
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException
                                          or Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            errorMessage = $"{error.GetType().Name}: {error.Message}";
            return false;
        }
    }

    /// <summary>
    /// 在拥有主窗口的进程里跑管道服务端。<paramref name="handler"/> 负责把激活投递到
    /// UI 线程，返回是否接受；只有接受时才向客户端回 OK。
    /// </summary>
    internal static Task RunServerAsync(Func<LauncherProtocolActivation, bool> handler,
        CancellationToken cancellation) =>
        RunServerAsync(req => handler(req.Activation), cancellation);

    internal static async Task RunServerAsync(Func<LauncherProtocolRequest, bool> handler,
        CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreateServerPipe(s_pipeName);
                await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                string? payload = await ReadPayloadAsync(pipe, cancellation).ConfigureAwait(false);
                bool accepted = TryParsePayload(payload, out var request) && handler(request);
                byte[] reply = accepted ? "OK\n"u8.ToArray() : "NO\n"u8.ToArray();
                await pipe.WriteAsync(reply, cancellation).ConfigureAwait(false);
                await pipe.FlushAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or InvalidOperationException or ObjectDisposedException)
            {
                // 客户端中途断开、或退出时管道被关闭；继续等下一个连接。
                Trace.TraceWarning("Launcher activation pipe: {0}", error.Message);
            }
        }
    }

    private static async Task<string?> ReadPayloadAsync(Stream stream, CancellationToken cancellation)
    {
        var buffer = new List<byte>(MaxPayloadBytes);
        byte[] one = new byte[1];
        while (buffer.Count < MaxPayloadBytes)
        {
            int count = await stream.ReadAsync(one, cancellation).ConfigureAwait(false);
            if (count == 0)
                return null;
            if (one[0] == (byte)'\n')
                return Encoding.ASCII.GetString(buffer.ToArray());
            if (one[0] is < 0x20 or > 0x7e)
                return null;
            buffer.Add(one[0]);
        }
        return null;
    }

    private static bool TryParsePayload(string? payload, out LauncherProtocolRequest request)
    {
        request = LauncherProtocolRequest.Open;
        if (payload is null || !payload.StartsWith(PayloadPrefix, StringComparison.Ordinal))
            return false;
        string body = payload[PayloadPrefix.Length..];
        if (body == "open")
        {
            request = LauncherProtocolRequest.Open;
            return true;
        }
        if (body == "account")
        {
            request = new LauncherProtocolRequest(LauncherProtocolActivation.Account);
            return true;
        }
        if (body.StartsWith("uri ", StringComparison.Ordinal))
            return LauncherProtocol.TryParseRequest(body[4..], out request);
        return false;
    }

    private static string SerializeRequest(LauncherProtocolRequest request)
    {
        if (request.Activation == LauncherProtocolActivation.Open)
            return "open";
        if (request.Activation == LauncherProtocolActivation.Account)
            return "account";
        string kind = request.Activation.ToString().ToLowerInvariant();
        string target = request.Target ?? string.Empty;
        var sb = new StringBuilder("uri ramirinkovi://").Append(kind).Append('/').Append(target);
        var query = new List<string>(3);
        if (!string.IsNullOrEmpty(request.Version))
            query.Add("version=" + Uri.EscapeDataString(request.Version));
        if (!string.IsNullOrEmpty(request.Build))
            query.Add("build=" + Uri.EscapeDataString(request.Build));
        if (!string.IsNullOrEmpty(request.Repo))
            query.Add("repo=" + Uri.EscapeDataString(request.Repo));
        if (query.Count > 0)
            sb.Append('?').Append(string.Join('&', query));
        return sb.ToString();
    }

    private const uint DaclSecurityInformation = 0x00000004;
    private const uint LabelSecurityInformation = 0x00000010;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;
    private const int SeKernelObject = 6;
    private const uint SddlRevision1 = 1;
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint AsfwAny = 0xFFFFFFFF;

    /// <summary>
    /// Creates the single-instance named pipe with an explicit current-user-only DACL and a
    /// Medium Mandatory Integrity Label (<c>S:(ML;;NW;;;ME)</c>) atomically at creation time,
    /// so a Medium-IL browser clicking <c>ramirinkovi://</c> can always wake an elevated (High-IL)
    /// launcher of the same user while blocking remote and other-user clients.
    /// </summary>
    private static NamedPipeServerStream CreateServerPipe(string pipeName)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            string? userSid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrEmpty(userSid))
            {
                string sddl = $"D:P(A;;GA;;;{userSid})S:(ML;;NW;;;ME)";
                if (ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SddlRevision1, out sd, out _))
                {
                    var sa = new SecurityAttributes
                    {
                        Length = Marshal.SizeOf<SecurityAttributes>(),
                        SecurityDescriptor = sd,
                        InheritHandle = 0,
                    };
                    var rawHandle = CreateNamedPipeW(
                        @"\\.\pipe\" + pipeName,
                        PipeAccessDuplex | FileFlagOverlapped | FileFlagFirstPipeInstance,
                        PipeRejectRemoteClients,
                        1,
                        4096,
                        4096,
                        0,
                        ref sa);
                    if (!rawHandle.IsInvalid)
                        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, rawHandle);
                    rawHandle.Dispose();
                }
            }
        }
        catch
        {
            // Fall back to managed stream below.
        }
        finally
        {
            if (sd != IntPtr.Zero)
                LocalFree(sd);
        }

        var fallback = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        AllowMediumIntegrityAccess(fallback.SafePipeHandle);
        return fallback;
    }

    /// <summary>
    /// Lowers the Mandatory Integrity Label (SACL) to Medium (ME) and separately updates the DACL
    /// to current-user-only when permitted (never combining both flags in one call, because handles
    /// without WRITE_DAC reject a combined call even when LABEL_SECURITY_INFORMATION succeeds).
    /// </summary>
    private static void AllowMediumIntegrityAccess(SafeHandle handle)
    {
        if (handle.IsInvalid)
            return;
        IntPtr sd = IntPtr.Zero;
        try
        {
            string? userSid = WindowsIdentity.GetCurrent().User?.Value;
            string sddl = string.IsNullOrEmpty(userSid)
                ? "S:(ML;;NW;;;ME)"
                : $"D:P(A;;GA;;;{userSid})S:(ML;;NW;;;ME)";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SddlRevision1, out sd, out _))
                return;

            if (GetSecurityDescriptorSacl(sd, out bool saclPresent, out IntPtr sacl, out _) && saclPresent)
            {
                _ = SetSecurityInfo(handle.DangerousGetHandle(), SeKernelObject, LabelSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
            }
            if (!string.IsNullOrEmpty(userSid) &&
                GetSecurityDescriptorDacl(sd, out bool daclPresent, out IntPtr dacl, out _) && daclPresent)
            {
                _ = SetSecurityInfo(handle.DangerousGetHandle(), SeKernelObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero);
            }
        }
        catch
        {
            // Never fail pipe/mutex startup if security descriptor adjustment is unavailable.
        }
        finally
        {
            if (sd != IntPtr.Zero)
                LocalFree(sd);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SecurityAttributes lpSecurityAttributes);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out IntPtr pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out IntPtr pSacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(
        IntPtr handle,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
