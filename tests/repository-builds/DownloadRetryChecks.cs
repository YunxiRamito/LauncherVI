using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using LauncherVI.Ai;
using LauncherVI.Engine;

internal static class DownloadRetryChecks
{
    internal static async Task CheckPublicDownload404Async(Action<bool, string> check)
    {
        const string repo = "fixture/Vodka";
        const string version = "0.7.6.1";
        const string olderVersion = "0.7.5.1";
        var build = new RepositoryBuild
        {
            Id = "default",
            Asset = new RepositoryBuildAsset
            {
                AssetId = "main", FileName = "fixture.exe", SizeBytes = 42, Sha256 = new string('a', 64),
            },
        };
        var catalog = new RepositoryCatalog
        {
            Repositories = [new RepositoryRecord
            {
                Repo = repo,
                Versions = [
                    new RepositoryVersion { Name = olderVersion, BuiltAt = "2026-12-01", Builds = [build] },
                    new RepositoryVersion { Name = version, BuiltAt = "2026-12-02", Builds = [build] },
                ],
            }],
        };
        foreach (var (finalUrl, httpStatus, publicMissing, wanted) in new (string?, HttpStatusCode, bool, string?)[]
        {
            ("https://dl.ramirinko.top/build/main.exe?token=private-fixture", HttpStatusCode.NotFound, true, ""),
            ("https://dl.ramirinko.top/build/main.exe", HttpStatusCode.NotFound, true, olderVersion),
            ("https://console.vi.ramirinko.top/api/launcher/downloads/main", HttpStatusCode.NotFound, false, null),
            ("https://console.vi.ramirinko.top/api/launcher/downloads/main", HttpStatusCode.ServiceUnavailable, false, null),
            ("https://dl.ramirinko.top.fixture.invalid/build/main.exe", HttpStatusCode.NotFound, false, null),
            (null, HttpStatusCode.NotFound, false, null),
        })
        {
            using var finalRequest = finalUrl is null ? null : new HttpRequestMessage(HttpMethod.Get, finalUrl);
            using var client = new HttpClient(new FixtureHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(httpStatus) { RequestMessage = finalRequest })));
            var trace = new RepositoryDownloadTrace(wanted);
            var result = await LauncherRepositoryInstall.InstallAsync(
                () => LauncherRuntime.Settings, LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync, catalog,
                new LauncherSettings(), new RepositoryDownloader(client),
                repo, wanted, null, null, CancellationToken.None, trace);
            check(result.Failure == RepositoryInstallFailure.Network &&
                result.Cause is HttpRequestException error && error.StatusCode == httpStatus &&
                result.Message == $"下载失败 HTTP {(int)httpStatus}", "download preserves error behavior");
            string expectedVersion = wanted is { Length: > 0 } ? wanted : version;
            check(trace.TargetVersion == expectedVersion && trace.TargetBuild == "default" && trace.AssetId == "main"
                && (trace.Source == "r2") == publicMissing && trace.Fallback == "none",
                "receipt describes the actual target and only a verified R2 redirect");
            (string Repo, string Version)? expected = publicMissing ? (repo, expectedVersion) : null;
            check(result.PublicDownload404 == expected,
                "only a public file 404 marks the explicit version or automatically selected latest version");
            var prompt = AiErrorContextFormatter.FormatDiagnosticPrompt(new AiErrorContext("部署失败", result.Message)
            {
                PublicDownload404 = result.PublicDownload404,
            });
            check(prompt.Contains($"部署下载 HTTP 404，当前仓库 Vodka，目标版本 {expectedVersion}，下载源 r2，资源类型 main")
                == publicMissing && !prompt.Contains("private-fixture") && !prompt.Contains(finalUrl ?? "null"),
                "prompt adds only bounded public facts");
        }
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckDownloadControlsAsync(root, check);
        var data = Enumerable.Range(0, 4096).Select(n => (byte)(n % 251)).ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(data));
        foreach (string mode in new[] { "complete", "complete-cancel", "complete-bad", "complete-none", "complete-long", "complete-link", "destination-link" })
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, mode)).FullName;
            var asset = new RepositoryBuildAsset
            {
                AssetId = "example", FileName = "fixture.exe", SizeBytes = data.Length,
                Sha256 = mode == "complete-none" ? "" : hash.ToLowerInvariant(),
            };
            string destination = Path.Combine(dir, asset.FileName);
            string part = destination + ".part";
            File.WriteAllText(destination, "installed");
            string original = Path.Combine(root, "external.bin");
            if (mode is "complete-link" or "destination-link")
            {
                File.WriteAllBytes(original, data);
                if (mode == "destination-link") File.Delete(destination);
                try { File.CreateSymbolicLink(mode == "destination-link" ? destination : part, original); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    Console.WriteLine("SKIP file symlink creation unavailable");
                    continue;
                }
            }
            else File.WriteAllBytes(part, mode switch
            {
                "complete-bad" => new byte[data.Length],
                "complete-long" => new byte[data.Length + 1],
                _ => data,
            });
            int calls = 0;
            using var client = new HttpClient(new FixtureHttpHandler((request, token) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }));
            var downloader = new RepositoryDownloader(client, "https://fixture.invalid");
            Exception? fault = null;
            RepositoryDownloadOutcome outcome = default;
            try
            {
                outcome = await downloader.DownloadAsync(asset, dir, null, null,
                    new CancellationToken(mode == "complete-cancel"), deployRoot: root);
            }
            catch (Exception e) { fault = e; }
            if (mode == "complete")
            {
                check(calls == 0 && fault is null && outcome.Reused && outcome.Bytes == data.Length
                    && !File.Exists(part) && File.ReadAllBytes(destination).SequenceEqual(data), "verified complete partial reused offline");
                continue;
            }
            if (mode == "destination-link")
            {
                check(calls == 0 && fault is InvalidDataException && new FileInfo(destination).LinkTarget != null
                    && File.ReadAllBytes(original).SequenceEqual(data), "reject a linked final target even on a cache hit");
                continue;
            }
            check(File.ReadAllText(destination) == "installed", mode + " preserves previous installation");
            if (mode == "complete-cancel")
                check(calls == 0 && fault is OperationCanceledException && File.Exists(part), "cancel preserves full partial");
            else if (mode == "complete-link")
                check(calls == 0 && fault is InvalidDataException && File.Exists(part)
                    && File.ReadAllBytes(original).SequenceEqual(data), "do not promote a linked partial");
            else
                check(calls == 1 && fault is HttpRequestException, mode + " needs fresh download");
        }
        foreach (string mode in new[] { "503", "twice", "long", "invalid", "quota", "denied", "tls",
                     "hash", "disk", "eof", "reset", "ended", "stall", "no-range", "ignored", "wrong",
                     "416", "cancel", "no-sha", "zero", "read-tls", "timeout", "body-hash", "body-twice",
                     "quota-stall", "quota-body", "retry-range", "cancel-read" })
        {
            string dir = Path.Combine(root, mode);
            Directory.CreateDirectory(dir);
            var asset = new RepositoryBuildAsset
            {
                AssetId = "example", FileName = "fixture.exe", SizeBytes = data.Length,
                Sha256 = mode == "no-sha" ? "" : hash,
            };
            string destination = Path.Combine(dir, asset.FileName);
            string part = destination + ".part";
            File.WriteAllText(destination, "installed");
            if (mode == "disk") Directory.CreateDirectory(part);
            if (mode == "retry-range") File.WriteAllBytes(part, data[..1000]);
            using var cancel = new CancellationTokenSource();
            int calls = 0;
            using var handler = new FixtureHttpHandler(async (request, token) =>
            {
                calls++;
                check(request.RequestUri?.AbsoluteUri == "https://fixture.invalid/api/launcher/downloads/example"
                    && request.Headers.Authorization?.Parameter == "synthetic", mode + " original request");
                if (mode == "timeout") await Task.Delay(Timeout.Infinite, token);
                if (mode == "tls")
                    throw new HttpRequestException("SSL", new AuthenticationException("certificate rejected"));
                if (mode == "quota") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (mode is "quota-body" or "quota-stall")
                {
                    var quota = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = mode == "quota-stall" ? new StalledBody()
                            : new StringContent("""{"quota":{"scope":"guest","limitBytes":15000,"remainingBytes":9500}}"""),
                    };
                    quota.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                    return quota;
                }
                if (mode == "denied") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                if (mode == "retry-range")
                    check(request.Headers.Range?.Ranges.Single().From == 1000, "503 preserves previous range");
                if ((mode is "503" or "retry-range" && calls == 1) || mode is "twice" or "long" or "invalid" or "cancel")
                {
                    var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    busy.Headers.TryAddWithoutValidation("Retry-After", mode switch
                    {
                        "long" => "90", "invalid" => "nan", "cancel" => "4", _ => "0",
                    });
                    if (mode == "cancel") cancel.CancelAfter(50);
                    return busy;
                }
                if (mode is "503" or "hash" or "disk")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new ByteArrayContent(mode == "hash" ? new byte[data.Length] : data) };
                if (calls == 1)
                {
                    if (mode == "cancel-read") cancel.CancelAfter(100);
                    var first = new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StreamContent(new InterruptedStream(data, mode)) };
                    if (mode != "no-range") first.Headers.AcceptRanges.Add("bytes");
                    return first;
                }
                check(request.Headers.Range?.Ranges.Single().From == 1000, mode + " requests only missing bytes");
                if (mode == "416") return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                if (mode == "ignored") return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(data) };
                var rest = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = mode == "body-twice" ? new StreamContent(new InterruptedStream(data[1000..], "reset"))
                        : new ByteArrayContent(mode == "body-hash" ? new byte[data.Length - 1000] : data[1000..]),
                };
                rest.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    mode == "wrong" ? 999 : 1000, data.Length - 1, data.Length);
                return rest;
            });
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var downloader = new RepositoryDownloader(client, "https://fixture.invalid", "https://fixture.invalid/catalog");
            Exception? fault = null;
            try
            {
                await downloader.DownloadAsync(asset, dir, "synthetic", null, cancel.Token,
                    idleTimeout: TimeSpan.FromMilliseconds(mode is "stall" or "timeout" or "quota-stall" ? 150 : 5000));
            }
            catch (Exception e) { fault = e; }
            bool success = mode is "503" or "eof" or "reset" or "ended" or "stall" or "retry-range";
            bool retry = success || mode is "twice" or "ignored" or "wrong" or "416" or "body-hash" or "body-twice";
            check(calls == (mode == "disk" ? 0 : retry ? 2 : 1), mode + " bounded request count");
            check(success ? fault is null && File.ReadAllBytes(destination).SequenceEqual(data)
                : fault is not null && File.ReadAllText(destination) == "installed", mode + " verified replacement only");
            if (mode is "ignored" or "wrong" or "416" or "no-range" or "read-tls" or "no-sha")
                check(File.Exists(part) && File.ReadAllBytes(part).SequenceEqual(data[..1000]), mode + " preserves partial");
            if (mode is "hash" or "body-hash") check(!File.Exists(part), mode + " deletes corrupt payload");
            if (mode is "cancel" or "cancel-read") check(fault is OperationCanceledException, mode + " cancelled");
            if (mode == "timeout") check(fault is IOException && fault.Message.Contains("超时"), "bounded headers");
            if (mode == "quota") check(fault is RepositoryQuotaException, "quota classification");
            if (mode == "quota-stall") check(fault is RepositoryQuotaException { RetryAfterSeconds: 30, Quota: null },
                "stalled quota body preserves header");
            if (mode == "quota-body") check(fault is RepositoryQuotaException { RetryAfterSeconds: 30, Quota.RemainingBytes: 9500 },
                "quota body parsed");
            if (mode == "denied") check(fault is RepositoryAuthorizationException, "authentication classification");
        }
    }

    private sealed class PauseOnce(LauncherDownloadGate transfers, string task) : IProgress<(long Received, long Total)>
    {
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public void Report((long Received, long Total) value)
        {
            if (++Calls != 1) return;
            transfers.SetPaused(task, true);
            Paused.TrySetResult();
        }
    }

    private sealed class HeldRead : MemoryStream
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Ready.Task.WaitAsync(cancellationToken);
            return 1;
        }
    }

    private static async Task CheckDownloadControlsAsync(string root, Action<bool, string> check)
    {
        var transfers = new LauncherDownloadGate();
        const string task = "fixture-repo";
        var data = new byte[240_000];
        new Random(42).NextBytes(data);
        var asset = new RepositoryBuildAsset
        {
            AssetId = "flow", FileName = "flow.exe", SizeBytes = data.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(data)),
        };
        string dir = Directory.CreateDirectory(Path.Combine(root, "flow")).FullName;
        string destination = Path.Combine(dir, asset.FileName);
        File.WriteAllText(destination, "installed");
        int requests = 0;
        long? offset = null;
        using var client = new HttpClient(new FixtureHttpHandler((request, _) =>
        {
            requests++;
            offset = request.Headers.Range?.Ranges.Single().From;
            if (offset is not { } start)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            var content = new ByteArrayContent(data[(int)start..]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(start, data.Length - 1, data.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }));
        var downloader = new RepositoryDownloader(client, "https://fixture.invalid", "https://fixture.invalid/catalog");
        int prefix = 0;
        foreach (bool cancel in new[] { true, false })
        {
            using var context = transfers.Bind(task);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var progress = new PauseOnce(transfers, task);
            var transfer = downloader.DownloadAsync(asset, dir, null, progress, stop.Token, idleTimeout: TimeSpan.FromMilliseconds(120));
            await Task.WhenAny(transfer, progress.Paused.Task).WaitAsync(stop.Token);
            if (!progress.Paused.Task.IsCompleted) await transfer;
            await Task.Delay(220);
            check(transfers.IsPaused(task) && progress.Calls == 1 && !transfer.IsCompleted &&
                File.ReadAllText(destination) == "installed", "paused download survives idle timeout without publishing");
            if (cancel)
            {
                stop.Cancel();
                bool cancelled = false;
                try { await transfer.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (OperationCanceledException) { cancelled = true; }
                byte[] part = File.ReadAllBytes(destination + ".part");
                prefix = part.Length;
                check(cancelled && prefix > 0 && prefix < data.Length && data.AsSpan(0, prefix).SequenceEqual(part) &&
                    File.ReadAllText(destination) == "installed", "cancel wakes a paused download and preserves only the prefix");
            }
            else
            {
                transfers.SetPaused(task, false);
                await transfer;
                check(requests == 2 && offset == prefix && data.SequenceEqual(File.ReadAllBytes(destination)) &&
                    !File.Exists(destination + ".part"), "resume uses the previous Range and verifies the final payload");
            }
            check(!transfers.CanPause(task), "no pause action after a transfer ends");
        }

        using var scope = transfers.Bind(task);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transitions = new List<bool>();
        void Changed() => transitions.Add(transfers.CanPause(task));
        transfers.ActivityChanged += Changed;
        try
        {
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            using var one = new LauncherDownloadGate.Body(first, TimeSpan.FromSeconds(1));
            using var two = new LauncherDownloadGate.Body(second, TimeSpan.FromSeconds(1));
            check(transitions.SequenceEqual([true]), "first stream enables pause before any bytes arrive");
        }
        finally { transfers.ActivityChanged -= Changed; }
        check(transitions.SequenceEqual([true, false]), "last stream disables pause before verification");
        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
        using (var body = new LauncherDownloadGate.Body(idle, TimeSpan.FromMilliseconds(120)))
        using (var held = new HeldRead())
        {
            var inflight = body.ReadAsync(held, new byte[1]);
            transfers.SetPaused(task, true);
            await Task.Delay(220, timeout.Token);
            held.Ready.TrySetResult();
            check(!inflight.IsCompleted && !idle.IsCancellationRequested,
                "pausing an in-flight read disarms its network idle timer");
            transfers.SetPaused(task, false);
            check(await inflight == 1, "resuming releases the held bytes");
            using var stalled = new HeldRead();
            bool expired = false;
            try { await body.ReadAsync(stalled, new byte[1]); }
            catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { expired = true; }
            check(expired, "ordinary network stalls still expire after resume");
        }
        async Task ReadChunkAsync()
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            using var body = new LauncherDownloadGate.Body(idle, TimeSpan.FromMilliseconds(100));
            using var stream = new MemoryStream(new byte[256 * 1024]);
            await body.ReadAsync(stream, new byte[256 * 1024]);
        }
        try
        {
            LauncherDownloadGate.LimitMbps = 1;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.WhenAll(ReadChunkAsync(), ReadChunkAsync());
            check(clock.ElapsedMilliseconds >= 440 && LauncherDownloadGate.Shaped,
                "concurrent bodies share one bandwidth limit, excluding throttling from the idle timer");
        }
        finally { LauncherDownloadGate.LimitMbps = 0; }
    }

    internal sealed class StalledBody : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellation) =>
            Task.Delay(Timeout.Infinite, cancellation);
    }

    private sealed class InterruptedStream(byte[] data, string mode) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (mode == "zero") return 0;
            if (Position == 0) return await base.ReadAsync(buffer[..1000], cancellation);
            if (mode is "stall" or "cancel-read") await Task.Delay(Timeout.Infinite, cancellation);
            if (mode == "ended") throw new HttpIOException(HttpRequestError.ResponseEnded);
            if (mode == "reset") throw new IOException("read", new SocketException((int)SocketError.ConnectionReset));
            if (mode == "read-tls") throw new IOException("SSL", new AuthenticationException("TLS"));
            return 0;
        }
    }
}
