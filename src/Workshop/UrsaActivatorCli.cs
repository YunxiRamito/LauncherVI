using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Calls the vendor's official Ursa activator in its non-interactive JSON mode.
/// The launcher never reconstructs HWID data, invokes a shell, or stores a card
/// or activation token. The command is injected in tests through <see cref="ProcessRunner"/>.
/// </summary>
internal static class UrsaActivatorCli
{
    internal enum State
    {
        Activated,
        NotActivated,
        InvalidArguments,
        NetworkUnavailable,
        BusinessRejected,
        WriteFailed,
        Failed,
        Missing,
        Unsupported,
        CacheOnly,
    }

    // Deliberately do not use a positional record. Its generated ToString could
    // disclose a vendor response if a future field is added by mistake.
    internal sealed class Result
    {
        internal State Status { get; init; }
        internal string? ErrorCode { get; init; }
        internal string? Message { get; init; }
        internal string? RescueCode { get; init; }
        internal bool Activated { get; init; }
        internal bool CacheSaved { get; init; }
    }

    internal readonly record struct CliProcessResult(int ExitCode, string Output, string Error)
    {
        public override string ToString() => $"Ursa CLI exit {ExitCode}";
    }

    internal delegate Task<CliProcessResult> ProcessRunner(string fileName, IEnumerable<string> arguments,
        TimeSpan timeout, string? workingDirectory, CancellationToken cancellation);


    private const int MaxOutputBytes = 16 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly Regex RescuePattern = new(@"\AURSA-[A-Z0-9]{4}-[A-Z0-9]{4}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TokenPattern = new(@"\AURSATOK-[A-Z0-9]{16,160}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // The GUI-only 0.6.0 helper opens a window even for --status. Never launch
    // an unknown executable to discover its capabilities. 0.6.1 and r7 share this CLI.
    internal static bool SupportsSilent(string digest) =>
        string.Equals(digest, "c5b7420e8ee2b76748980462caf74eeb80aed33c384aa4d3db7867aa77f32f2a",
            StringComparison.OrdinalIgnoreCase);

    internal static bool ValidRescueCode(string? value) =>
        value is not null && RescuePattern.IsMatch(value.Trim().ToUpperInvariant());

    internal static bool ValidActivationToken(string? value) =>
        value is not null && TokenPattern.IsMatch(value.Trim().ToUpperInvariant());

    internal static Task<Result> CheckStatusAsync(string activator, string gameDirectory,
        CancellationToken cancellation = default, ProcessRunner? runner = null, bool syncCache = true) =>
        ExecuteAsync(activator, gameDirectory, syncCache
            ? ["--status", "--game-dir", gameDirectory, "--sync-cache", "--silent", "--json"]
            : ["--status", "--game-dir", gameDirectory, "--silent", "--json"],
            cancellation, mode: "status", runner);

    internal static Task<Result> PrintRescueCodeAsync(string activator, string gameDirectory,
        CancellationToken cancellation = default, ProcessRunner? runner = null) =>
        ExecuteAsync(activator, gameDirectory, ["--print-rescue-code", "--silent", "--json"],
            cancellation, mode: "print_rescue_code", runner);

    internal static Task<Result> ActivateAsync(string activator, string gameDirectory, string activationToken,
        CancellationToken cancellation = default, ProcessRunner? runner = null)
    {
        if (!ValidActivationToken(activationToken))
            return Task.FromResult(new Result { Status = State.InvalidArguments, ErrorCode = "ERR_INVALID_TOKEN_FORMAT" });
        return ExecuteAsync(activator, gameDirectory,
            ["--activate", "--token", activationToken.Trim().ToUpperInvariant(), "--game-dir", gameDirectory,
                "--silent", "--json"], cancellation, mode: "activate", runner);
    }

    private static async Task<Result> ExecuteAsync(string activator, string gameDirectory,
        IReadOnlyList<string> arguments, CancellationToken cancellation, string mode, ProcessRunner? runner)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!TryValidateTarget(activator, gameDirectory, out string executable, out string root))
            return new Result { Status = State.InvalidArguments, ErrorCode = "ERR_INVALID_GAME_DIR" };

        DirectoryInfo? receiptDirectory = null;
        try
        {
            using var file = runner is null ? File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (file is not null)
            {
                var digest = await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false);
                if (!SupportsSilent(Convert.ToHexString(digest))) return new Result { Status = State.Unsupported };
                cancellation.ThrowIfCancellationRequested();
            }

