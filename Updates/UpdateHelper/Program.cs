using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Updates;
using Microsoft.Win32.SafeHandles;

bool isRequestMode = args.Length == 6
    && args[0] == "--request" && args[2] == "--parent-pid" && args[4] == "--parent-start-utc-ticks";
bool isRollbackMode = (args.Length == 6 || (args.Length == 8 && args[6] == "--reason"))
    && args[0] == "--rollback-pending" && args[2] == "--parent-pid" && args[4] == "--parent-start-utc-ticks";
if ((!isRequestMode && !isRollbackMode)
    || !int.TryParse(args[3], out int parentPid) || parentPid <= 0
    || !long.TryParse(args[5], out long parentTicks) || parentTicks <= 0)
    return 64;

string? rollbackReason = isRollbackMode && args.Length == 8 ? args[7] : null;
string requestFile;
string? transaction = null;
string? transactionRoot = null;
string? staging = null;
string? stagingRoot = null;
string? helperLogPath = null;
FileStream? transactionLock = null;
FileStream? stagingLock = null;
FileStream? installLock = null;
int exitCode;

void Log(string message)
{
    string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [pid={Environment.ProcessId}] {message}";
    if (helperLogPath is null) return;
    try
    {
        var info = new FileInfo(helperLogPath);
        if (info.Exists && info.Length > 512 * 1024)
        {
            string archive = helperLogPath + ".old";
            File.Move(helperLogPath, archive, overwrite: true);
        }
        File.AppendAllText(helperLogPath, line + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
    {
        // Diagnostic logging must never break or mask the update transaction.
    }
}

try
{
    if (isRollbackMode)
    {
        string pendingFile = Path.GetFullPath(args[1]);
        UpdateWatchdog.ValidatePendingFileLocation(pendingFile, out string rollbackRuntimeRoot, out string rollbackParentDir);
        helperLogPath = Path.Combine(rollbackRuntimeRoot, UpdateWatchdog.UpdateHelperLogFileName);
        Log($"=== UpdateHelper started (mode=rollback-pending, parentPid={parentPid}, reason='{UpdateWatchdog.RedactSensitiveText(rollbackReason ?? "post-update-crash-watchdog")}') ===");

        string rollbackStagingExe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the update helper executable.");
        rollbackStagingExe = Path.GetFullPath(rollbackStagingExe);
        if (Path.GetFileName(rollbackStagingExe) != UpdateHelperStaging.HelperExecutableFileName)
        {
            Log("Abort(64): rollback helper exe name mismatch.");
            return 64;
        }
        staging = Path.GetDirectoryName(rollbackStagingExe);
        if (staging is null || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(staging), @"\Ahelper-[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            Log("Abort(64): rollback staging dir invalid.");
            return 64;
        }
        stagingRoot = Path.GetDirectoryName(staging);
        if (stagingRoot is null || Path.GetFileName(stagingRoot) != "staging"
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(stagingRoot), rollbackRuntimeRoot))
        {
            Log("Abort(64): rollback stagingRoot mismatch.");
            return 64;
        }
        UpdateInstallTransaction.EnsureNoReparsePoints(rollbackStagingExe);
        UpdateInstallTransaction.EnsureNoReparsePoints(staging);
        stagingLock = UpdateHelperStaging.OpenActiveLock(staging);
        UpdateHelperStaging.TryCleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(10));

        // 串行化并发回滚请求（避免多个 UpdateHelper 实例同时恢复同一安装目录互相锁死 DLL/XBF）。
        string rollbackLockPath = Path.Combine(rollbackParentDir, UpdateInstallTransaction.LockFileName);
        UpdateInstallTransaction.EnsureNoReparsePoints(rollbackLockPath);
        using FileStream? rollbackInstallLock = AcquireInstallLockWithWait(rollbackLockPath, TimeSpan.FromSeconds(30), Log);
        if (rollbackInstallLock is null)
        {
            Log("Another update/rollback transaction is still active after 30s; exiting cleanly.");
            return 0;
        }
        if (!File.Exists(pendingFile))
        {
            Log("Pending rollback already completed by another helper instance; exiting cleanly.");
            return 0;
        }

        PendingUpdateRecord pendingRecord = UpdateWatchdog.ReadPendingUpdateFile(pendingFile);
        UpdateWatchdog.ValidateBackupDirectory(pendingRecord.BackupDirectory, rollbackParentDir);
        string rollbackInstall = UpdateWatchdog.ResolveInstallDirectoryForPending(pendingRecord, rollbackRuntimeRoot, rollbackParentDir);
        string rollbackExe = Path.Combine(rollbackInstall, "LauncherVI.exe");
        UpdateInstallTransaction.EnsureNoReparsePoints(rollbackInstall);
        UpdateInstallTransaction.EnsureNoReparsePoints(rollbackExe);

        // Wait briefly for the crashing/exiting parent LauncherVI process to exit before restoring files.
        Process? rollbackParent = null;
        try { rollbackParent = Process.GetProcessById(parentPid); }
        catch (ArgumentException)
        {
            Log($"Parent process pid={parentPid} already exited; proceeding with pending rollback.");
        }

        if (rollbackParent is not null)
        {
            using (rollbackParent)
            {
                try
                {
                    using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    bool exited = await UpdateParentProcess.WaitForExitAsync(rollbackParent, parentTicks, rollbackExe, exitTimeout.Token);
                    Log(exited
                        ? $"Parent process pid={parentPid} exited cleanly."
                        : $"Parent process pid={parentPid} identity changed (original process already exited); continuing.");
                }
                catch (OperationCanceledException)
                {
                    Log($"Timed out waiting 15s for parent pid={parentPid}; attempting best-effort termination.");
                    try
                    {
                        if (!rollbackParent.HasExited
                            && rollbackParent.StartTime.ToUniversalTime().Ticks == parentTicks
                            && UpdateParentProcess.TryGetProcessImagePath(rollbackParent) is { } img
                            && StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(img), Path.GetFullPath(rollbackExe)))
                        {
                            rollbackParent.Kill(entireProcessTree: true);
                            using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            await rollbackParent.WaitForExitAsync(killWait.Token);
                        }
                    }
                    catch (Exception killErr) when (killErr is InvalidOperationException or Win32Exception or OperationCanceledException)
                    {
                        Log($"Best-effort parent termination ended with {killErr.GetType().Name}: {killErr.Message}");
                    }
                }
            }
            // Brief grace window for Windows kernel SEC_IMAGE teardown before file replacement.
            await Task.Delay(150);
        }

        // 确保同安装目录下没有其他抢跑/残留的 LauncherVI.exe 进程占用 DLL。
        await TerminateSiblingLaunchersAsync(rollbackInstall, excludePid: null, Log);

        PendingRollbackResult result = UpdateWatchdog.ExecutePendingRollback(pendingFile, rollbackInstallLock, rollbackReason, Log);
        string restoredExe = Path.Combine(result.InstallDirectory, "LauncherVI.exe");
        UpdateInstallTransaction.EnsureNoReparsePoints(restoredExe);
        string? restoredVersion = File.Exists(restoredExe) ? FileVersionInfo.GetVersionInfo(restoredExe).FileVersion : null;
        Log($"Pending rollback restored installation (from={result.FromVersion}, to={result.ToVersion}, onDiskVersion={restoredVersion ?? "(missing)"}).");

        if (!string.Equals(Environment.GetEnvironmentVariable("LAUNCHER_VI_NO_RELAUNCH"), "1", StringComparison.Ordinal)
            && File.Exists(restoredExe))
        {
            using Process? relaunched = Process.Start(new ProcessStartInfo(restoredExe)
            {
                UseShellExecute = false,
                WorkingDirectory = result.InstallDirectory,
            });
            Log(relaunched is not null
                ? $"Relaunched restored LauncherVI.exe (pid={relaunched.Id}, version={restoredVersion ?? result.ToVersion})."
                : "Warning: restored LauncherVI.exe did not return a process handle on relaunch.");
        }
        else
        {
            Log("Skipped relaunch of restored LauncherVI.exe (disabled by environment or executable missing).");
        }

        exitCode = 0;
        Log("UpdateHelper pending rollback completed successfully (exitCode=0).");
        return exitCode;
    }

    requestFile = Path.GetFullPath(args[1]);
    if (Path.GetFileName(requestFile) != "request.dpapi") return 64;
    transaction = Path.GetDirectoryName(requestFile);
    if (transaction is null || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(transaction), @"\Atx-[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 64;
    transactionRoot = Path.GetDirectoryName(transaction);
    if (transactionRoot is null || Path.GetFileName(transactionRoot) != "transactions") return 64;
    string? runtimeRootFromRequest = Path.GetDirectoryName(transactionRoot);
    if (runtimeRootFromRequest is null || Path.GetFileName(runtimeRootFromRequest) != ".launchervi-update-runtime") return 64;
    UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRootFromRequest);
    UpdateInstallTransaction.EnsureNoReparsePoints(transactionRoot);
    UpdateInstallTransaction.EnsureNoReparsePoints(transaction);
    UpdateInstallTransaction.EnsureNoReparsePoints(requestFile);
    helperLogPath = Path.Combine(runtimeRootFromRequest, "update-helper.log");
    Log($"=== UpdateHelper started (parentPid={parentPid}) ===");
    transactionLock = UpdateHelperStaging.OpenActiveLock(transaction);
    UpdateHelperStaging.TryCleanupStale(Path.Combine(runtimeRootFromRequest, "staging"), "helper-", TimeSpan.FromMinutes(10));
    UpdateHelperStaging.TryCleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(10));

    byte[] protectedBytes = await File.ReadAllBytesAsync(requestFile);
    UpdateHelperRequest handoff = UpdateHelperProtocol.Unprotect(protectedBytes);
    string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoff.InstallDirectory));
    string runtimeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(UpdateHelperStaging.GetRuntimeRoot(install)));
    if (!StringComparer.OrdinalIgnoreCase.Equals(runtimeRoot, runtimeRootFromRequest)) { Log("Abort(64): runtimeRoot mismatch."); return 64; }
    string expectedTransactionRoot = Path.Combine(runtimeRoot, "transactions");
    if (!StringComparer.OrdinalIgnoreCase.Equals(expectedTransactionRoot, transactionRoot)) { Log("Abort(64): transactionRoot mismatch."); return 64; }
    string stagingProcessPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the update helper executable.");
    stagingProcessPath = Path.GetFullPath(stagingProcessPath);
    if (Path.GetFileName(stagingProcessPath) != UpdateHelperStaging.HelperExecutableFileName) { Log("Abort(64): helper exe name mismatch."); return 64; }
    staging = Path.GetDirectoryName(stagingProcessPath);
    if (staging is null || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(staging), @"\Ahelper-[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) { Log("Abort(64): staging dir invalid."); return 64; }
    stagingRoot = Path.GetDirectoryName(staging);
    if (stagingRoot is null || Path.GetFileName(stagingRoot) != "staging") { Log("Abort(64): stagingRoot invalid."); return 64; }
    if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(stagingRoot), runtimeRoot)) { Log("Abort(64): stagingRoot parent mismatch."); return 64; }
    UpdateInstallTransaction.EnsureNoReparsePoints(stagingProcessPath);
    UpdateInstallTransaction.EnsureNoReparsePoints(staging);
    stagingLock = UpdateHelperStaging.OpenActiveLock(staging);

    string package = Path.GetFullPath(Path.Combine(transaction, handoff.PackageFile));
    string transactionPrefix = transaction + Path.DirectorySeparatorChar;
    if (!package.StartsWith(transactionPrefix, StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(package) != handoff.PackageFile) { Log("Abort(64): package path invalid."); return 64; }
    string parentExecutable = Path.Combine(install, "LauncherVI.exe");
    if (!Directory.Exists(install) || !File.Exists(parentExecutable)) { Log("Abort(64): install or LauncherVI.exe missing."); return 64; }
    UpdateInstallTransaction.EnsureNoReparsePoints(install);
    UpdateInstallTransaction.EnsureNoReparsePoints(parentExecutable);
    string installParent = Directory.GetParent(install)?.FullName
        ?? throw new InvalidOperationException("Install directory cannot be a volume root.");
    string installLockPath = Path.Combine(installParent, UpdateInstallTransaction.LockFileName);
    UpdateInstallTransaction.EnsureNoReparsePoints(installLockPath);
    installLock = AcquireInstallLockWithWait(installLockPath, TimeSpan.FromSeconds(30), Log);
    if (installLock is null)
    {
        Log("Another update/rollback transaction is still active after 30s; exiting cleanly.");
        return 0;
    }
    // 父进程可能已经退出了：启动器是「先 Process.Start(助手) 再 Close()」，助手这边
    // 光 dotnet 宿主启动就要一两百毫秒。以前这里直接 GetProcessById，父进程一没就抛
    // ArgumentException 回滚 —— 用户看到的就是「正在启动安装程序 → 程序消失 → 什么都没发生」。
    // 真正确认身份靠的是下面「磁盘上 exe 的 FileVersion == handoff.InstalledVersion」，
    // 所以父进程没了就跳过等待，继续往下走。
    Process? parent = null;
    try
    {
        parent = Process.GetProcessById(parentPid);
    }
    catch (ArgumentException)
    {
        const string alreadyExited = "Launcher VI update: the previous launcher process already exited; continuing with the on-disk version check.";
        Console.Error.WriteLine(alreadyExited);
        Log(alreadyExited);
    }

    if (parent is not null)
    {
        using (parent)
        {
            using var exit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            if (!await UpdateParentProcess.WaitForExitAsync(parent, parentTicks, parentExecutable, exit.Token))
            {
                Log($"Abort(64): parent process verification failed for pid={parentPid}.");
                return 64;
            }
            Log($"Previous launcher process (pid={parentPid}) exited.");
        }
    }

    string? oldFileVersion = FileVersionInfo.GetVersionInfo(parentExecutable).FileVersion;
    if (oldFileVersion is null || !UpdateVersion.IsValid(oldFileVersion) || oldFileVersion != handoff.InstalledVersion)
    {
        Log($"Abort(64): on-disk version '{oldFileVersion}' != handoff '{handoff.InstalledVersion}'.");
        return 64;
    }
    byte[] envelope = Convert.FromBase64String(handoff.ManifestBase64);
    Uri feed = new(handoff.FeedUri, UriKind.Absolute);
    using var updater = new UpdateFeedClient();
    UpdateRelease release = updater.VerifyConfiguredEnvelope(envelope, feed);
    // 清单里的 version 可能是发布标签（0.1.2-alpha.1）也可能是四段版本；Compare 只认四段，
    // 直接把标签喂进去会抛 ArgumentException，表现就是「更新下载失败：Versions must contain
    // exactly four Int32 components」。统一先归一。
    string releaseComparable = UpdateVersion.Comparable(release.Version);
    if (release.PackageFile != handoff.PackageFile
        || UpdateVersion.Compare(releaseComparable, handoff.InstalledVersion) <= 0)
    {
        Log($"Abort(64): release '{release.Version}' ({release.PackageFile}) invalid for '{handoff.InstalledVersion}'.");
        return 64;
    }

    // 自更新 zip 只带启动器自己的东西，运行时还是安装目录里那份。两者对不上就别往上覆盖：
    // 覆盖完只会得到一个起不来的安装（清单里的运行时版本比本机新/旧），走安装包才是对的答案。
    string installedRuntime = UpdateRuntimeIdentity.Capture(install);
    if (!UpdateRuntimeIdentity.Matches(installedRuntime, release.Runtime))
    {
        string runtimeMsg =
            $"Launcher VI update: this update targets runtime '{release.Runtime}' but the installation provides '{installedRuntime}'; "
            + "the full installer is required for this release.";
        Console.Error.WriteLine(runtimeMsg);
        Log("Abort(66): " + runtimeMsg);
        return 66;
    }

    UpdateInstallTransaction.EnsureNoReparsePoints(package);
    Log($"Verified manifest {handoff.InstalledVersion} -> {release.ComparableVersion} from {feed.Host}; runtime='{installedRuntime}'.");

    var preservedFiles = new Dictionary<string, byte[]>();
    string appearance = Path.Combine(install, "appearance.json");
    if (File.Exists(appearance))
    {
        UpdateInstallTransaction.EnsureNoReparsePoints(appearance);
        var info = new FileInfo(appearance);
        if (info.Length > 1024 * 1024) { Log("Abort(65): appearance.json exceeds 1 MiB."); return 65; }
        preservedFiles.Add("appearance.json", await File.ReadAllBytesAsync(appearance));
    }

    // 新 exe 的 FileVersion 是四段的，所以这里也要拿归一后的版本去比（标签清单同样适用）。
    // 退出时静默更新（Relaunch=false）不重新弹出启动器窗口，只校验新 exe 文件版本，
    // 并保留 pending-update.json 与回滚备份，交由下次启动观察期自动转正或回滚。
    await UpdateInstallTransaction.ApplyZipAsync(release, package, install,
        handoff.Relaunch
            ? (directory, token) => ConfirmNewVersionAsync(directory, release.ComparableVersion, token, Log)
            : (directory, _) => Task.FromResult(ConfirmNewVersionSilent(directory, release.ComparableVersion, Log)),
        CancellationToken.None, preservedFiles, Log, previousVersion: handoff.InstalledVersion,
        activeInstallLock: installLock);
    exitCode = 0;
    Log($"UpdateHelper completed successfully (exitCode=0, version={release.ComparableVersion}, relaunch={handoff.Relaunch}).");
}
catch (OperationCanceledException)
{
    Log("UpdateHelper canceled (exitCode=70).");
    exitCode = 70;
}
catch (Exception error)
{
    // 只打类型名根本没法排查（现场遇到过：只留下一个 ArgumentException）。消息和栈一起打，并写入 update-helper.log。
    string summary = "Launcher VI update failed; the previous installation was restored when possible: "
        + error.GetType().Name + ": " + error.Message;
    Console.Error.WriteLine(summary);
    Console.Error.WriteLine(error.ToString());
    Log(summary);
    Log(error.ToString());
    exitCode = 1;
}
finally
{
    stagingLock?.Dispose();
    transactionLock?.Dispose();
    installLock?.Dispose();
    if (transactionRoot is not null && transaction is not null)
        UpdateHelperStaging.CleanupAfterUse(transactionRoot, transaction, "tx-");
    if (stagingRoot is not null && staging is not null)
        UpdateHelperStaging.CleanupAfterUse(stagingRoot, staging, "helper-");
}
return exitCode;

