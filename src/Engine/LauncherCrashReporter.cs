using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

// The only event data allowed to cross the receipt boundary. Never accept a
// path (including a path with a plausible basename), command line or free text.
internal sealed class NativeFault
{
    internal string Module { get; }
    internal string Offset { get; }

    private NativeFault(string module, ulong offset) => (Module, Offset) = (module, $"0x{offset:X16}");

    internal static NativeFault? Create(string? module, ulong offset)
    {
        if (module is not { Length: > 4 and <= 80 } ||
            !Regex.IsMatch(module, @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)*\.(?:[Dd][Ll][Ll]|[Ee][Xx][Ee])\z")
            || LauncherCrashReporter.Redact(module) != module) return null;
        module = module.ToLowerInvariant();
        if (Regex.IsMatch(module, @"(?:sk-|gh[pousr]_|github_pat_|cfat_|eyj|[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})"))
            return null;
        return new NativeFault(module, offset);
    }
}

internal sealed record CrashFlushResult(
    int Uploaded,
    int Discarded,
    int Retained,
    IReadOnlyList<string> Fingerprints);

internal sealed record CrashOperation(string? InstalledVersion = null, string? TargetVersion = null,
    string? TargetBuild = null, string? AssetId = null, string? DownloadSource = null,
    string? FallbackResult = null, bool UserCancelled = false, long? RuntimeMs = null)
{
    // Only public catalog identifiers are allowed. Never derive a value from a URL,
    // an exception, a user-provided repository name or a file path.
    private static string? CatalogId(string? value) => value is { Length: > 0 and <= 96 } &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.+-]*\z") &&
        !Regex.IsMatch(value, @"(?i)(?:sk-|gh[pousr]_|github_pat_|cfat_|eyj|token|bearer|password|secret|[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})") &&
        LauncherCrashReporter.Redact(value) == value ? value : null;

    internal void AddTo(System.Text.Json.Nodes.JsonObject payload, string source, string repo)
    {
        if (source is not ("deploy-failure" or "launch-failure")) return;
        if (Regex.IsMatch(repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
        {
            if (CatalogId(InstalledVersion) is { } installed) payload["installedVersion"] = installed;
            if (CatalogId(TargetVersion) is { } target) payload["targetVersion"] = target;
            if (CatalogId(TargetBuild) is { } build) payload["targetBuild"] = build;
            if (CatalogId(AssetId) is { } asset) payload["assetId"] = asset;
        }
        if (source == "deploy-failure")
        {
            payload["downloadSource"] = DownloadSource is "r2" or "cc" or "console" ? DownloadSource : "unknown";
            payload["fallbackResult"] = FallbackResult is "none" or "succeeded" or "failed" or "cancelled" ? FallbackResult : "unknown";
            payload["userCancelled"] = UserCancelled;
        }
        if (source == "launch-failure" && RuntimeMs is >= 0 and <= 86400000)
        {
            payload["runtimeMs"] = RuntimeMs.Value;
            payload["exitPhase"] = RuntimeMs <= 30000 ? "early" : "runtime";
        }
    }
}

/// <summary>
/// Pure-engine sanitized crash receipt queue and deferred uploader for Launcher VI.
/// Zero WinUI dependencies; safe to invoke synchronously inside unhandled crash hooks
/// and asynchronously during startup.
/// </summary>
internal static class LauncherCrashReporter
{
    internal const string PrimaryEndpoint = "https://vi.ramirinko.top/api/launcher/crash-report";
    internal const string FallbackEndpoint = "https://vix.ramirinko.top/api/launcher/crash-report";
    internal const string EndpointOverrideEnvVar = "LAUNCHER_VI_CRASH_REPORT_URL";
    internal const int MaxPayloadBytes = 32 * 1024;
    internal const int MaxServerAcceptedBytes = 64 * 1024;
    internal const int MaxQueuedFiles = 10;
    internal const int DefaultLogTailLines = 60;
    internal static readonly TimeSpan QueueRetention = TimeSpan.FromDays(7);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly SemaphoreSlim FlushGate = new(1, 1);
    private sealed record RetryState(int Failures, DateTimeOffset NotBefore);
    private const string RetryFile = "crash-upload-retry.json";

    private static RetryState ReadRetryState(string directory)
    {
        try
        {
            var file = new FileInfo(Path.Combine(directory, RetryFile));
            if (file.Exists && file.Length is > 0 and <= 512 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                JsonSerializer.Deserialize<RetryState>(File.ReadAllBytes(file.FullName)) is { Failures: > 0 and <= 10 } state &&
                state.NotBefore <= DateTimeOffset.UtcNow + QueueRetention)
                return state;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return new(0, DateTimeOffset.MinValue);
    }

    internal static TimeSpan RetryDelay(int failures, TimeSpan? retryAfter)
    {
        var local = TimeSpan.FromSeconds(Math.Min(3600, 30 << Math.Clamp(failures, 0, 7)) + Random.Shared.Next(0, 16));
        // Never retry sooner than requested. No receipt survives more than seven days.
        return retryAfter > local ? (retryAfter > QueueRetention ? QueueRetention : retryAfter.Value) : local;
    }

    private static void SaveRetryState(string directory, int failures, TimeSpan? retryAfter)
    {
        string path = Path.Combine(directory, RetryFile);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var state = new RetryState(Math.Min(10, failures + 1), DateTimeOffset.UtcNow + RetryDelay(failures, retryAfter));
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { TryDeleteBestEffort(temp); }
    }

    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex WinUserPathWithSep = new(
        @"([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\r\n""'<>|*?:]+)(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinUserPathEnd = new(
        @"([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\s""'<>|*?:,;)[\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinDocsPathWithSep = new(
        @"([A-Za-z]:[\\/]+Documents and Settings[\\/]+)([^\\/\r\n""'<>|*?:]+)(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinDocsPathEnd = new(
        @"([A-Za-z]:[\\/]+Documents and Settings[\\/]+)([^\\/\s""'<>|*?:,;)[\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnixHomePath = new(
        @"(/home/|/Users/)([^\\/\s""'<>|*?:,;()[\]]+)",
        RegexOptions.Compiled);

    private static readonly Regex UrlCredentials = new(
        @"(\bhttps?://)([^/\s@:]+:[^/\s@]+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerToken = new(
        @"(\bBearer\s+)[A-Za-z0-9._~+/=-]{6,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BasicToken = new(
        @"(\bBasic\s+)[A-Za-z0-9+/=]{6,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthHeader = new(
        @"(\bAuthorization\s*[:=]\s*)(?!Bearer\s+<redacted>|Basic\s+<redacted>)[^\r\n,;]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JwtToken = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex CookieHeader = new(
        @"(\b(?:Set-)?Cookie\s*[:=]\s*)[^\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KnownSecretPrefix = new(
        @"\b(?:cfat_[A-Za-z0-9_-]{10,}|gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{16,}|sk-[A-Za-z0-9_-]{16,})\b",
        RegexOptions.Compiled);

    private static readonly Regex SecretAssignment = new(
        @"(\b(?:access_?token|refresh_?token|id_?token|auth_?token|api_?key|apikey|secret_?key|client_?secret|private_?key|session_?id|password|passwd|pwd|secret|token)\b[""']?\s*[:=]\s*[""']?)([^\s""'&,;}\r\n<>]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmailPattern = new(
        @"\b[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,24}\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Redacts PII, user profile paths, configured game/data directories, credentials, tokens, cookies, and emails.
    /// </summary>
    internal static string Redact(string? input, IEnumerable<string>? extraPrivateRoots = null)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string text = input.Replace("\0", string.Empty, StringComparison.Ordinal);

        if (extraPrivateRoots is not null)
        {
            var roots = extraPrivateRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim().TrimEnd('\\', '/'))
                .Where(r => r.Length > 3)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(r => r.Length)
                .ToArray();

            foreach (string root in roots)
            {
                text = ReplaceCaseInsensitive(text, root, "<redacted-dir>");
                string slashForm = root.Replace('\\', '/');
                if (!string.Equals(slashForm, root, StringComparison.Ordinal))
                    text = ReplaceCaseInsensitive(text, slashForm, "<redacted-dir>");
                string doubleBackslashForm = root.Replace("\\", "\\\\", StringComparison.Ordinal);
                if (!string.Equals(doubleBackslashForm, root, StringComparison.Ordinal))
                    text = ReplaceCaseInsensitive(text, doubleBackslashForm, "<redacted-dir>");
            }
        }

        text = WinUserPathWithSep.Replace(text, "$1<redacted>");
        text = WinUserPathEnd.Replace(text, "$1<redacted>");
        text = WinDocsPathWithSep.Replace(text, "$1<redacted>");
        text = WinDocsPathEnd.Replace(text, "$1<redacted>");
        text = UnixHomePath.Replace(text, "$1<redacted>");
        text = UrlCredentials.Replace(text, "$1<redacted>@");
        text = BearerToken.Replace(text, "$1<redacted>");
        text = BasicToken.Replace(text, "$1<redacted>");
        text = AuthHeader.Replace(text, "$1<redacted>");
        text = JwtToken.Replace(text, "<redacted>");
        text = CookieHeader.Replace(text, "$1<redacted>");
        text = KnownSecretPrefix.Replace(text, "<redacted>");
        text = SecretAssignment.Replace(text, "$1<redacted>");
        text = EmailPattern.Replace(text, "<redacted>");
        return text;
    }

    /// <summary>
    /// Fast, synchronous, exception-safe crash receipt writer. Never throws or blocks on network I/O.
    /// </summary>
    internal static string? WriteCrashReceipt(
        string appVersion,
        string source,
        Exception? exception = null,
        string? exceptionTypeOverride = null,
        string? messageOverride = null,
        string? stackTraceOverride = null,
        string? selectedRepo = null,
        string? locale = null,
        string? osVersion = null,
        bool wasRollback = false,
        string? rollbackFromVersion = null,
        string? rollbackToVersion = null,
        string? launcherLogPath = null,
        string? updateHelperLogPath = null,
        string? queueDirectory = null,
        IEnumerable<string>? extraPrivateRoots = null,
        DateTimeOffset? timestampUtc = null,
        bool includeLauncherLog = true,
        NativeFault? nativeFault = null, CrashOperation? operation = null)
    {
        try
        {
            string targetQueueDir = string.IsNullOrWhiteSpace(queueDirectory)
                ? LauncherPaths.CrashQueueDir
                : Path.GetFullPath(queueDirectory);
            Directory.CreateDirectory(targetQueueDir);
            PruneQueueDirectory(targetQueueDir);

            string resolvedLauncherLog = includeLauncherLog && string.IsNullOrWhiteSpace(launcherLogPath)
                ? LauncherPaths.LogFile
                : launcherLogPath ?? string.Empty;
            string logTail = includeLauncherLog ? ReadLogTail(resolvedLauncherLog, DefaultLogTailLines, 12 * 1024) : string.Empty;
            // Use the existing bounded, redacted tail. Keep volatile UI state out of the fingerprint.
            string context = LauncherCrashContext.Describe(exception);
            if (context.Length != 0) logTail += "\n" + context;
            string helperTail = string.IsNullOrWhiteSpace(updateHelperLogPath)
                ? string.Empty
                : ReadLogTail(updateHelperLogPath, DefaultLogTailLines, 6 * 1024);

            string rawType = !string.IsNullOrWhiteSpace(exceptionTypeOverride)
                ? exceptionTypeOverride
                : exception?.GetType().FullName ?? exception?.GetType().Name ?? "UnknownCrash";
            string rawMessage = messageOverride ?? BuildExceptionMessage(exception);
            string rawStack = stackTraceOverride ?? BuildExceptionStack(exception);

            var privateRoots = new List<string>();
            if (extraPrivateRoots is not null)
                privateRoots.AddRange(extraPrivateRoots);
            try { privateRoots.Add(LauncherPaths.DataDir); }
            catch { }

            byte[] payloadBytes = BuildSanitizedPayloadBytes(
                appVersion: string.IsNullOrWhiteSpace(appVersion) ? "0.0.0.0" : appVersion.Trim(),
                osVersion: string.IsNullOrWhiteSpace(osVersion) ? Environment.OSVersion.VersionString : osVersion,
                locale: string.IsNullOrWhiteSpace(locale) ? CultureInfo.CurrentUICulture.Name : locale,
                selectedRepo: selectedRepo ?? string.Empty,
                source: string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim(),
                exceptionType: rawType,
                message: rawMessage,
                stackTrace: rawStack,
                logTail: logTail,
                updateHelperLog: helperTail,
                wasRollback: wasRollback,
                rollbackFromVersion: rollbackFromVersion,
                rollbackToVersion: rollbackToVersion,
                timestampUtc: timestampUtc ?? DateTimeOffset.UtcNow,
                extraPrivateRoots: privateRoots,
                nativeFault: nativeFault, operation: operation);

            DateTimeOffset stamp = timestampUtc ?? DateTimeOffset.UtcNow;
            string fileName = $"pending-crash-{stamp:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}.json";
            string finalPath = Path.Combine(targetQueueDir, fileName);
            string tempPath = finalPath + ".tmp";

            File.WriteAllBytes(tempPath, payloadBytes);
            try
            {
                File.Move(tempPath, finalPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
            }

            PruneQueueDirectory(targetQueueDir);
            return finalPath;
        }
        catch
        {
            // Crash receipt writing must never throw or mask the original failure.
            return null;
        }
    }

    internal static byte[] BuildSanitizedPayloadBytes(
        string appVersion,
        string osVersion,
        string locale,
        string selectedRepo,
        string source,
        string exceptionType,
        string message,
        string stackTrace,
        string logTail,
        string updateHelperLog,
        bool wasRollback,
        string? rollbackFromVersion,
        string? rollbackToVersion,
        DateTimeOffset timestampUtc,
        IEnumerable<string>? extraPrivateRoots = null,
        NativeFault? nativeFault = null, CrashOperation? operation = null)
    {
        string cleanVersion = TruncateUtf8Head(SanitizeInline(appVersion, extraPrivateRoots), 64);
        if (cleanVersion.Length == 0) cleanVersion = "0.0.0.0";
        string cleanExceptionType = TruncateUtf8Head(SanitizeInline(exceptionType, extraPrivateRoots), 256);
        if (cleanExceptionType.Length == 0) cleanExceptionType = "UnknownCrash";
        string cleanSource = TruncateUtf8Head(SanitizeInline(source, extraPrivateRoots), 64);
        if (cleanSource.Length == 0) cleanSource = "unknown";
        string cleanOs = TruncateUtf8Head(SanitizeInline(osVersion, extraPrivateRoots), 160);
        string cleanLocale = TruncateUtf8Head(SanitizeInline(locale, extraPrivateRoots), 32);
        string cleanRepo = TruncateUtf8Head(SanitizeInline(selectedRepo, extraPrivateRoots), 128);
        string? cleanFrom = string.IsNullOrWhiteSpace(rollbackFromVersion)
            ? null
            : TruncateUtf8Head(SanitizeInline(rollbackFromVersion, extraPrivateRoots), 64);
        string? cleanTo = string.IsNullOrWhiteSpace(rollbackToVersion)
            ? null
            : TruncateUtf8Head(SanitizeInline(rollbackToVersion, extraPrivateRoots), 64);

        string cleanMessage = Redact(message, extraPrivateRoots);
        string cleanStack = Redact(stackTrace, extraPrivateRoots);
        string cleanLogTail = Redact(logTail, extraPrivateRoots);
        string cleanHelperLog = Redact(updateHelperLog, extraPrivateRoots);
        string timestamp = timestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        string eventId = Guid.NewGuid().ToString("N");

        int messageLimit = 2048;
        int stackLimit = 8192;
        int logTailLimit = 12288;
        int helperLogLimit = 6144;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            byte[] serialized = SerializePayload(
                cleanVersion, cleanOs, cleanLocale, cleanRepo, cleanSource, cleanExceptionType,
                TruncateUtf8Head(cleanMessage, messageLimit),
                TruncateUtf8Head(cleanStack, stackLimit),
                TruncateUtf8Tail(cleanLogTail, logTailLimit),
                TruncateUtf8Tail(cleanHelperLog, helperLogLimit),
                wasRollback, cleanFrom, cleanTo, timestamp, nativeFault, eventId, operation);

            if (serialized.Length <= MaxPayloadBytes)
                return serialized;

            // Progressively trim largest variable fields first until strictly <= 32 KB.
            if (logTailLimit > 512)
                logTailLimit = Math.Max(512, logTailLimit / 2);
            else if (helperLogLimit > 512)
                helperLogLimit = Math.Max(512, helperLogLimit / 2);
            else if (stackLimit > 512)
                stackLimit = Math.Max(512, stackLimit / 2);
            else
            {
                logTailLimit = 0;
                helperLogLimit = 0;
                stackLimit = Math.Max(256, stackLimit / 2);
                messageLimit = Math.Max(256, messageLimit / 2);
            }
        }

        return SerializePayload(
            cleanVersion, cleanOs, cleanLocale, cleanRepo, cleanSource, cleanExceptionType,
            TruncateUtf8Head(cleanMessage, 256),
            TruncateUtf8Head(cleanStack, 256),
            string.Empty,
            string.Empty,
            wasRollback, cleanFrom, cleanTo, timestamp, nativeFault, eventId, operation);
    }

    internal static IReadOnlyList<Uri> ResolveEndpoints(IEnumerable<Uri>? overrideEndpoints = null)
    {
        if (overrideEndpoints is not null)
        {
            var list = overrideEndpoints.Where(uri => uri is not null && uri.IsAbsoluteUri).ToArray();
            if (list.Length > 0)
                return list;
        }

        string? envUrl = Environment.GetEnvironmentVariable(EndpointOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(envUrl)
            && Uri.TryCreate(envUrl.Trim(), UriKind.Absolute, out Uri? parsed)
            && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp))
        {
            return [parsed];
        }

        return [new Uri(PrimaryEndpoint), new Uri(FallbackEndpoint)];
    }

    internal static Task<CrashFlushResult> FlushPendingReportsAsync(
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default) =>
        FlushPendingReportsAsync(runtimeCrashQueueDirectory: null, httpClient, cancellationToken);

    internal static Task<CrashFlushResult> FlushPendingReportsAsync(
        string? runtimeCrashQueueDirectory,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        var dirs = new List<string> { LauncherPaths.CrashQueueDir };
        if (!string.IsNullOrWhiteSpace(runtimeCrashQueueDirectory))
            dirs.Add(runtimeCrashQueueDirectory);
        return FlushPendingReportsAsync(dirs, endpoints: null, httpClient, cancellationToken);
    }

    internal static async Task<CrashFlushResult> FlushPendingReportsAsync(
        IEnumerable<string> queueDirectories,
        IEnumerable<Uri>? endpoints = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        await FlushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await FlushCoreAsync(queueDirectories, endpoints, httpClient, cancellationToken).ConfigureAwait(false); }
        finally { FlushGate.Release(); }
    }

    private static async Task<CrashFlushResult> FlushCoreAsync(IEnumerable<string> queueDirectories,
        IEnumerable<Uri>? endpoints, HttpClient? httpClient, CancellationToken cancellationToken)
    {
        IReadOnlyList<Uri> targetEndpoints = ResolveEndpoints(endpoints);
        var uniqueDirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawDir in queueDirectories)
        {
            if (string.IsNullOrWhiteSpace(rawDir))
                continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
            if (seenDirs.Add(full) && Directory.Exists(full))
                uniqueDirs.Add(full);
        }

        if (uniqueDirs.Count == 0)
            return new CrashFlushResult(0, 0, 0, []);

        var pendingFiles = new List<FileInfo>();
        foreach (string dir in uniqueDirs)
        {
            PruneQueueDirectory(dir);
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "pending-crash-*.json", SearchOption.TopDirectoryOnly))
                    pendingFiles.Add(new FileInfo(file));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        if (pendingFiles.Count == 0)
            return new CrashFlushResult(0, 0, 0, []);

        var retry = uniqueDirs.Select(ReadRetryState).MaxBy(item => item.NotBefore)!;
        if (retry.NotBefore > DateTimeOffset.UtcNow)
            return new CrashFlushResult(0, 0, pendingFiles.Count, []);
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        pendingFiles.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

        bool ownsClient = httpClient is null;
        HttpClient client = httpClient ?? CreateDefaultHttpClient();
        int uploaded = 0;
        int discarded = 0;
        int retained = 0;
        var fingerprints = new List<string>();

        try
        {
            foreach (FileInfo file in pendingFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.Exists)
                    continue;

                byte[] payloadBytes;
                string eventId;
                string userAgentVersion = "0.0.0.0";
                try
                {
                    if (file.Length is <= 0 or > MaxServerAcceptedBytes)
                    {
                        TryDeleteBestEffort(file.FullName);
                        discarded++;
                        continue;
                    }
                    payloadBytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(payloadBytes);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        TryDeleteBestEffort(file.FullName);
                        discarded++;
                        continue;
                    }
                    if (doc.RootElement.TryGetProperty("appVersion", out JsonElement verEl)
                        && verEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(verEl.GetString()))
                    {
                        userAgentVersion = verEl.GetString()!.Trim();
                    }
                    if (doc.RootElement.TryGetProperty("eventId", out var id) && id.ValueKind == JsonValueKind.String &&
                        id.GetString() is { Length: 32 } value && Regex.IsMatch(value, @"\A[0-9a-f]{32}\z"))
                        eventId = value;
                    else
                    {
                        // Old queues are immutable. Preserve their retention timestamps and
                        // derive one stable ID for identical copies across retries and restarts.
                        eventId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payloadBytes), 0, 16).ToLowerInvariant();
                        var legacy = JsonSerializer.SerializeToNode(doc.RootElement, CompactJsonOptions)!.AsObject();
                        legacy["eventId"] = eventId;
                        byte[] upgraded = JsonSerializer.SerializeToUtf8Bytes(legacy, CompactJsonOptions);
                        if (upgraded.Length <= MaxServerAcceptedBytes) payloadBytes = upgraded;
                    }
                    if (accepted.Contains(eventId))
                    {
                        TryDeleteBestEffort(file.FullName);
                        discarded++;
                        continue;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    retained++;
                    continue;
                }
                catch (JsonException)
                {
                    TryDeleteBestEffort(file.FullName);
                    discarded++;
                    continue;
                }

                UploadOutcome outcome = await TryUploadToEndpointsAsync(
                    client, targetEndpoints, payloadBytes, userAgentVersion, cancellationToken).ConfigureAwait(false);

                switch (outcome.Disposition)
                {
                    case UploadDisposition.Uploaded:
                        accepted.Add(eventId);
                        TryDeleteBestEffort(file.FullName);
                        uploaded++;
                        if (!string.IsNullOrWhiteSpace(outcome.Fingerprint))
                            fingerprints.Add(outcome.Fingerprint);
                        LauncherLog.Write("crash-report",
                            $"已上报崩溃回执 {file.Name}（HTTP {outcome.StatusCode}"
                            + (string.IsNullOrEmpty(outcome.Fingerprint) ? string.Empty : $", fp={outcome.Fingerprint}") + "）");
                        break;

                    case UploadDisposition.PermanentReject:
                        TryDeleteBestEffort(file.FullName);
                        discarded++;
                        LauncherLog.Write("crash-report",
                            $"丢弃被服务端拒绝的崩溃回执 {file.Name}（HTTP {outcome.StatusCode}）");
                        break;

                    default:
                        foreach (string dir in uniqueDirs) SaveRetryState(dir, retry.Failures, outcome.RetryAfter);
                        LauncherLog.Write("crash-report",
                            $"崩溃回执暂未送达，已暂停本轮上传（{outcome.Error ?? $"HTTP {outcome.StatusCode}"}）");
                        return new CrashFlushResult(uploaded, discarded, pendingFiles.Count - uploaded - discarded, fingerprints);
                }
            }
        }
        finally
        {
            if (ownsClient)
                client.Dispose();
        }

        foreach (string dir in uniqueDirs) TryDeleteBestEffort(Path.Combine(dir, RetryFile));
        return new CrashFlushResult(uploaded, discarded, retained, fingerprints);
    }

    private enum UploadDisposition
    {
        RetryLater,
        Uploaded,
        PermanentReject,
    }

    private sealed record UploadOutcome(UploadDisposition Disposition, int StatusCode = 0, string? Fingerprint = null,
        string? Error = null, TimeSpan? RetryAfter = null);

    private static async Task<UploadOutcome> TryUploadToEndpointsAsync(
        HttpClient client,
        IReadOnlyList<Uri> endpoints,
        byte[] payloadBytes,
        string userAgentVersion,
        CancellationToken cancellationToken)
    {
        int lastStatus = 0;
        string? lastError = null;

        foreach (Uri endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);
            try
            {
                using var content = new ByteArrayContent(payloadBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
                request.Headers.UserAgent.TryParseAdd($"LauncherVI/{userAgentVersion}");

                using HttpResponseMessage response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                int code = (int)response.StatusCode;
                lastStatus = code;

                if (code is >= 200 and <= 299)
                {
                    string? fp = null;
                    try
                    {
                        string respBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                        using JsonDocument respDoc = JsonDocument.Parse(respBody);
                        if (respDoc.RootElement.ValueKind == JsonValueKind.Object
                            && respDoc.RootElement.TryGetProperty("fingerprint", out JsonElement fpEl)
                            && fpEl.ValueKind == JsonValueKind.String)
                        {
                            fp = fpEl.GetString();
                        }
                    }
                    catch { }
                    return new UploadOutcome(UploadDisposition.Uploaded, code, fp);
                }

                // 4xx permanent schema/client rejection (except 408 timeout and 429 rate-limit, which are transient).
                if (code is >= 400 and <= 499 && code != (int)HttpStatusCode.RequestTimeout && code != (int)HttpStatusCode.TooManyRequests)
                {
                    return new UploadOutcome(UploadDisposition.PermanentReject, code);
                }

                // Respect service-wide limits instead of immediately replaying on the mirror.
                var after = response.Headers.RetryAfter;
                if (code == 429 || (code == 503 && after != null))
                    return new UploadOutcome(UploadDisposition.RetryLater, code,
                        RetryAfter: after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow));
                // Other transient failures can try the mirror with the very same event ID.
                lastError = $"HTTP {code}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastError = "timeout";
            }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                lastError = error.GetType().Name;
            }
        }

        return new UploadOutcome(UploadDisposition.RetryLater, lastStatus, Error: lastError);
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new HttpClient(OnlineOperation.Guard(handler)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static byte[] SerializePayload(
        string appVersion,
        string osVersion,
        string locale,
        string selectedRepo,
        string source,
        string exceptionType,
        string message,
        string stackTrace,
        string logTail,
        string updateHelperLog,
        bool wasRollback,
        string? rollbackFromVersion,
        string? rollbackToVersion,
        string timestamp,
        NativeFault? nativeFault, string eventId, CrashOperation? operation)
    {
        var payload = new
        {
            eventId,
            appVersion,
            osVersion,
            locale,
            selectedRepo,
            source,
            exceptionType,
            message,
            stackTrace,
            logTail,
            updateHelperLog,
            wasRollback,
            rollbackFromVersion,
            rollbackToVersion,
            timestamp,
        };
        if (nativeFault is null && operation is null)
            return JsonSerializer.SerializeToUtf8Bytes(payload, CompactJsonOptions);
        var enriched = JsonSerializer.SerializeToNode(payload, CompactJsonOptions)!.AsObject();
        operation?.AddTo(enriched, source, selectedRepo);
        if (nativeFault is not null && source == "launch-failure" &&
            exceptionType.StartsWith("launch-failure.launch-early-exit.", StringComparison.Ordinal))
        {
            enriched["faultModule"] = nativeFault.Module;
            enriched["faultOffset"] = nativeFault.Offset;
        }
        return JsonSerializer.SerializeToUtf8Bytes(enriched, CompactJsonOptions);
    }

    private static string BuildExceptionMessage(Exception? error)
    {
        if (error is null)
            return string.Empty;
        var sb = new StringBuilder();
        Exception? cur = error;
        int depth = 0;
        while (cur is not null && depth < 4)
        {
            if (depth > 0) sb.Append(" ---> ");
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        return sb.ToString();
    }

    private static string BuildExceptionStack(Exception? error)
    {
        if (error is null)
            return string.Empty;
        return error.ToString();
    }

    private static string ReadLogTail(string path, int maxLines, int maxBytes)
    {
        try
        {
            if (!File.Exists(path) || maxLines <= 0 || maxBytes <= 0)
                return string.Empty;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = stream.Length;
            if (len == 0)
                return string.Empty;
            int take = (int)Math.Min(len, Math.Max(maxBytes * 2, 16 * 1024));
            stream.Seek(len - take, SeekOrigin.Begin);
            byte[] buf = new byte[take];
            int total = 0;
            while (total < take)
            {
                int n = stream.Read(buf, total, take - total);
                if (n <= 0) break;
                total += n;
            }
            string raw = Encoding.UTF8.GetString(buf, 0, total);
            if (take < len)
            {
                int nl = raw.IndexOf('\n');
                if (nl >= 0) raw = raw[(nl + 1)..];
            }
            string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > maxLines)
                lines = lines[^maxLines..];
            return string.Join('\n', lines);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
    }

    internal static void PruneQueueDirectory(string queueDir)
    {
        try
        {
            if (!Directory.Exists(queueDir))
                return;
            DateTime cutoff = DateTime.UtcNow - QueueRetention;
            DateTime tmpCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(5);

            foreach (string tmp in Directory.EnumerateFiles(queueDir, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (new FileInfo(tmp).LastWriteTimeUtc < tmpCutoff)
                        File.Delete(tmp);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

            var kept = new List<FileInfo>();
            foreach (string file in Directory.EnumerateFiles(queueDir, "pending-crash-*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc < cutoff)
                        info.Delete();
                    else
                        kept.Add(info);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

            if (kept.Count > MaxQueuedFiles)
            {
                kept.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                int toRemove = kept.Count - MaxQueuedFiles;
                for (int i = 0; i < toRemove; i++)
                {
                    try { kept[i].Delete(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string SanitizeInline(string? value, IEnumerable<string>? extraPrivateRoots)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        string cleaned = Redact(value, extraPrivateRoots);
        return Regex.Replace(cleaned, @"[\r\n\t]+", " ").Trim();
    }

    private static string ReplaceCaseInsensitive(string text, string find, string replacement)
    {
        int index = text.IndexOf(find, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        int cursor = 0;
        while (index >= 0)
        {
            sb.Append(text, cursor, index - cursor);
            sb.Append(replacement);
            cursor = index + find.Length;
            index = text.IndexOf(find, cursor, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static string TruncateUtf8Head(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
            return value;
        const string suffix = "\n[truncated]";
        int suffixLen = maxBytes >= 64 ? Encoding.UTF8.GetByteCount(suffix) : 0;
        int end = Math.Max(0, maxBytes - suffixLen);
        while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
        string head = Encoding.UTF8.GetString(bytes, 0, end);
        if (head.EndsWith('\uFFFD'))
            head = head[..^1];
        return suffixLen > 0 ? head + suffix : head;
    }

    private static string TruncateUtf8Tail(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
            return value;
        const string prefix = "[truncated]\n";
        int prefixLen = maxBytes >= 64 ? Encoding.UTF8.GetByteCount(prefix) : 0;
        int start = Math.Max(0, bytes.Length - (maxBytes - prefixLen));
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
        string tail = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        return prefixLen > 0 ? prefix + tail : tail;
    }

    private static void TryDeleteBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