            receiptDirectory = TryCreateReceiptDirectory();
            string? receipt = receiptDirectory is null ? null : Path.Combine(receiptDirectory.FullName, "result.json");
            if (receipt is not null) arguments = [.. arguments, "--out", receipt];
            var process = runner is null
                ? await RunProcessAsync(executable, arguments, root, cancellation).ConfigureAwait(false)
                : await runner(executable, arguments, CommandTimeout, root, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            string stdout = Encoding.UTF8.GetByteCount(process.Output) <= MaxOutputBytes ? process.Output : string.Empty;
            string? response = receipt is not null && process.ExitCode >= 0
                ? await ReadReceiptAsync(receipt, cancellation).ConfigureAwait(false) : null;
            // Missing file means stdout-only. A present but invalid file must never
            // be replaced with a second answer that could trigger a device claim.
            Result? parsed = Parse(response ?? stdout, mode, process.ExitCode);
            if (parsed is not null && response is not null && stdout.TrimStart().StartsWith('{'))
            {
                Result? other = Parse(stdout, mode, process.ExitCode);
                if (other is null || parsed.Status != other.Status || parsed.RescueCode != other.RescueCode ||
                    parsed.CacheSaved != other.CacheSaved) return new Result { Status = State.Failed };
            }
            return parsed ?? new Result
            {
                Status = process.ExitCode == 3 ? State.NetworkUnavailable :
                    process.ExitCode == 4 ? State.BusinessRejected :
                    process.ExitCode == 5 ? State.WriteFailed : State.Failed,
                ErrorCode = process.ExitCode < 0 ? "ERR_NETWORK_UNREACHABLE" : null,
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new Result { Status = State.Missing };
        }
        finally
        {
            if (receiptDirectory is not null) RemoveReceiptDirectory(receiptDirectory);
        }
    }