static bool ConfirmNewVersionSilent(string install, string version, Action<string> log)
{
    string exe = Path.GetFullPath(Path.Combine(install, "LauncherVI.exe"));
    string? actualVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion;
    if (!StringComparer.Ordinal.Equals(actualVersion, version))
    {
        log($"ConfirmNewVersionSilent failed: on-disk FileVersion '{actualVersion}' != expected '{version}'.");
        return false;
    }
    log($"ConfirmNewVersionSilent succeeded (version={version}); awaiting next user launch for promotion.");
    return true;
}

static async Task<bool> ConfirmNewVersionAsync(string install, string version, CancellationToken cancellationToken, Action<string> log)
{
    string exe = Path.GetFullPath(Path.Combine(install, "LauncherVI.exe"));
    string? actualVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion;
    if (!StringComparer.Ordinal.Equals(actualVersion, version))
    {
        log($"ConfirmNewVersion failed: on-disk FileVersion '{actualVersion}' != expected '{version}'.");
        return false;
    }

    string pipeName = "LauncherVI-" + Guid.NewGuid().ToString("N");
    string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(40));

    // 先建好命名管道再拉起子进程，彻底消除服务端建管与子进程连接之间的竞态。
    await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);

    var sw = Stopwatch.StartNew();
    using Process child = Process.Start(new ProcessStartInfo(exe)
    {
        UseShellExecute = false,
        WorkingDirectory = install,
        ArgumentList = { "--launchervi-health-v1", pipeName, nonce, version },
    }) ?? throw new InvalidOperationException("Updated Launcher VI did not start.");
    log($"Launched new version pid={child.Id} version={version}; awaiting health pipe.");

    bool confirmed = false;
    try
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task connectTask = pipe.WaitForConnectionAsync(waitCts.Token);
        Task exitTask = child.WaitForExitAsync(waitCts.Token);
        Task winner = await Task.WhenAny(connectTask, exitTask);
        if (winner == exitTask)
        {
            await waitCts.CancelAsync();
            try { await connectTask; } catch (OperationCanceledException) { }
            int childExit = child.HasExited ? child.ExitCode : -1;
            log($"ConfirmNewVersion failed: child pid={child.Id} exited at +{sw.ElapsedMilliseconds}ms before pipe connect (exitCode=0x{childExit:X8}).");
            return false;
        }
        await connectTask;
        await waitCts.CancelAsync();
        try { await exitTask; } catch (OperationCanceledException) { }
        log($"Health pipe connected at +{sw.ElapsedMilliseconds}ms.");

        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientPid) || clientPid != child.Id)
        {
            log($"ConfirmNewVersion failed: GetNamedPipeClientProcessId mismatch (clientPid={clientPid}, expected={child.Id}, win32={Marshal.GetLastWin32Error()}).");
            return false;
        }

        // 用 QueryFullProcessImageNameW（PROCESS_QUERY_LIMITED_INFORMATION）校验映像路径，
        // 避免 child.MainModule 在子进程并发加载 DLL 时抛 Win32Exception (299 / ERROR_PARTIAL_COPY) 误杀健康进程。
        string? childImagePath = UpdateParentProcess.TryGetProcessImagePath(child);
        if (string.IsNullOrEmpty(childImagePath)
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(childImagePath), exe))
        {
            log($"ConfirmNewVersion failed: child image path '{childImagePath ?? "(null)"}' != expected '{exe}'.");
            return false;
        }

        byte[] bytes = await ReadLineAsync(pipe, 2048, timeout.Token);
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        JsonElement value = document.RootElement;
        if (value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["nonce", "processId", "protocol", "version"], StringComparer.Ordinal) is false)
        {
            log("ConfirmNewVersion failed: handshake JSON keys mismatch.");
            return false;
        }
        if (value.GetProperty("protocol").GetInt32() != 1 || value.GetProperty("processId").GetInt32() != child.Id
            || value.GetProperty("version").GetString() != version || value.GetProperty("nonce").GetString() != nonce)
        {
            log("ConfirmNewVersion failed: handshake JSON values mismatch.");
            return false;
        }

        await pipe.WriteAsync("READY\n"u8.ToArray(), timeout.Token);
        confirmed = true;
        try { await pipe.FlushAsync(timeout.Token); }
        catch (IOException) { /* 客户端已读到 READY\n 并关闭管道，不算失败。 */ }
        log($"ConfirmNewVersion succeeded at +{sw.ElapsedMilliseconds}ms (pid={child.Id}, version={version}).");
        return true;
    }
    catch (OperationCanceledException)
    {
        log($"ConfirmNewVersion timed out after +{sw.ElapsedMilliseconds}ms (childHasExited={child.HasExited}).");
        return false;
    }
    catch (Exception error) when (error is IOException or JsonException or Win32Exception or InvalidOperationException)
    {
        log($"ConfirmNewVersion failed at +{sw.ElapsedMilliseconds}ms ({error.GetType().Name}: {error.Message}, childHasExited={child.HasExited}).");
        return false;
    }
    finally
    {
        if (!confirmed)
        {
            if (!child.HasExited)
            {
                try
                {
                    log($"Terminating unconfirmed child pid={child.Id} before rollback.");
                    child.Kill(entireProcessTree: true);
                    using var killTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await child.WaitForExitAsync(killTimeout.Token);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or OperationCanceledException)
                {
                    log($"Child termination wait ended with {e.GetType().Name}: {e.Message}");
                }
            }
            // 给 Windows 内核回收刚终止进程的 SEC_IMAGE 映射留出短暂缓冲，再进入回滚覆盖。
            await Task.Delay(150);
            await TerminateSiblingLaunchersAsync(install, excludePid: null, log);
        }
    }
}

