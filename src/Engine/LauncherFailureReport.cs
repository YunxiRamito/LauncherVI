using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>Handled operation failures are separate from process crashes and never trigger rollback.</summary>
internal sealed record LauncherFailureReport(string Source, string Type, string Message, string Frames, string Repo, string InstalledVersion)
{
    internal CrashOperation? Context { get; init; }
    private static readonly Dictionary<string, long> Recent = new();
    private static string Classify(string text, Exception? cause, int? status, int? win32, int? exit, string operation)
    {
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (operation == "Quota" || status == 429) return "quota";
        if (operation == "Authorization" || status is 401 or 403) return "authorization";
        if (status is not null) return $"http-{status}";
        if (win32 is 225 or 226 || Has("包含病毒") || Has("virus") || Has("potentially unwanted")) return "antivirus-blocked";
        if (cause is UnauthorizedAccessException || win32 is 5 or 740 || Has("拒绝访问") || Has("Access denied")) return "permission";
        if (win32 is 32 or 33 || Has("另一进程") || Has("另一个进程") || Has("being used by another process")) return "file-in-use";
        if (win32 is 39 or 112 || Has("磁盘空间") || Has("not enough space")) return "disk-full";
        if (win32 == 206 || cause is PathTooLongException) return "path-too-long";
        if (win32 == 193 || exit == unchecked((int)0xC000007B)) return "bad-image";
        if (exit == unchecked((int)0xC0000135) || win32 == 126 || cause is DllNotFoundException) return "dependency-missing";
        if (cause is FileNotFoundException or DirectoryNotFoundException || win32 is 2 or 3 || operation == "Missing") return "missing";
        if (cause is TimeoutException || operation == "Timeout" || Has("超时") || Has("timed out")) return "timeout";
        if (cause is SocketException socket) return "socket-" + socket.SocketErrorCode;
        if (Has("SHA-256") || Has("SHA256") || Has("校验失败")) return "integrity";
        if (Has("TLS") || Has("SSL") || Has("证书")) return "tls";
        if (Has("DNS") || Has("无法解析远程名称")) return "dns";
        if (cause is InvalidDataException) return "invalid-data";
        if (cause is IOException) return "io";
        if (cause is HttpRequestException || operation == "Network" || Has("下载失败")) return "network";
        if (exit.HasValue) return $"exit-{exit.Value:X8}";
        return operation != "none" ? operation : "unclassified";
    }

