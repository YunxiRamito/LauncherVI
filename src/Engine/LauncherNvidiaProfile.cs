using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Principal;

namespace LauncherVI.Engine;

internal enum NvidiaProfileStatus
{
    NotApplicable,
    Unsupported,
    Applied,
    NeedsApply,
    Error,
}

internal enum NvidiaProfileProtocol
{
    None,
    /// <summary>VODKA 与 larpcity/larp 新版分支的无连字符子命令：<c>nvprofile</c>。</summary>
    NvProfile,
    /// <summary>gamingwithhomie/larp 分支的带连字符子命令：<c>nv-profile --lang en / --mb N</c>。</summary>
    NvProfileHyphen,
}

internal readonly record struct NvidiaProfileProbeResult(
    NvidiaProfileStatus Status,
    NvidiaProfileProtocol Protocol,
    int TargetMiB,
    string Detail);

internal readonly record struct NvidiaProfileApplyResult(
    bool Applied,
    bool Canceled,
    string Detail);

/// <summary>
/// NVIDIA 驱动着色器堆配置（防 0x887A0005 设备重置）的双协议探测与一键 UAC 提权应用器。
/// 兼容 VODKA / larpcity 系的 <c>nvprofile</c>（退出码 0=已配置, 2=需管理员, 3=非 NVIDIA）
/// 以及 larp 系的 <c>nv-profile --lang en / --mb &lt;MiB&gt;</c>。
/// </summary>
internal static class LauncherNvidiaProfile
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ApplyTimeout = TimeSpan.FromSeconds(60);

    private static bool SupportsNvProfileRepo(string? repo)
    {
        string trimmed = repo?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return false;
        string name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        return name.Equals("Beer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Suspect", StringComparison.OrdinalIgnoreCase)
            || name.Equals("VIvidia", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Darner", StringComparison.OrdinalIgnoreCase)
            || name.Equals("yukibare", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanProbeBeforeLaunch(string? repo, string exe, IReadOnlyList<string> args)
    {
        // Yukibare 0.0.4 and 0.0.6 use "play" as their launch verb.
        bool play = args is ["play", ..]
            && string.Equals(repo?.Trim(), "naixue2233/yukibare", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(exe), "yukibare.exe", StringComparison.OrdinalIgnoreCase);
        return (play || args.Contains("run", StringComparer.Ordinal)) && IsCandidatePort(repo, exe);
    }

    internal static bool IsCandidatePort(string? repo, string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return false;
        // Desktop Nerr, EngineHook, Coroq and Clancy don't implement nvprofile or nv-profile.
        string fileName = Path.GetFileName(exe);
        string trimmedRepo = repo?.Trim() ?? string.Empty;
        string repoName = trimmedRepo[(trimmedRepo.LastIndexOf('/') + 1)..];
        if (string.Equals(fileName, "Nerr.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "enginehook.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "coroq-engine.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "WingVIn.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "clancy.exe", StringComparison.OrdinalIgnoreCase)
            || LauncherPortRegistry.IsEngineHook(repo)
            || repoName.Equals("coroq", StringComparison.OrdinalIgnoreCase)
            || repoName.Equals("clancy-larp", StringComparison.OrdinalIgnoreCase))
            return false;
        if (LauncherPortRegistry.IsLarpFamily(repo) || SupportsNvProfileRepo(repo))
            return true;
        if (LauncherLarpLaunch.IsPackage(exe) || LauncherLarpLaunch.IsVodkaPackage(exe))
            return true;
        if (string.Equals(fileName, "beer.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "suspect-classic.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "victory-suspect.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "victory.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "victory-amd.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "darner.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "yukibare.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        string? dir = Path.GetDirectoryName(exe);
        return !string.IsNullOrEmpty(dir) && Directory.Exists(Path.Combine(dir, "shader-replace"));
    }

    internal static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsDeviceRemovedCrash(int exitCode, LauncherLarpLaunch.Failure failures, string? detail)
    {
        if (unchecked((uint)exitCode) is 0x887A0005 or 0x887A0006 or 0x887A0007)
            return true;
        if (failures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost))
            return true;
        if (string.IsNullOrEmpty(detail))
            return false;
        return detail.Contains("0x887A0005", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("0x887A0006", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("DXGI_ERROR_DEVICE_REMOVED", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("DXGI_ERROR_DEVICE_HUNG", StringComparison.OrdinalIgnoreCase);
    }

    internal static int ResolveTargetMiB(IReadOnlyList<GpuAdapter> adapters)
    {
        GpuAdapter? nvidia = adapters
            .Where(a => string.Equals(a.Vendor, "Nvidia", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.DedicatedMemoryMiB)
            .FirstOrDefault();
        if (nvidia is null)
            return 0;
        int computed = LauncherLarpLaunch.ShaderHeapMiB(nvidia);
        return computed > 0 ? computed : 1024;
    }

    internal static NvidiaProfileProbeResult? ClassifyNvProfileOutput(int exitCode, string output, int targetMiB)
    {
        string text = (output ?? string.Empty).Trim();
        if (LooksLikeClapParseError(text))
            return null;

        if (exitCode == 0)
            return new(NvidiaProfileStatus.Applied, NvidiaProfileProtocol.NvProfile, targetMiB, text);
        if (exitCode == 2)
        {
            bool looksLikeNvProfile = text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                || text.Contains("administrator", StringComparison.OrdinalIgnoreCase)
                || text.Contains("shader heap", StringComparison.OrdinalIgnoreCase)
                || text.Contains("管理员", StringComparison.Ordinal)
                || text.Contains("着色器堆", StringComparison.Ordinal);
            if (looksLikeNvProfile)
                return new(NvidiaProfileStatus.NeedsApply, NvidiaProfileProtocol.NvProfile, targetMiB, text);
            return null;
        }
        if (exitCode == 3)
            return new(NvidiaProfileStatus.NotApplicable, NvidiaProfileProtocol.NvProfile, targetMiB, text);
        return null;
    }

    internal static NvidiaProfileProbeResult ClassifyHyphenProfileOutput(int exitCode, string output, int targetMiB)
    {
        string text = (output ?? string.Empty).Trim();
        if (exitCode != 0 || LooksLikeClapParseError(text))
            return new(NvidiaProfileStatus.Unsupported, NvidiaProfileProtocol.None, targetMiB, text);

        if (text.Contains("shader heap not set", StringComparison.OrdinalIgnoreCase))
            return new(NvidiaProfileStatus.NeedsApply, NvidiaProfileProtocol.NvProfileHyphen, targetMiB, text);

        if (text.Contains("shader heap", StringComparison.OrdinalIgnoreCase)
            || text.Contains("MiB", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already", StringComparison.OrdinalIgnoreCase)
            || text.Contains("0x001abc0f", StringComparison.OrdinalIgnoreCase))
            return new(NvidiaProfileStatus.Applied, NvidiaProfileProtocol.NvProfileHyphen, targetMiB, text);

        return new(NvidiaProfileStatus.Unsupported, NvidiaProfileProtocol.None, targetMiB, text);
    }

    private static bool LooksLikeClapParseError(string text) =>
        text.Contains("unrecognized subcommand", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Usage:", StringComparison.OrdinalIgnoreCase);

    internal static Task<NvidiaProfileProbeResult> ProbeAsync(string? repo, string exe, string workdir,
        IReadOnlyList<GpuAdapter>? adapters, CancellationToken cancellation) =>
        Task.Run(() => ProbeCoreAsync(repo, exe, workdir, adapters, cancellation), cancellation);

    private static async Task<NvidiaProfileProbeResult> ProbeCoreAsync(string? repo, string exe, string workdir,
        IReadOnlyList<GpuAdapter>? adapters, CancellationToken cancellation)
    {
        var list = adapters ?? LauncherGpuInventory.Detect();
        if (!LauncherGpuInventory.HasVendor("Nvidia", list))
            return new(NvidiaProfileStatus.NotApplicable, NvidiaProfileProtocol.None, 0, "No NVIDIA GPU detected");
        if (!IsCandidatePort(repo, exe))
            return new(NvidiaProfileStatus.NotApplicable, NvidiaProfileProtocol.None, 0, "Port does not use Larp/VODKA shader heap profile");

        int targetMiB = ResolveTargetMiB(list);
        string cwd = string.IsNullOrWhiteSpace(workdir) ? (Path.GetDirectoryName(exe) ?? string.Empty) : workdir;

        // 1) 先探 VODKA / larpcity 新版分支的 `nvprofile`
        var nvResult = await RunProcessAsync(exe, ["nvprofile"], ProbeTimeout, cwd, cancellation)
            .ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (ClassifyNvProfileOutput(nvResult.ExitCode, nvResult.Output, targetMiB) is { } parsed)
            return parsed;

        // 2) 回退到 gamingwithhomie/larp 的 `nv-profile --lang en`
        var hyphenResult = await RunProcessAsync(exe, ["nv-profile", "--lang", "en"], ProbeTimeout, cwd, cancellation)
            .ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return ClassifyHyphenProfileOutput(hyphenResult.ExitCode, hyphenResult.Output, targetMiB);
    }

    internal static async Task<NvidiaProfileApplyResult> ApplyAsync(string? repo, string exe, string workdir,
        NvidiaProfileProtocol protocol, int targetMiB, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe) || protocol == NvidiaProfileProtocol.None)
            return new(false, false, "Unsupported executable or protocol.");

        string cwd = string.IsNullOrWhiteSpace(workdir) ? (Path.GetDirectoryName(exe) ?? string.Empty) : workdir;
        int effectiveMiB = targetMiB > 0 ? targetMiB : 1024;
        string[] args = protocol == NvidiaProfileProtocol.NvProfile
            ? ["nvprofile"]
            : ["nv-profile", "--mb", effectiveMiB.ToString(CultureInfo.InvariantCulture)];

        if (IsCurrentProcessElevated())
        {
            var direct = await RunProcessAsync(exe, args, ProbeTimeout, cwd, cancellation).ConfigureAwait(false);
            if (direct.Ok)
                return new(true, false, direct.Output.Trim());
            return new(false, false, $"exit {direct.ExitCode}: {direct.Output.Trim()}");
        }

        string argLine = protocol == NvidiaProfileProtocol.NvProfile
            ? "nvprofile"
            : $"nv-profile --mb {effectiveMiB.ToString(CultureInfo.InvariantCulture)}";

        Process? elevated = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = argLine,
                WorkingDirectory = cwd,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            elevated = Process.Start(psi);
            if (elevated is null)
                return new(false, false, "Could not start elevated process.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(ApplyTimeout);
            // 严禁在 WinUI [STAThread] 上同步进入 Process.WaitForExitAsync / HasExited：
            // .NET 的 ProcessManager.HasExited 会经 WaitHandle.WaitOne(0) 进入 combase!CoWaitForMultipleHandles
            // 泵送 Win32 消息并重入 XAML 帧 Tick，触发 Microsoft.UI.Xaml.dll 0xC000027B (E_UNEXPECTED)。
            await Task.Run(() => elevated.WaitForExitAsync(timeout.Token), timeout.Token).ConfigureAwait(false);
            int code = elevated.ExitCode;
            if (code == 0)
            {
                var recheck = await ProbeAsync(repo, exe, cwd, adapters: null, cancellation).ConfigureAwait(false);
                if (recheck.Status == NvidiaProfileStatus.Applied)
                    return new(true, false, recheck.Detail);
                return new(true, false, "Applied (exit 0).");
            }
            return new(false, false, $"Elevated process exited with code {code}.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: 用户在 UAC 对话框点了「否」。
            return new(false, true, "Administrator elevation canceled by user.");
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new(false, false, error.Message);
        }
        finally
        {
            elevated?.Dispose();
        }
    }

    private readonly record struct ProcessRunOutcome(bool Ok, int ExitCode, string Output);

    private static Task<ProcessRunOutcome> RunProcessAsync(string exe, IReadOnlyList<string> args,
        TimeSpan timeout, string workdir, CancellationToken cancellation) =>
        Task.Run(() => RunProcessCoreAsync(exe, args, timeout, workdir, cancellation), cancellation);

    private static async Task<ProcessRunOutcome> RunProcessCoreAsync(string exe, IReadOnlyList<string> args,
        TimeSpan timeout, string workdir, CancellationToken cancellation)
    {
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = workdir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            process = Process.Start(psi);
            if (process is null)
                return new(false, -1, "Could not start process.");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(timeout);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            string combined = string.IsNullOrWhiteSpace(stderr)
                ? stdout
                : (string.IsNullOrWhiteSpace(stdout) ? stderr : stdout + "\n" + stderr);
            return new(process.ExitCode == 0, process.ExitCode, combined);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            return new(false, -1, "Timed out.");
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return new(false, -1, error.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }
}