static FileStream? AcquireInstallLockWithWait(string lockPath, TimeSpan timeout, Action<string> log)
{
    var sw = Stopwatch.StartNew();
    while (true)
    {
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (sw.Elapsed >= timeout)
            {
                log($"Timed out waiting for install lock '{lockPath}': {error.Message}");
                return null;
            }
            Thread.Sleep(200);
        }
    }
}

static async Task TerminateSiblingLaunchersAsync(string installDirectory, int? excludePid, Action<string> log)
{
    string targetExe = Path.GetFullPath(Path.Combine(installDirectory, "LauncherVI.exe"));
    Process[] candidates;
    try { candidates = Process.GetProcessesByName("LauncherVI"); }
    catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return; }

    var killedAny = false;
    foreach (Process proc in candidates)
    {
        using (proc)
        {
            try
            {
                if (proc.Id == Environment.ProcessId || (excludePid.HasValue && proc.Id == excludePid.Value) || proc.HasExited)
                    continue;
                string? imagePath = UpdateParentProcess.TryGetProcessImagePath(proc);
                if (string.IsNullOrEmpty(imagePath)
                    || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(imagePath), targetExe))
                    continue;

                log($"Terminating lingering LauncherVI process pid={proc.Id} in '{installDirectory}' before rollback.");
                proc.Kill(entireProcessTree: true);
                killedAny = true;
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await proc.WaitForExitAsync(waitCts.Token);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or OperationCanceledException)
            {
                log($"Lingering process cleanup note: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    if (killedAny)
        await Task.Delay(150);
}

static async Task<byte[]> ReadLineAsync(Stream stream, int limit, CancellationToken cancellationToken)
{
    using var buffer = new MemoryStream();
    byte[] one = new byte[1];
    while (buffer.Length < limit)
    {
        int count = await stream.ReadAsync(one, cancellationToken);
        if (count == 0) throw new IOException("Health client closed before completing its message.");
        if (one[0] == (byte)'\n') return buffer.ToArray();
        if (one[0] is < 0x20 or > 0x7e) throw new IOException("Health handshake is not ASCII JSON.");
        buffer.WriteByte(one[0]);
    }
    throw new IOException("Health handshake exceeds its size limit.");
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