    // The vendor creates the file atomically, so allocate a fresh directory, not
    // an existing file. Never fall back to writing device data in a shared folder.
    private static DirectoryInfo? TryCreateReceiptDirectory()
    {
        try
        {
            string temp = Path.GetTempPath();
            if (!OperatingSystem.IsWindows()) return Directory.CreateTempSubdirectory("vi-ursa-");
            if (Path.GetPathRoot(temp) is not { Length: 3 } drive ||
                LauncherPaths.HasReparsePoint(drive, temp) ||
                new DriveInfo(drive).DriveFormat is not ("NTFS" or "ReFS")) return null;
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user) return null;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(Path.Combine(temp, "vi-ursa-" + Guid.NewGuid().ToString("N")));
            directory.Create(security);
            return directory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static async Task<string?> ReadReceiptAsync(string path, CancellationToken cancellation)
    {
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, Path.GetDirectoryName(path)!)) return string.Empty;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                return string.Empty;
        }
        catch (FileNotFoundException) { return null; }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.DeleteOnClose);
        if (file.Length is 0 or > MaxOutputBytes) return string.Empty;
        return await ReadOutputAsync(file, cancellation).ConfigureAwait(false);
    }

    private static void RemoveReceiptDirectory(DirectoryInfo directory)
    {
        try
        {
            if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(directory.FullName)!, directory.FullName)) return;
            // Also remove a partial atomic write left by a cancelled helper. Never recurse.
            foreach (var item in directory.EnumerateFiles()) item.Delete();
            directory.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> ReadOutputAsync(Stream stream, CancellationToken cancellation)
    {
        var bytes = new byte[MaxOutputBytes + 1];
        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellation).ConfigureAwait(false);
        if (count > MaxOutputBytes)
        {
            await stream.CopyToAsync(Stream.Null, cancellation).ConfigureAwait(false);
            return string.Empty;
        }
        try { return StrictUtf8.GetString(bytes, 0, count).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return string.Empty; }
    }

    private static Result? Parse(string output, string mode, int exitCode)
    {
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) ||
                ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
                if (!fields.Add(field.Name)) return null;

            if (root.TryGetProperty("mode", out var reported) &&
                (reported.ValueKind != JsonValueKind.String || reported.GetString() != mode)) return null;
            if (root.TryGetProperty("error_code", out var error) && error.ValueKind != JsonValueKind.String)
                return null;
            bool success = ok.GetBoolean();
            string? code = StringProperty(root, "error_code");
            string? message = StringProperty(root, "message");
            bool activated = root.TryGetProperty("activated", out var active) && active.ValueKind == JsonValueKind.True;
            bool cacheSaved = root.TryGetProperty("cache_saved", out var cache) && cache.ValueKind == JsonValueKind.True;
            if (mode == "status")
            {
                if (exitCode == 0 && success && activated && string.IsNullOrEmpty(code) &&
                    (!root.TryGetProperty("game_dir_activated", out var installed) || installed.ValueKind == JsonValueKind.True))
                    return new Result { Status = State.Activated, Activated = true, Message = message };
                if (exitCode is 0 or 6 && root.TryGetProperty("cache_activated", out var cacheActive) &&
                    cacheActive.ValueKind == JsonValueKind.True)
                    return new Result { Status = State.CacheOnly };
                if (exitCode == 6 && active.ValueKind == JsonValueKind.False && string.IsNullOrEmpty(code) &&
                    (!root.TryGetProperty("cache_activated", out var cached) || cached.ValueKind == JsonValueKind.False) &&
                    (!root.TryGetProperty("game_dir_activated", out var local) || local.ValueKind == JsonValueKind.False))
                    return new Result { Status = State.NotActivated, Message = message };
            }
            else if (mode == "print_rescue_code")
            {
                string? rescue = StringProperty(root, "rescue_code")?.Trim().ToUpperInvariant();
                if (exitCode == 0 && success && string.IsNullOrEmpty(code) && ValidRescueCode(rescue))
                    return new Result { Status = State.NotActivated, RescueCode = rescue, Message = message };
            }
            else if (mode == "activate" && exitCode == 0 && success && activated)
            {
                return new Result { Status = State.Activated, Activated = true, CacheSaved = cacheSaved, Message = message };
            }

            if (exitCode == 5 || mode == "activate" && cacheSaved)
                return new Result { Status = State.WriteFailed, CacheSaved = cacheSaved };
            if (code is not null)
                return new Result { Status = code.Contains("NETWORK", StringComparison.OrdinalIgnoreCase)
                        ? State.NetworkUnavailable
                        : code.Contains("PERMISSION", StringComparison.OrdinalIgnoreCase) ||
                          code.Contains("WRITE", StringComparison.OrdinalIgnoreCase) ? State.WriteFailed
                        : State.BusinessRejected,
                    ErrorCode = code, Message = message, CacheSaved = cacheSaved };
        }
        catch (JsonException) { }
        return null;
    }

    private static string? StringProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static async Task<CliProcessResult> RunProcessAsync(string executable,
        IEnumerable<string> arguments, string root, CancellationToken cancellation)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            }
        };
        foreach (string argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) return new(-1, string.Empty, string.Empty);
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(CommandTimeout);
        Task<string> output = ReadOutputAsync(process.StandardOutput.BaseStream, timeout.Token);
        Task error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).WaitAsync(timeout.Token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), string.Empty);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                // Kill is asynchronous. Give the OS time to release the atomic
                // response file before the caller removes its private directory.
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ignored) when (ignored is InvalidOperationException or
                System.ComponentModel.Win32Exception or TimeoutException) { }
            if (cancellation.IsCancellationRequested) throw;
            return new(-1, string.Empty, string.Empty);
        }
    }

    private static bool TryValidateTarget(string activator, string gameDirectory,
        out string executable, out string root)
    {
        executable = string.Empty;
        root = string.Empty;
        try
        {
            root = Path.GetFullPath(gameDirectory.Trim());
            executable = Path.GetFullPath(activator.Trim());
            string pathRoot = Path.GetPathRoot(root) ?? root;
            if (!Directory.Exists(root) || !File.Exists(executable) ||
                !string.Equals(Path.GetFileName(executable), "Ursa_卡密激活器.exe", StringComparison.OrdinalIgnoreCase) ||
                LauncherPaths.HasReparsePoint(pathRoot, root) ||
                !LauncherPaths.TryResolveFileInside(root, executable, out _)) return false;
            // This marker belongs to the original game image. Never pass it to
            // the vendor CLI, even if the caller selected a nested directory.
            if (File.Exists(Path.Combine(root, "game_scarlett_master.exe"))) return false;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
