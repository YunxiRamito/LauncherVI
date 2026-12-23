using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRadio.Quick;

internal interface IBridgeLifetime
{
    Task<bool> ReleaseAsync();
}

/// <summary>Internal test. Only the reviewed Windows x64 helper is allowed to run.</summary>
internal static class BridgeProcess
{
    internal const string ServiceVersion = "0.1.0-test.2";
    private const string Digest = "0301489C02257CBBBC5986BFC992B4EF5CEAAAB99AA731B63E8164BC391FAB87";

    internal static IBetterRadioClient? Connect(string pluginRoot, string mode) =>
        Connect(pluginRoot, mode, out _);

    internal static IBetterRadioClient? Connect(string pluginRoot, string mode, out string failure)
    {
        failure = "helperUnavailable";
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            mode is not ("observe" or "offline" or "attached") || string.IsNullOrEmpty(pluginRoot) ||
            !Path.IsPathFullyQualified(pluginRoot) ||
            pluginRoot.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        // This lease survives a collectible plugin load context while its old helper is draining.
        Semaphore? lease = null;
        var pins = new Stack<SafeFileHandle>();
        try
        {
            lease = new Semaphore(1, 1, $@"Local\BetterRadio.LauncherVI.{Environment.ProcessId}");
            if (!lease.WaitOne(0))
            {
                lease.Dispose();
                lease = null;
                return null;
            }

            string bridge = Path.Combine(Path.GetFullPath(pluginRoot), "bridge");
            string exe = Path.Combine(bridge, "BetterRadio.Launcher.exe");
            // Pin each directory from root to leaf without delete sharing through CreateProcess.
            var path = new Stack<DirectoryInfo>();
            for (var d = new DirectoryInfo(bridge); d.Parent != null; d = d.Parent) path.Push(d);
            while (path.TryPop(out var directory))
            {
                var pin = Open(directory.FullName, directory: true);
                pins.Push(pin);
                if (!ValidateHandle(pin, ref failure)) return null;
            }

            using var file = Open(exe, directory: false);
            if (!ValidateHandle(file, ref failure)) return null;
            using var stream = new FileStream(file, FileAccess.Read);
            if (stream.Length != 5299200 || Convert.ToHexString(SHA256.HashData(stream)) != Digest)
            {
                failure = "helperInvalid";
                return null;
            }

            var connection = Start(exe, mode, lease);
            lease = null; // Connection owns the lease until the child has really exited.
            failure = "";
            return connection;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            System.ComponentModel.Win32Exception or WaitHandleCannotBeOpenedException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            while (pins.TryPop(out var pin)) pin.Dispose();
            if (lease != null) { lease.Release(); lease.Dispose(); }
        }
    }

    private static bool ValidateHandle(SafeFileHandle file, ref string failure)
    {
        if (file.IsInvalid)
        {
            if (Marshal.GetLastPInvokeError() is 2 or 3) failure = "helperMissing";
            return false;
        }
        if (!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return true;
        failure = "helperInvalid";
        return false;
    }

    private static SafeFileHandle Open(string path, bool directory) =>
        CreateFileW(path, directory ? 0x80u : 0x80000000u, directory ? FileShare.ReadWrite : FileShare.Read,
            IntPtr.Zero, FileMode.Open, 0x00200000u | (directory ? 0x02000000u : 0u), IntPtr.Zero);

    private static IBetterRadioClient Start(string exe, string mode, Semaphore lease)
    {
        var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? stdout = null, stderr = null;
        try
        {
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            stderr = new(PipeDirection.In, HandleInheritability.Inheritable);
            SafeProcessHandle process = Spawn(exe, mode, stdin, stdout, stderr);
            stdin.DisposeLocalCopyOfClientHandle();
            stdout.DisposeLocalCopyOfClientHandle();
            stderr.DisposeLocalCopyOfClientHandle();
            Task<bool> errors = DrainAsync(stderr, Task.CompletedTask);

            async Task<bool> ReleaseAsync(Task read)
            {
                using (lease)
                using (process)
                {
                    try
                    {
                        bool sentEof = true;
                        try { stdin.Dispose(); }
                        catch (IOException) { sentEof = false; }
                        bool drained = await DrainAsync(stdout, read).ConfigureAwait(false);
                        bool drainedErrors = await errors.ConfigureAwait(false);
                        // The caller owns its deadline. Keep the lease after a timeout, never kill
                        // a process that may still be completing an account write.
                        return WaitForSingleObject(process, uint.MaxValue) == 0 &&
                            GetExitCodeProcess(process, out uint code) && code == 0 && sentEof && drained && drainedErrors;
                    }
                    finally { lease.Release(); }
                }
            }
            return new BetterRadioIpcClient(stdout, stdin, mode, ReleaseAsync);
        }
        catch
        {
            stdin.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            throw;
        }
    }

    private static async Task<bool> DrainAsync(Stream stream, Task pending)
    {
        using (stream)
        {
            try
            {
                try { await pending.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
                return true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
        }
    }

    // Only the three anonymous pipe ends are inherited. No shell, console, command-line
    // data, launcher secrets, proxy credentials or .NET startup hooks are propagated.
    private static SafeProcessHandle Spawn(string exe, string mode, AnonymousPipeServerStream input,
        AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        var handles = new[] { input.ClientSafePipeHandle.DangerousGetHandle(),
            output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle() };
        string[] allowed = ["APPDATA", "LOCALAPPDATA", "SystemRoot", "TEMP", "TMP", "USERPROFILE"];
        string environment = string.Concat(allowed.Where(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)))
            .Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}\0")) + "\0";
        nint bytes = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
        nint list = Marshal.AllocHGlobal(bytes);
        nint values = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
        nint block = Marshal.StringToHGlobalUni(environment);
        bool initialized = false;
        try
        {
            Marshal.Copy(handles, 0, values, handles.Length);
            initialized = InitializeProcThreadAttributeList(list, 1, 0, ref bytes);
            const int handleList = 0x20002;
            if (!initialized || !UpdateProcThreadAttribute(list, 0, handleList, values,
                handles.Length * IntPtr.Size, 0, 0)) throw new System.ComponentModel.Win32Exception();
            var info = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, // STARTF_USESTDHANDLES
                Input = handles[0], Output = handles[1], Error = handles[2], Attributes = list
            };
            var args = new StringBuilder($"\"{exe}\" --ipc-v1 --{mode}");
            const int noWindow = 0x08000000, unicodeEnv = 0x400, extendedStartup = 0x80000;
            if (!CreateProcessW(exe, args, 0, 0, true, noWindow | unicodeEnv | extendedStartup,
                block, Path.GetDirectoryName(exe)!, ref info, out var child))
                throw new System.ComponentModel.Win32Exception();
            using var thread = new SafeWaitHandle(child.Thread, ownsHandle: true);
            return new SafeProcessHandle(child.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(block);
            Marshal.FreeHGlobal(values);
            Marshal.FreeHGlobal(list);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int Id, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attribute, nint value,
        nint size, nint previous, nint returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string file, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, int flags, nint environment, string directory, ref StartupInfoEx startup,
        out ProcessInfo process);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
