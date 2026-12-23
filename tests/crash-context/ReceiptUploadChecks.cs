using System.Net;
using System.Text.Json;
using LauncherVI.Engine;

internal static class ReceiptUploadChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string queue = Path.Combine(root, "receipt-upload");
        string Make() => LauncherCrashReporter.WriteCrashReceipt("0.5.4.1", "xaml",
            queueDirectory: queue, includeLauncherLog: false)!;
        static JsonElement Read(string file) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        static string Id(JsonElement data) => data.GetProperty("eventId").GetString()!;
        var fallback = new Uri("https://fallback.invalid/receipt");
        Uri[] routes = [new Uri("https://primary.invalid/receipt"), fallback];
        var requests = new Fixture();
        using var client = new HttpClient(requests);
        Task<CrashFlushResult> Flush() => LauncherCrashReporter.FlushPendingReportsAsync([queue], routes, client);
        string file = Make();
        string id = Id(Read(file));
        check(Guid.TryParseExact(id, "N", out _) && id != Id(Read(Make())), "unique receipt IDs");
        File.Copy(file, Path.Combine(queue, "pending-crash-copy.json"));
        requests.Status = HttpStatusCode.TooManyRequests;
        requests.After = TimeSpan.FromHours(1);
        var blocked = await Flush();
        string retry = Path.Combine(queue, "crash-upload-retry.json");
        check(requests.Ids.Count == 1 && blocked.Retained == 3 && File.Exists(file) &&
            Read(retry).GetProperty("NotBefore").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(59),
            "429 pauses the entire queue, including fallback, and stores Retry-After");
        requests.Status = HttpStatusCode.Accepted;
        requests.After = null;
        check((await Flush()).Retained == 3 && requests.Ids.Count == 1, "next flush observes persisted cooldown");
        File.Delete(retry);
        requests.PrimaryUnavailable = true;
        var results = await Task.WhenAll(Flush(), Flush());
        check(results.Sum(r => r.Uploaded) == 2 && requests.Ids.Count == 5 &&
            requests.Ids.Count(s => s == id) >= 2 && requests.Ids[1] == requests.Ids[2] && requests.Ids[3] == requests.Ids[4] &&
            !File.Exists(file), "concurrent flush, duplicate copies and primary fallback reuse one event");

        string legacy = Path.Combine(queue, "pending-crash-legacy.json");
        File.WriteAllText(legacy, """{"appVersion":"0.5.4","source":"xaml","timestamp":"2026-12-20T00:00:00Z"}""");
        requests.PrimaryUnavailable = false;
        requests.Status = HttpStatusCode.ServiceUnavailable;
        requests.AfterDate = DateTimeOffset.UtcNow.AddHours(2);
        int prior = requests.Ids.Count;
        check((await Flush()).Retained == 1 && requests.Ids.Count == prior + 1 &&
            Read(retry).GetProperty("NotBefore").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(119),
            "HTTP date retry delay respected across mirrors");
        string legacyId = requests.Ids.Last();
        File.Delete(retry);
        requests.AfterDate = null;
        requests.Status = HttpStatusCode.Accepted;
        check((await Flush()).Uploaded == 1 && requests.Ids.Last() == legacyId && !File.Exists(legacy),
            "existing queued file gets a stable compatibility ID across retries");
        check(LauncherCrashReporter.RetryDelay(0, null) < LauncherCrashReporter.RetryDelay(1, null) &&
            LauncherCrashReporter.RetryDelay(9, null) < TimeSpan.FromHours(2), "bounded exponential delay");
        var info = new CrashOperation(TargetVersion: "0.8.1.1", TargetBuild: "amd", AssetId: "vodka-amd",
            DownloadSource: "r2", FallbackResult: "failed");
        JsonElement Deploy(CrashOperation context) => Read(LauncherFailureReport.Create("deploy-download", null,
            new IOException(), null, "owner/repo", "Network", 8, "0.7.0-hotfix2", context)!.Write("0.5.4.1", queue, "en")!);
        var data = Deploy(info);
        check(data.GetProperty("installedVersion").GetString() == "0.7.0-hotfix2" &&
            data.GetProperty("targetVersion").GetString() == "0.8.1.1" && data.GetProperty("targetBuild").GetString() == "amd" &&
            data.GetProperty("assetId").GetString() == "vodka-amd" && data.GetProperty("downloadSource").GetString() == "r2" &&
            data.GetProperty("fallbackResult").GetString() == "failed" && !data.GetProperty("userCancelled").GetBoolean(),
            "installed and requested builds, download source and fallback are distinct");
        var timeout = Read(LauncherFailureReport.Create("deploy-download", null,
            new TaskCanceledException(), null, "owner/repo", "Timeout", 30, "0.7.0", info)!
            .Write("1.0.4.1", queue, "en")!);
        check(timeout.GetProperty("exceptionType").GetString() == "deploy-failure.deploy-download.timeout" &&
            timeout.GetProperty("assetId").GetString() == "vodka-amd" &&
            timeout.GetProperty("downloadSource").GetString() == "r2" &&
            timeout.GetProperty("fallbackResult").GetString() == "failed" &&
            LauncherFailureReport.Create("deploy-download", null, new OperationCanceledException(),
                null, "owner/repo", "Network", 1, "0.7.0", info) is null,
            "a deadline retains its route and fallback but an explicit cancellation is silent");
        var stopped = Deploy(info with { DownloadSource = "cc", FallbackResult = "cancelled", UserCancelled = true });
        check(stopped.GetProperty("userCancelled").GetBoolean() && stopped.GetProperty("fallbackResult").GetString() == "cancelled",
            "an earlier mirror failure can identify explicit cancellation of its fallback");
        var rejected = Deploy(info with { TargetVersion = "https://private.invalid", TargetBuild = @"D:\private",
            AssetId = "ghp_private", DownloadSource = "private", FallbackResult = "private" });
        check(!rejected.TryGetProperty("targetVersion", out _) && !rejected.TryGetProperty("targetBuild", out _) &&
            !rejected.TryGetProperty("assetId", out _) && rejected.GetProperty("downloadSource").GetString() == "unknown" &&
            rejected.GetProperty("fallbackResult").GetString() == "unknown",
            "receipt rejects URLs, local paths, credentials and unknown categories");
        check(!Deploy(info with { AssetId = Guid.NewGuid().ToString("N") }).TryGetProperty("assetId", out _),
            "opaque private identifiers cannot pass as public catalog assets");
        JsonElement Exit(double seconds) => Read(LauncherFailureReport.Create("launch-early-exit", null, null,
            1, "owner/repo", "BeforeWindow", seconds, "0.8.1.1")!.Write("0.5.4.1", queue, "en")!);
        check(Exit(30).GetProperty("exitPhase").GetString() == "early" &&
            Exit(31).GetProperty("exitPhase").GetString() == "runtime" && Exit(31).GetProperty("runtimeMs").GetInt32() == 31000,
            "process runtime distinguishes a long pre-window exit from a short one");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly List<string> Ids = [];
        internal bool PrimaryUnavailable;
        internal HttpStatusCode Status;
        internal TimeSpan? After;
        internal DateTimeOffset? AfterDate;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            byte[] data = await request.Content!.ReadAsByteArrayAsync(cancellation);
            Ids.Add(JsonSerializer.Deserialize<JsonElement>(data).GetProperty("eventId").GetString()!);
            var response = new HttpResponseMessage(PrimaryUnavailable && request.RequestUri!.Host == "primary.invalid"
                ? HttpStatusCode.ServiceUnavailable : Status);
            if (After is { } delay) response.Headers.RetryAfter = new(delay);
            if (AfterDate is { } date) response.Headers.RetryAfter = new(date);
            return response;
        }
    }
}
