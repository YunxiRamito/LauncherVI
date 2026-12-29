using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Calls the vendor's official Ursa activator in its non-interactive JSON mode.
/// The launcher never reconstructs HWID data, invokes a shell, or stores a card
/// or activation token. The command is injected in tests through <see cref="Runner"/>.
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

    internal readonly record struct CliProcessResult(int ExitCode, string Output, string Error);

    internal delegate Task<CliProcessResult> ProcessRunner(string fileName, IEnumerable<string> arguments,
        TimeSpan timeout, string? workingDirectory, CancellationToken cancellation);

    internal static ProcessRunner? Runner { get; set; }

    private const int MaxOutputBytes = 16 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly Regex RescuePattern = new(@"\AURSA-[A-Z0-9]{4}-[A-Z0-9]{4}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TokenPattern = new(@"\AURSATOK-[A-Z0-9]{16,128}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool ValidRescueCode(string? value) =>
        value is not null && RescuePattern.IsMatch(value.Trim().ToUpperInvariant());

    internal static bool ValidActivationToken(string? value) =>
        value is not null && TokenPattern.IsMatch(value.Trim().ToUpperInvariant());

    internal static Task<Result> CheckStatusAsync(string activator, string gameDirectory,
        CancellationToken cancellation = default) =>
        ExecuteAsync(activator, gameDirectory, ["--status", "--game-dir", gameDirectory, "--sync-cache", "--json"],
            cancellation, mode: "status");

    internal static Task<Result> PrintRescueCodeAsync(string activator, string gameDirectory,
        CancellationToken cancellation = default) =>
        ExecuteAsync(activator, gameDirectory, ["--print-rescue-code", "--json"],
            cancellation, mode: "print_rescue_code");

    internal static Task<Result> ActivateAsync(string activator, string gameDirectory, string activationToken,
        CancellationToken cancellation = default)
    {
        if (!ValidActivationToken(activationToken))
            return Task.FromResult(new Result { Status = State.InvalidArguments, ErrorCode = "ERR_INVALID_TOKEN_FORMAT" });
        return ExecuteAsync(activator, gameDirectory,
            ["--activate", "--token", activationToken.Trim().ToUpperInvariant(), "--game-dir", gameDirectory,
                "--silent", "--json"], cancellation, mode: "activate");
    }

    private static async Task<Result> ExecuteAsync(string activator, string gameDirectory,
        IReadOnlyList<string> arguments, CancellationToken cancellation, string mode)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!TryValidateTarget(activator, gameDirectory, out string executable, out string root))
            return new Result { Status = State.InvalidArguments, ErrorCode = "ERR_INVALID_GAME_DIR" };

        CliProcessResult process;
        try
        {
            var runner = Runner;
            var result = runner is null
                ? await RunProcessAsync(executable, arguments, root, cancellation).ConfigureAwait(false)
                : await runner(executable, arguments, CommandTimeout, root, cancellation).ConfigureAwait(false);
            process = new CliProcessResult(result.ExitCode, result.Output, result.Error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new Result { Status = State.Missing };
        }

        // Output is treated as untrusted data. Never log or echo it, and reject
        // oversized output before parsing so a broken helper cannot consume memory.
        string output = process.Output.Length <= MaxOutputBytes ? process.Output : string.Empty;
        Result? parsed = output.Length == 0 ? null : Parse(output, mode, process.ExitCode);
        if (parsed is not null) return parsed;
        return new Result
        {
            Status = process.ExitCode == 3 ? State.NetworkUnavailable :
                process.ExitCode == 4 ? State.BusinessRejected :
                process.ExitCode == 5 ? State.WriteFailed : State.Failed,
            ErrorCode = process.ExitCode < 0 ? "ERR_NETWORK_UNREACHABLE" : null,
        };
    }

    private static Result? Parse(string output, string mode, int exitCode)
    {
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) ||
                ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;

            bool success = ok.GetBoolean();
            string? code = StringProperty(root, "error_code");
            string? message = StringProperty(root, "message");
            bool activated = root.TryGetProperty("activated", out var active) && active.ValueKind == JsonValueKind.True;
            bool cacheSaved = root.TryGetProperty("cache_saved", out var cache) && cache.ValueKind == JsonValueKind.True;
            if (mode == "status")
            {
                if (exitCode == 0 && success && activated)
                    return new Result { Status = State.Activated, Activated = true, Message = message };
                if (exitCode == 6 && !activated)
                    return new Result { Status = State.NotActivated, Message = message };
            }
            else if (mode == "print_rescue_code")
            {
                string? rescue = StringProperty(root, "rescue_code")?.Trim().ToUpperInvariant();
                if (exitCode == 0 && success && ValidRescueCode(rescue))
                    return new Result { Status = State.NotActivated, RescueCode = rescue, Message = message };
            }
            else if (mode == "activate" && exitCode == 0 && success && activated)
            {
                return new Result { Status = State.Activated, Activated = true, CacheSaved = cacheSaved, Message = message };
            }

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
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception ignored) when
                (ignored is InvalidOperationException or System.ComponentModel.Win32Exception) { }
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
