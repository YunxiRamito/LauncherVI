using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;

namespace LauncherVI.Updates;

public sealed class UpdateHelperPathTooLongException : PathTooLongException
{
    internal UpdateHelperPathTooLongException(Win32Exception cause)
        : base($"Windows could not start the update helper at its current path (Win32 {cause.NativeErrorCode}).", cause) { }

    internal UpdateHelperPathTooLongException(Win32Exception cause, string message)
        : base(message, cause) { }
}

public sealed class UpdatePackageChangedException(string message) : IOException(message);

public static class UpdateHelperLauncher
{
    public static void CleanupPreviousRuns()
    {
        try
        {
            string executable = Environment.ProcessPath ?? string.Empty;
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(executable), "LauncherVI.exe")) return;
            executable = Path.GetFullPath(executable);
            string install = Path.GetDirectoryName(executable) ?? string.Empty;
            UpdateInstallTransaction.EnsureNoReparsePoints(executable);
            if (!File.Exists(executable) || install.Length == 0) return;
            string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
            string stagingRoot = Path.Combine(runtimeRoot, "staging");
            string transactionRoot = Path.Combine(runtimeRoot, "transactions");
            if (!Directory.Exists(runtimeRoot)) return;
            UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
            UpdateReclamation.Retry(install);
            UpdateHelperStaging.EnsureSameVolume(stagingRoot, transactionRoot);
            if (Directory.Exists(stagingRoot)) UpdateHelperStaging.TryCleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(1));
            if (Directory.Exists(transactionRoot)) UpdateHelperStaging.TryCleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(1));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or System.Security.SecurityException)
        {
            // Cleanup is best effort; the marker remains for the next startup/update attempt.
        }
    }

    /// <summary>
    /// An inert handoff. Hold both cleanup leases until a normal, idle shutdown commits it.
    /// Abandoning the object cannot start the helper or apply an update.
    /// </summary>
    public sealed class PreparedUpdate : IDisposable
    {
        private readonly ProcessStartInfo _start;
        private readonly string _transaction;
        private readonly FileStream _helperLock;
        private readonly FileStream _transactionLock;
        private int _consumed;

        internal PreparedUpdate(ProcessStartInfo start, string transaction, FileStream helperLock, FileStream transactionLock)
            => (_start, _transaction, _helperLock, _transactionLock) = (start, transaction, helperLock, transactionLock);

        public Process Start()
        {
            if (Interlocked.Exchange(ref _consumed, 1) != 0)
                throw new InvalidOperationException("This update has already been handed off or discarded.");

            try
            {
                // This may have been prepared hours ago. Refresh the cleanup grace period
                // before releasing the locks that the helper will claim on startup.
                UpdateInstallTransaction.EnsureNoReparsePoints(_start.FileName);
                UpdateInstallTransaction.EnsureNoReparsePoints(_transaction);
                Directory.SetLastWriteTimeUtc(_start.WorkingDirectory, DateTime.UtcNow);
                Directory.SetLastWriteTimeUtc(_transaction, DateTime.UtcNow);
            }
            finally
            {
                _helperLock.Dispose();
                _transactionLock.Dispose();
            }
            // Stale-slot reclamation handles an aborted launch. The caller retains the signed package.
            return StartHelper(_start) ?? throw new InvalidOperationException("Update Helper did not start.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _consumed, 1) != 0) return;
            _helperLock.Dispose();
            _transactionLock.Dispose();
            // Cleanup may touch hundreds of files. Interrupted cleanup is retried by CleanupPreviousRuns.
            _ = Task.Run(() =>
            {
                DiscardSlot(_transaction, "tx-");
                DiscardSlot(_start.WorkingDirectory, "helper-");
            });
        }

        private static void DiscardSlot(string slot, string prefix)
        {
            try { UpdateHelperStaging.CleanupAfterUse(Path.GetDirectoryName(slot)!, slot, prefix); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or ArgumentException or System.Security.SecurityException)
            {
                // A competing cleanup may already own the slot. Never remove an unrecognized directory.
            }
        }
    }

    public static async Task<Process> LaunchAsync(UpdateRelease release, string verifiedPackagePath, string installedVersion,
        CancellationToken cancellationToken = default, bool relaunchAfterUpdate = true)
    {
        using var handoff = await PrepareAsync(release, verifiedPackagePath, installedVersion,
            cancellationToken, relaunchAfterUpdate).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return handoff.Start();
    }

    public static async Task<PreparedUpdate> PrepareAsync(UpdateRelease release, string verifiedPackagePath, string installedVersion,
        CancellationToken cancellationToken, bool relaunchAfterUpdate)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!UpdateTrustConfiguration.Compiled.IsConfigured) throw new InvalidOperationException("The release has no approved embedded update trust profile.");
        // Keep the signed filename and original label. Compare their numeric equivalent as the helper does.
        if (!UpdateVersion.IsValid(installedVersion) || UpdateVersion.Compare(release.ComparableVersion, installedVersion) <= 0)
            throw new InvalidOperationException("The update must be newer than the installed four-part numeric version.");
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the running launcher executable.");
        string install = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(executable), "LauncherVI.exe"))
            throw new InvalidOperationException("Self-update may only target the dedicated LauncherVI.exe installation directory.");
        UpdateInstallTransaction.EnsureNoReparsePoints(executable);
        if (!File.Exists(Path.Combine(install, "LauncherVI.exe"))) throw new DirectoryNotFoundException("Dedicated Launcher VI installation was not found.");
        // Refuse before the launcher exits. ApplyZipAsync repeats this check under the installation lock.
        if (UpdateReclamation.PendingExists(install))
            throw new InvalidOperationException("An earlier update still needs recovery or promotion.");

        // 自更新 zip 不带运行时：本机运行时与清单要求的不一致时立刻停下，别把用户带到一个
        // 起不来的安装上。助手进程还会再查一次（它才是真正动手的那个）。
        string installedRuntime = UpdateRuntimeIdentity.Capture(install);
        if (!UpdateRuntimeIdentity.Matches(installedRuntime, release.Runtime) || !release.HasRequiredFonts(install))
            throw new UpdateRuntimeChangedException(installedRuntime, release.Runtime);

        string packageSource = Path.GetFullPath(verifiedPackagePath);
        UpdateInstallTransaction.EnsureNoReparsePoints(packageSource);
        FileInfo packageInfo = new(packageSource);
        if (!packageInfo.Exists || packageInfo.Length != release.SizeBytes)
            throw new UpdatePackageChangedException("The verified update package is missing or has an unexpected size.");
        string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
        string stagingRoot = Path.Combine(runtimeRoot, "staging");
        string transactionRoot = Path.Combine(runtimeRoot, "transactions");
        Directory.CreateDirectory(runtimeRoot);
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(transactionRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(stagingRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(transactionRoot);
        UpdateHelperStaging.EnsureSameVolume(stagingRoot, transactionRoot);
        UpdateHelperStaging.TryCleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(10));
        UpdateHelperStaging.TryCleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(10));
        UpdateHelperStaging.EnsureAvailableSpace(runtimeRoot,
            checked(packageInfo.Length + UpdateHelperStaging.FreeSpaceReserveBytes));

        UpdateHelperStaging? staged = null;
        string? transaction = null;
        FileStream? helperLock = null;
        FileStream? transactionLock = null;
        try
        {
            staged = await UpdateHelperStaging.CreateAsync(install, stagingRoot, packageInfo.Length, cancellationToken);
            helperLock = UpdateHelperStaging.OpenActiveLock(staged.DirectoryPath);
            transaction = UpdateHelperStaging.CreateUniqueDirectory(transactionRoot, "tx-");
            transactionLock = UpdateHelperStaging.CreateActiveLockFile(transaction);
            string package = Path.Combine(transaction, release.PackageFile);
            if (!StringComparer.Ordinal.Equals(Path.GetFileName(package), release.PackageFile))
                throw new InvalidDataException("The trusted package filename is unsafe.");
            await CopyFileAsync(packageSource, package, release, cancellationToken);

            using Process parent = Process.GetCurrentProcess();
            var request = new UpdateHelperRequest(1, install, installedVersion, release.FeedUri.AbsoluteUri,
                Convert.ToBase64String(release.ExportSignedManifest()), release.PackageFile,
                parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                relaunchAfterUpdate);
            string requestPath = Path.Combine(transaction, "request.dpapi");
            byte[] protectedRequest = UpdateHelperProtocol.Protect(request);
            await using (var output = new FileStream(requestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await output.WriteAsync(protectedRequest, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            var start = new ProcessStartInfo(staged.HelperExecutablePath)
            {
                UseShellExecute = false,
                WorkingDirectory = staged.DirectoryPath,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--request"); start.ArgumentList.Add(requestPath);
            start.ArgumentList.Add("--parent-pid"); start.ArgumentList.Add(request.ParentPid);
            start.ArgumentList.Add("--parent-start-utc-ticks"); start.ArgumentList.Add(request.ParentStartUtcTicks);
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedUpdate(start, transaction, helperLock, transactionLock);
        }
        catch
        {
            helperLock?.Dispose();
            transactionLock?.Dispose();
            if (transaction is not null) UpdateHelperStaging.CleanupAfterUse(transactionRoot, transaction, "tx-");
            if (staged is not null) UpdateHelperStaging.CleanupAfterUse(stagingRoot, staged.DirectoryPath, "helper-");
            throw;
        }
    }

    public static async Task<Process> LaunchPendingRollbackAsync(
        string installDirectory,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        UpdateInstallTransaction.EnsureNoReparsePoints(install);
        string pendingFile = UpdateWatchdog.GetPendingUpdatePath(install);
        UpdateWatchdog.ReadPendingUpdateFile(pendingFile);

        string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
        string stagingRoot = Path.Combine(runtimeRoot, "staging");
        Directory.CreateDirectory(runtimeRoot);
        Directory.CreateDirectory(stagingRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(stagingRoot);
        UpdateHelperStaging.TryCleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(10));

        UpdateHelperStaging? staged = null;
        try
        {
            staged = await UpdateHelperStaging.CreateAsync(install, stagingRoot, 0, cancellationToken).ConfigureAwait(false);
            ProcessStartInfo start = BuildPendingRollbackStartInfo(staged, pendingFile, reason);
            return StartHelper(start) ?? throw new InvalidOperationException("Update Helper rollback process did not start.");
        }
        catch
        {
            if (staged is not null)
                UpdateHelperStaging.CleanupAfterUse(stagingRoot, staged.DirectoryPath, "helper-");
            throw;
        }
    }

    /// <summary>
    /// Lightweight synchronous rollback launcher safe to invoke inside unhandled crash handlers
    /// without blocking on a UI <see cref="SynchronizationContext"/>. Never throws.
    /// </summary>
    public static bool TryLaunchPendingRollbackSync(string installDirectory, string? reason = null)
    {
        UpdateHelperStaging? staged = null;
        string? stagingRoot = null;
        try
        {
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            UpdateInstallTransaction.EnsureNoReparsePoints(install);
            string pendingFile = UpdateWatchdog.GetPendingUpdatePath(install);
            if (!File.Exists(pendingFile))
                return false;
            UpdateWatchdog.ReadPendingUpdateFile(pendingFile);

            string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
            stagingRoot = Path.Combine(runtimeRoot, "staging");
            Directory.CreateDirectory(runtimeRoot);
            Directory.CreateDirectory(stagingRoot);
            UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
            UpdateInstallTransaction.EnsureNoReparsePoints(stagingRoot);

            staged = UpdateHelperStaging.CreateSync(install, stagingRoot, 0);
            ProcessStartInfo start = BuildPendingRollbackStartInfo(staged, pendingFile, reason);
            using Process? proc = StartHelper(start);
            return proc is not null;
        }
        catch
        {
            if (staged is not null && stagingRoot is not null)
                UpdateHelperStaging.CleanupAfterUse(stagingRoot, staged.DirectoryPath, "helper-");
            return false;
        }
    }

    private static Process? StartHelper(ProcessStartInfo start)
    {
        // 先按原路径启动。部分 Windows 环境会对仍存在的长路径报找不到文件或目录。
        try { return Process.Start(start); }
        catch (Win32Exception error) when (IsLongHelperPathFailure(start.FileName, error.NativeErrorCode))
        {
            throw new UpdateHelperPathTooLongException(error);
        }
    }

    internal static bool IsLongHelperPathFailure(string executable, int nativeErrorCode) =>
        nativeErrorCode is 2 or 3 or 206 && executable.Length >= 260 && File.Exists(executable);

    private static ProcessStartInfo BuildPendingRollbackStartInfo(UpdateHelperStaging staged, string pendingFile, string? reason)
    {
        using Process parent = Process.GetCurrentProcess();
        string pid = parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string ticks = parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo(staged.HelperExecutablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = staged.DirectoryPath,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--rollback-pending");
        start.ArgumentList.Add(pendingFile);
        start.ArgumentList.Add("--parent-pid");
        start.ArgumentList.Add(pid);
        start.ArgumentList.Add("--parent-start-utc-ticks");
        start.ArgumentList.Add(ticks);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            string clean = UpdateWatchdog.RedactSensitiveText(reason).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Length > 384)
                clean = clean[..384];
            if (clean.Length > 0)
            {
                start.ArgumentList.Add("--reason");
                start.ArgumentList.Add(clean);
            }
        }
        return start;
    }

    internal static async Task CopyFileAsync(string sourcePath, string destinationPath, UpdateRelease release, CancellationToken cancellationToken)
    {
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using FileStream destination = new(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[131072];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied = checked(copied + read);
        }
        await destination.FlushAsync(cancellationToken);
        if (copied != source.Length || copied != release.SizeBytes
            || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
            throw new UpdatePackageChangedException("The verified update package changed while it was being staged.");
    }
}