    internal static LauncherFailureReport? Create(string stage, string? detail, Exception? error,
        int? exitCode, string? officialRepo, string? operation, double? elapsedSeconds, string? installedVersion,
        CrashOperation? context = null)
    {
        if (stage is not ("deploy-catalog" or "deploy-install" or "deploy-download" or "deploy-update"
            or "launch-preflight" or "launch-game-dir" or "launch-archives" or "launch-cache" or "launch-plan"
            or "launch-executable" or "launch-save" or "launch-process" or "launch-early-exit" or "precompile")) return null;
        var cause = error?.GetBaseException();
        if (cause is OperationCanceledException && operation != "Timeout") return null;
        // The dialog can include private paths and localized filenames. Keep these
        // outcomes tied to the actual branch, independent of words in those paths.
        bool structured = (stage, operation) is
            ("launch-save", "SaveInvalid" or "SaveSourceMissing" or "SaveBackup" or "SaveCopy" or "SavePersist" or "SaveConflict")
            or ("launch-archives", "ArchivesNested" or "ArchivesEmpty" or "ArchivesPartial");
        string op = structured ? operation! : operation is "NoRepository" or "NoVersion" or "NoBuild" or "Registration" or "Quota" or "Authorization"
            or "Network" or "Create" or "Write" or "Missing" or "Invalid" or "XboxTitle" or "Manual" or "Automatic"
            or "Required" or "Optional" or "Custom" or "SeriesS" or "Larp" or "Timeout" or "BeforeWindow"
            or "EarlyExit" ? operation : "none";
        string source = stage.StartsWith("deploy-", StringComparison.Ordinal) ? "deploy-failure" : "launch-failure";
        string repo = officialRepo is { Length: <= 100 } && Regex.IsMatch(officialRepo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")
            ? officialRepo : op == "Custom" ? "custom" : "unknown";
        // Keep the public catalog's date builds, AMD releases, Larp-D tags and RCs.
        // Never copy arbitrary installed names or a custom repository's version.
        string version = repo is not ("custom" or "unknown") && installedVersion is { Length: <= 40 }
            && Regex.IsMatch(installedVersion,
                @"\A(?:[0-9]{8}_[0-9]+|v[0-9]{4}-r[0-9]+|(?:v|amd-)?[0-9]+(?:[.-][0-9]+){1,5}(?:-rc\.[0-9]+|-hotfix[0-9]+|-deluxe)?)\z")
            ? installedVersion : "unknown";
        int? http = (int?)(error as HttpRequestException)?.StatusCode;
        // The outer HTTP error knows the failed phase. GetBaseException can
        // flatten a TLS failure to a generic socket error or localized text.
        bool tls = source == "deploy-failure" && http is null && op is not ("Quota" or "Authorization")
            && (error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                || (error is HttpRequestException or IOException
                    && cause is System.Security.Authentication.AuthenticationException));
        string text = structured || tls ? "" : detail ?? error?.Message ?? "";
        if (text.Length > 4096) text = text[..4096];
        var match = Regex.Match(text, @"\bHTTP(?:/[12](?:\.\d)?)?[\s:]+([45]\d\d)\b", RegexOptions.IgnoreCase);
        if (!http.HasValue && match.Success) http = int.Parse(match.Groups[1].Value);
        int? win32 = cause is Win32Exception native ? native.NativeErrorCode :
            cause is not null && (cause.HResult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000) ? cause.HResult & 65535 : null;
        if (win32 == 1223) return null;
        string reason = tls ? "tls" : Classify(text, cause, http, win32, exitCode, op);
        string type = cause?.GetType().Namespace?.StartsWith("System", StringComparison.Ordinal) == true
            ? cause.GetType().Name : cause is null ? "none" : "application";
        string elapsed = elapsedSeconds is >= 0 and <= 86400 ? ((long)(elapsedSeconds.Value * 1000)).ToString() : "unknown";
        // Never send the raw title, exception text, URLs, arguments or logs. Only real product
        // method symbols are retained and they are collected without file or line information.
        var frames = error is null ? [] : new StackTrace(error, false).GetFrames()
            .Select(f => f.GetMethod()).Where(m => m?.DeclaringType?.Assembly == typeof(LauncherFailureReport).Assembly)
            .Take(5).Select(m => $"{m!.DeclaringType!.FullName}.{m.Name}").ToArray();
        string summary = $"stage={stage} operation={op} reason={reason} repo={repo} installed={version} elapsedMs={elapsed}"
            + $" exception={type} hr={cause?.HResult.ToString("X8") ?? "-"} win32={win32?.ToString() ?? "-"}"
            + $" http={http?.ToString() ?? "-"} exit={exitCode?.ToString("X8") ?? "-"}"
            + $" arch={RuntimeInformation.ProcessArchitecture} cpuCount={Environment.ProcessorCount}";
        // Expose non-blocking warmup in compact summaries without changing stage or reason.
        string category = stage == "precompile" && op == "Optional" ? "precompile-optional" : stage;
        return new(source, $"{source}.{category}.{reason}", summary,
            $"stage={stage} repo={repo} op={op} exception={type} exit={exitCode?.ToString("X8") ?? "-"}\n" +
            string.Join('\n', frames), repo, version)
        {
            Context = (context ?? new()) with
            {
                InstalledVersion = version == "unknown" ? null : version,
                RuntimeMs = stage == "launch-early-exit" && op != "Custom" && elapsedSeconds is >= 0 and <= 86400
                    ? (long)(elapsedSeconds.Value * 1000) : null
            }
        };
    }

    internal bool ShouldQueue(long now)
    {
        string key = string.Join("|", Type, Frames, InstalledVersion, Context?.TargetVersion,
            Context?.TargetBuild, Context?.AssetId, Context?.DownloadSource, Context?.FallbackResult);
        lock (Recent)
        {
            if (Recent.TryGetValue(key, out long last) && now - last < 60000) return false;
            if (Recent.Count >= 128) Recent.Remove(Recent.MinBy(pair => pair.Value).Key);
            Recent[key] = now;
            return true;
        }
    }

    internal string? Write(string version, string queue, string locale, NativeFault? fault = null) =>
        LauncherCrashReporter.WriteCrashReceipt(version, Source, exceptionTypeOverride: Type,
            messageOverride: Message, stackTraceOverride: Frames, selectedRepo: Repo,
            locale: locale, queueDirectory: queue, includeLauncherLog: false, nativeFault: fault, operation: Context);
}
