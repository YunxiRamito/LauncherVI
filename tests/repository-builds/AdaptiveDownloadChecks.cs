using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

// Only linked into the standalone engine test executable.
internal static partial class RepositoryDownloadRoutes
{
    internal static (bool Cc, bool Auto, Func<HttpMessageHandler> Handler)? TestRoute;

    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler)
    {
        if (TestRoute is { } route) (useCc, automatic, handler) = route;
    }
}

internal static class AdaptiveDownloadChecks
{
    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public long Ticks;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Ticks);
    }

    private sealed class Body(byte[] data, int offset, Clock clock, bool stall, bool stallAtStart = false)
        : MemoryStream(data, offset, data.Length - offset, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stall && (stallAtStart || Position > 0)) return StallAsync(cancellationToken);
            clock.Ticks += TimeSpan.TicksPerSecond;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 65536)], cancellationToken);
        }

        private static async ValueTask<int> StallAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    private sealed class RouteProgress : IProgress<(long Received, long Total)>
    {
        public (string Source, bool Switched) Last;
        public long Received;
        public void Report((long Received, long Total) update)
        {
            if (update.Received < Received) throw new InvalidOperationException("Unexpected progress rollback");
            Received = update.Received;
            Last = RepositoryDownloadRoutes.CurrentRoute;
        }
    }

    private static async Task CheckConsoleOutageAsync(string root, Action<bool, string> check)
    {
        byte[] data = "verified fixture"u8.ToArray();
        const string key = "sample/v1/fixture.exe";
        foreach (string mode in new[] { "522", "resume", "digest-resume", "timeout", "connect", "manual-r2", "manual-cc",
            "body-timeout", "resume-timeout", "manual-body-timeout",
            "local", "mismatch", "no-hash", "custom", "401", "403", "404", "429", "tls", "cancel",
            "no-quota", "cc-first", "cc-down", "cc-429", "corrupt", "cancel-quota", "pin-r2" })
        {
            var executable = new
            {
                assetId = "fixture", fileName = "fixture.exe", sizeBytes = data.Length,
                storage = mode == "local" ? "local" : "r2", objectKey = key,
                publicUrl = RepositoryDownloadRoutes.R2Root + key + (mode == "mismatch" ? ".other" : ""),
                sha256 = mode == "no-hash" ? "" : Convert.ToHexString(SHA256.HashData(data)),
            };
            var json = JsonSerializer.Serialize(new[] { new { repo = "owner/demo", versions = new[] {
                new { name = "1", builds = new[] { new { id = "default", executable } } } } } });
            var asset = RepositoryCatalog.Parse(json).Repositories.Single().Versions.Single().Builds.Single().Asset;
            string dir = Directory.CreateDirectory(Path.Combine(root, "console-" + mode)).FullName;
            string file = Path.Combine(dir, asset.FileName);
            bool byDigest = mode == "digest-resume";
            int offset = mode is "resume" or "resume-timeout" || byDigest ? 4 : 0;
            // The 2.0 installer stages builds in a fresh directory but resumes by digest at the deployment root.
            string part = byDigest ? Path.Combine(root, $".launchervi-{asset.Sha256.ToLowerInvariant()}.part") : file + ".part";
            if (offset > 0) File.WriteAllBytes(part, data[..offset]);
            using var cancel = new CancellationTokenSource();
            var trace = new RepositoryDownloadTrace("1");
            int console = 0, quota = 0, tickets = 0, gets = 0;
            string origin = mode == "custom" ? "https://fixture.invalid" : RepositoryDownloader.ConsoleBase;
            using var client = new HttpClient(new FixtureHttpHandler(async (request, token) =>
            {
                console++;
                check(request.RequestUri!.AbsoluteUri == origin + "/api/launcher/downloads/fixture" &&
                    request.Headers.Authorization?.Parameter == "test" && !request.Headers.Contains("X-Repository-Ticket"),
                    mode + " console request");
                if (mode == "timeout") await Task.Delay(Timeout.Infinite, token);
                if (mode is "body-timeout" or "resume-timeout" or "manual-body-timeout")
                {
                    check((request.Headers.Range?.Ranges.Single().From ?? 0) == offset, mode + " original range");
                    var response = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new Body(data, offset, new Clock(), stall: true, stallAtStart: true)),
                    };
                    if (offset > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
                    return response;
                }
                if (mode == "connect") throw new HttpRequestException(HttpRequestError.ConnectionError);
                if (mode == "tls") throw new HttpRequestException(HttpRequestError.SecureConnectionError);
                if (mode == "cancel") cancel.Cancel();
                return new HttpResponseMessage((HttpStatusCode)(int.TryParse(mode, out int status) ? status : 522));
            }));
            Task<HttpResponseMessage> Mirror(HttpRequestMessage request, CancellationToken token)
            {
                var uri = request.RequestUri!;
                check(uri.Host == RepositoryDownloadRoutes.EdgeHost && request.Headers.Authorization == null,
                    mode + " no console credentials on CC");
                if (uri.AbsolutePath.EndsWith("/quota"))
                {
                    quota++;
                    if (mode == "cancel-quota")
                    {
                        cancel.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    if (mode == "pin-r2") RepositoryDownloadRoutes.TestRoute = (false, false, () => new FixtureHttpHandler(Mirror));
                    int remaining = mode == "no-quota" ? 1 : data.Length - offset;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = JsonContent.Create(new { usedBytes = 1500000000 - remaining, limitBytes = 1500000000,
                            remainingBytes = remaining, resetAt = DateTimeOffset.UtcNow.AddDays(1) }) });
                }
                if (uri.AbsolutePath.EndsWith("/ticket"))
                {
                    tickets++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = JsonContent.Create(new { ticket = new string('x', 30) }) });
                }
                gets++;
                check(uri.AbsoluteUri == RepositoryDownloadRoutes.CcRoot + key && request.Headers.Contains("X-Repository-Ticket")
                    && (request.Headers.Range?.Ranges.Single().From ?? 0) == offset, mode + " ticket and range");
                if (mode is "cc-down" or "cc-first" or "manual-cc")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                if (mode == "cc-429") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                var response = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(mode == "corrupt" ? new byte[data.Length] : data[offset..]),
                };
                if (offset > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
                return Task.FromResult(response);
            }
            RepositoryDownloadRoutes.TestRoute = (mode is "cc-first" or "manual-cc", !mode.StartsWith("manual"),
                () => new FixtureHttpHandler(Mirror));
            Exception? error = null;
            try
            {
                await new RepositoryDownloader(client, origin).DownloadAsync(asset, dir, "test", null, cancel.Token,
                    deployRoot: byDigest ? root : null, reusePackage: byDigest, resumeByDigest: byDigest,
                    idleTimeout: mode.EndsWith("timeout", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(150) : null, trace: trace);
            }
            catch (Exception ex) { error = ex; }
            finally { RepositoryDownloadRoutes.TestRoute = null; }

            if (byDigest)
                check(!File.Exists(part) && DownloadPackageCache.Contains(asset.Sha256), "CC resumes and caches a digest-scoped partial");
            bool success = mode is "522" or "resume" or "digest-resume" or "timeout" or "connect" or "body-timeout" or "resume-timeout";
            bool transfer = success || mode is "cc-down" or "cc-first" or "manual-cc" or "corrupt" or "cc-429";
            bool preflight = transfer || mode is "no-quota" or "cancel-quota" or "pin-r2";
            int expectedConsole = mode switch { "manual-cc" => 0, "resume-timeout" => 2, _ => 1 };
            check(console == expectedConsole && quota == (preflight ? 1 : 0)
                && tickets == (transfer ? 1 : 0) && gets == tickets, mode + " bounded attempts and quota");
            if (success)
                check(error == null && trace is { Source: "cc", Fallback: "succeeded" }
                    && File.ReadAllBytes(file).SequenceEqual(data), mode + " verified console fallback");
            else
                check(!File.Exists(file) && (mode switch
                {
                    "401" => error is RepositoryAuthorizationException,
                    "429" => error is RepositoryQuotaException,
                    "cc-429" => error is RepositoryMirrorQuotaException,
                    "cancel" => cancel.IsCancellationRequested && error != null,
                    "cancel-quota" => error is OperationCanceledException,
                    "manual-body-timeout" => error is IOException && error.Message.Contains("超时"),
                    "403" or "404" => error is HttpRequestException http && (int?)http.StatusCode == int.Parse(mode),
                    "tls" => error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError },
                    "cc-down" or "manual-cc" => error is HttpRequestException { StatusCode: HttpStatusCode.BadGateway },
                    "corrupt" => error is HttpRequestException && !File.Exists(file + ".part"),
                    _ => error is HttpRequestException { StatusCode: (HttpStatusCode)522 },
                }), mode + " preserves failure without publishing");
        }
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckConsoleOutageAsync(root, check);
        byte[] data = new byte[6 * 1024 * 1024];
        new Random(101).NextBytes(data);
        var original = new Uri("https://dl.ramirinko.top/sample/fixture.exe");
        var asset = new RepositoryBuildAsset
        {
            AssetId = "adaptive", FileName = "fixture.exe", PublicR2Url = original,
            SizeBytes = data.Length, Sha256 = Convert.ToHexString(SHA256.HashData(data)),
        };
        foreach (string mode in new[] { "cc-first", "r2-first", "no-quota", "ticket-expired",
            "manual-cc", "manual-r2", "ignore-range", "bad-hash", "cancel-preflight", "stall-cc", "near-end" })
        {
            string dir = Path.Combine(root, "adaptive-" + mode);
            bool ccFirst = mode is "cc-first" or "manual-cc" or "ignore-range" or "bad-hash" or "stall-cc" or "near-end";
            bool automatic = !mode.StartsWith("manual");
            var clock = new Clock();
            using var cancel = new CancellationTokenSource();
            var trace = new RepositoryDownloadTrace("1.0");
            var progress = new RouteProgress();
            List<(bool Cc, long Offset)> requests = [];
            int quotaChecks = 0;
            RepositorySpeedMeter.Reset();
            RepositorySpeedMeter.Record(!ccFirst, 2 * 1024 * 1024);

            Task<HttpResponseMessage> Reply(HttpRequestMessage request, CancellationToken token)
            {
                bool cc = request.RequestUri!.Host == RepositoryDownloadRoutes.EdgeHost;
                check(cc ? request.Headers.Authorization == null :
                    request.Headers.Authorization?.Parameter == "test" && !request.Headers.Contains("X-Repository-Ticket")
                    && request.RequestUri.Host == "console.ramirinko.top", mode + " isolated credentials");
                if (cc && request.RequestUri.AbsolutePath.EndsWith("/quota"))
                {
                    quotaChecks++;
                    if (mode == "cancel-preflight")
                    {
                        cancel.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    int used = mode == "no-quota" ? 1500000000 : 0;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { usedBytes = used, limitBytes = 1500000000,
                            remainingBytes = 1500000000 - used, resetAt = DateTimeOffset.UtcNow.AddDays(1) }),
                    });
                }
                if (cc && request.RequestUri.AbsolutePath.EndsWith("/ticket"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { ticket = new string('x', 30) }),
                    });
                if (cc) check(request.Headers.Contains("X-Repository-Ticket"), mode + " one-time ticket");
                long offset = request.Headers.Range?.Ranges.Single().From ?? 0;
                requests.Add((cc, offset));
                if (cc && mode == "ticket-expired")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                if (!cc && mode == "ignore-range") offset = 0;
                byte[] bytes = !cc && mode == "bad-hash" ? new byte[data.Length] : data;
                var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    RequestMessage = cc ? request : new HttpRequestMessage(HttpMethod.Get, original),
                    Content = new StreamContent(new Body(bytes, (int)offset, clock, cc && mode == "stall-cc")),
                };
                response.Headers.AcceptRanges.Add("bytes");
                if (offset > 0) response.Content.Headers.ContentRange =
                    new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
                return Task.FromResult(response);
            }

            RepositoryDownloadRoutes.TestRoute = (ccFirst, automatic, () => new FixtureHttpHandler(Reply));
            using var client = new HttpClient(new FixtureHttpHandler(Reply));
            var downloader = new RepositoryDownloader(client, speedClock: clock);
            var part = Path.Combine(dir, asset.FileName + ".part");
            try
            {
                if (mode == "near-end")
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllBytes(part, data[..^(24 * 65536)]);
                }
                var outcome = await downloader.DownloadAsync(asset, dir, "test", progress, cancel.Token,
                    idleTimeout: mode == "stall-cc" ? TimeSpan.FromMilliseconds(100) : null, trace: trace);
                check(mode is not ("bad-hash" or "ignore-range" or "cancel-preflight") &&
                    File.ReadAllBytes(outcome.File).SequenceEqual(data), mode + " publishes only verified bytes");
                check(progress.Received == data.Length && progress.Last ==
                    (trace.Source.ToUpperInvariant(), requests.Count > 1), mode + " progress snapshots actual delivery source");
                if (!automatic || mode is "no-quota" or "near-end")
                    check(requests.Count == 1 && requests[0].Cc == ccFirst && trace.Fallback == "none"
                        && quotaChecks == (mode == "manual-r2" ? 0 : 1), mode + " no unexpected transfer");
                else
                    check(requests.Count == (mode == "ticket-expired" ? 3 : 2)
                        && requests[1].Cc != ccFirst && requests[1].Offset > 0 && requests[1].Offset < data.Length
                        && requests[^1].Offset == requests[1].Offset && trace.Fallback == "succeeded"
                        && trace.Source == (mode == "r2-first" ? "cc" : "r2"), mode + " resumes once and reports final route");
            }
            catch (InvalidDataException) when (mode is "bad-hash" or "ignore-range")
            {
                check(requests.Count == 2 && trace.Fallback == "failed" && !File.Exists(Path.Combine(dir, asset.FileName))
                    && (mode == "bad-hash" ? !File.Exists(part) : new FileInfo(part).Length == requests[1].Offset),
                    mode + " rejected untrusted replacement");
            }
            catch (OperationCanceledException) when (mode == "cancel-preflight")
            {
                check(requests.Count == 1 && new FileInfo(part).Length > 0, mode + " keeps interrupted partial");
            }
            finally
            {
                RepositoryDownloadRoutes.TestRoute = null;
                RepositorySpeedMeter.Reset();
            }
        }
        foreach (string mode in new[] { "parallel", "corrupt", "legacy" })
            await ParallelAsync(root, mode, check);
    }

    private static async Task ParallelAsync(string root, string mode, Action<bool, string> check)
    {
        byte[] data = new byte[10 * 1024 * 1024 + 17];
        new Random(102).NextBytes(data);
        var asset = new RepositoryBuildAsset
        {
            AssetId = "multi", FileName = "parallel.exe", SizeBytes = data.Length,
            PublicR2Url = new Uri("https://dl.ramirinko.top/sample/parallel.exe"),
            Sha256 = Convert.ToHexString(SHA256.HashData(data)),
        };
        string dir = Directory.CreateDirectory(Path.Combine(root, "adaptive-" + mode)).FullName;
        string file = Path.Combine(dir, asset.FileName);
        const int prefix = 12345;
        File.WriteAllBytes(file + ".part", data[..prefix]);
        var issued = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Start, int End)>();
        int batches = 0, gets = 0;
        const string single = "fixture-single-use-ticket";
        async Task<HttpResponseMessage> Reply(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host != RepositoryDownloadRoutes.EdgeHost || request.Headers.Authorization != null)
                throw new InvalidOperationException("Parallel request left the trusted route");
            if (request.RequestUri.AbsolutePath.EndsWith("/quota"))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { usedBytes = 0,
                    limitBytes = 1500000000, remainingBytes = 1500000000, resetAt = DateTimeOffset.UtcNow.AddDays(1) }) };
            if (request.RequestUri.AbsolutePath.EndsWith("/ticket"))
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                if (json.RootElement.TryGetProperty("ranges", out var ranges))
                {
                    batches++;
                    if (mode != "legacy")
                    {
                        var tickets = ranges.EnumerateArray().Select((item, index) =>
                        {
                            string ticket = $"fixture-parallel-range-{index}";
                            issued[ticket] = (item.GetProperty("start").GetInt32(), item.GetProperty("end").GetInt32());
                            return ticket;
                        }).ToArray();
                        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { tickets }) };
                    }
                }
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ticket = single }) };
            }
            Interlocked.Increment(ref gets);
            var range = request.Headers.Range!.Ranges.Single();
            int from = (int)range.From!.Value, to = (int)(range.To ?? data.Length - 1);
            string presented = request.Headers.GetValues("X-Repository-Ticket").Single();
            if (mode == "legacy" ? presented != single || from != prefix || range.To != null :
                !issued.TryRemove(presented, out var pair) || pair != (from, to) || from < prefix || range.To == null)
                throw new InvalidOperationException("Unexpected ticket or range");
            if (from == prefix) await Task.Delay(15, token); // Deliver the first range out of order.
            var chunk = data[from..(to + 1)];
            if (mode == "corrupt" && from == prefix) chunk[0] ^= 1;
            var body = new ByteArrayContent(chunk);
            body.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            return new(HttpStatusCode.PartialContent) { Content = body, RequestMessage = request };
        }
        RepositoryDownloadRoutes.TestRoute = (true, false, () => new FixtureHttpHandler(Reply));
        using var client = new HttpClient(new FixtureHttpHandler(Reply));
        try
        {
            var result = await new RepositoryDownloader(client).DownloadAsync(asset, dir, "secret", null, CancellationToken.None);
            check(mode != "corrupt" && !result.Reused && File.ReadAllBytes(file).SequenceEqual(data)
                && !File.Exists(file + ".part"), mode + " verifies and publishes the reassembled file");
        }
        catch (Exception e) when (mode == "corrupt" && e is HttpRequestException or InvalidDataException)
        {
            check(!File.Exists(file) && !File.Exists(file + ".part"), "corrupt ranges never published or reused");
        }
        finally
        {
            RepositoryDownloadRoutes.TestRoute = null;
            RepositorySpeedMeter.Reset();
        }
        check(batches == 1 && issued.IsEmpty && (mode == "legacy" ? gets == 1 : gets is > 1 and <= 32),
            mode + " uses distinct approved ranges or resumes on a legacy server");
    }
}
