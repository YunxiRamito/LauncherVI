using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI;

internal sealed partial class OnlineOperation
{
    internal static CancellationToken WorkshopTestSession;
    static partial void CaptureSession(ref CancellationToken token) => token = WorkshopTestSession;
}

internal static partial class RepositoryDownloadRoutes
{
    internal static (bool Cc, bool Auto, Func<HttpMessageHandler> Handler)? WorkshopTestRoute;

    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler)
    {
        if (WorkshopTestRoute is { } route) (useCc, automatic, handler) = route;
    }
}

internal static partial class LauncherWorkshopStore
{
    private sealed class PackageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    internal static async Task CheckSupplementalMetadataAsync(string root, byte[] program)
    {
        long left = 0, right = 0;
        var first = new TransferProgress(null, (value, _) => Interlocked.Add(ref left, value));
        var second = new TransferProgress(null, (value, _) => Interlocked.Add(ref right, value));
        var segment = (TransferProgress)SegmentProgress(first, 0.25, 0.5);
        await Task.WhenAll(Task.Run(() => segment.ReportBytes(32, 64)), Task.Run(() => second.ReportBytes(11, 64)));
        segment.ReportBytes(1, 1);
        second.ReportBytes(65, 64);
        if (left != 32 || right != 11) throw new InvalidOperationException("Crossed workshop transfer counters");
        Console.WriteLine("PASS independent byte progress and segmented transfer filtering");
        string path = Path.Combine(root, "supplemental.zip");
        await File.WriteAllBytesAsync(path, program);
        string hash = Convert.ToHexString(SHA256.HashData(program));
        using var blocked = new HttpClient(new PackageHandler(_ =>
            throw new InvalidOperationException("Invalid subtitle plan reached HTTP")));
        foreach (var invalid in new[] { LeonidaLibraries[1] with { Digest = "" },
            LeonidaLibraries[1] with { Bytes = 0 }, LeonidaLibraries[1] with { Bytes = MaxPackageBytes + 1 } })
        {
            try
            {
                await MergeLeonidaLibrariesAsync(path, hash, [LeonidaLibraries[0], invalid], null, default, blocked, "en");
                throw new InvalidOperationException("Invalid subtitle plan accepted");
            }
            catch (InvalidDataException) { }
            if (!File.ReadAllBytes(path).SequenceEqual(program))
                throw new InvalidOperationException("Rejected subtitle plan changed the program");
        }
    }

    private sealed class OriginStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        internal int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], token);
            BytesRead += read;
            return read;
        }
    }

    private static async Task CheckWorkshopOriginAsync(string root)
    {
        byte[] package = [1, 2, 3];
        string digest = Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
        var uri = new Uri("https://dl.ramirinko.top/workshop/mods/origin.zip");
        foreach (var (name, status, length, body) in new (string, HttpStatusCode, long?, byte[])[]
        {
            ("partial", HttpStatusCode.PartialContent, 3, package),
            ("short-header", HttpStatusCode.OK, 2, package),
            ("long-header", HttpStatusCode.OK, 4, package),
            ("truncated", HttpStatusCode.OK, null, [1, 2]),
            ("overrun", HttpStatusCode.OK, null, [1, 2, 3, 4, 5, 6]),
            ("no-length", HttpStatusCode.OK, null, package)
        })
        {
            string path = Path.Combine(root, "origin-" + name + ".zip");
            using var stream = new OriginStream(body);
            using var client = new HttpClient(new PackageHandler(_ =>
            {
                var content = new StreamContent(stream);
                content.Headers.ContentLength = length;
                return Task.FromResult(new HttpResponseMessage(status) { Content = content });
            }));
            try
            {
                string result = await DownloadWorkshopOriginAsync(uri, path, digest, (_, _) => { },
                    default, client, "en", package.Length, "");
                if (name != "no-length" || result != digest || !File.ReadAllBytes(path).SequenceEqual(package))
                    throw new InvalidOperationException("Unexpected origin result: " + name);
            }
            catch (InvalidDataException) when (name != "no-length")
            {
                if (length.HasValue && (stream.BytesRead != 0 || File.Exists(path)))
                    throw new InvalidOperationException("Invalid response read before rejection: " + name);
                if (name == "overrun" && (stream.BytesRead != 4 || !File.ReadAllBytes(path).SequenceEqual(package)))
                    throw new InvalidOperationException("Origin read or wrote past the first excess byte");
            }
        }
    }

    internal static async Task CheckPackageRoutesAsync(string root)
    {
        static void Expect(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        await CheckWorkshopOriginAsync(root);
        const string release = "https://github.com/skicarver522/VI-Emotes/releases/download/v1.2.1/VI-Emotes-v1.2.1.zip";
        const string author = "https://downloads.example.org/mods/author+v1";
        WorkshopItem Catalog(string hosting, string url, long size = 512, string minimum = "1.0.3",
            string? hash = null, bool vise = false)
        {
            var metadata = new Dictionary<string, object>
            {
                ["id"] = "community.demo", ["kind"] = vise ? "mod" : "plugin",
                ["packageMode"] = vise ? "mod-package" : "code-plugin",
                ["installLayout"] = vise ? "vise-plugins" : "mods-dir", ["minLauncherVersion"] = minimum,
                [vise ? "visePackage" : "package"] = new { hosting, url, sha256 = hash ?? new string('a', 64), sizeBytes = size }
            };
            return LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new { items = new[] { metadata } })).Items.Single();
        }
        Expect(Catalog("github", release, 547231898, vise: true).TryPackage(out _) &&
            Catalog("author", author).TryPackage(out _) && Catalog("author", author + "/%E6%B5%8B%20v1").TryPackage(out _),
            "reviewed external package missing");
        foreach (var item in new[] { Catalog("", release), Catalog("author", release), Catalog("github", author),
            Catalog("author", author, 0), Catalog("github", release, 1073741825), Catalog("author", author, hash: new string('g', 64)),
            Catalog("github", release, minimum: ""), Catalog("github", release, minimum: "1.0.2"),
            Catalog("github", release.Replace("v1.2.1/", "latest/../")), Catalog("github", release + "/nested"),
            Catalog("github", release.Replace("releases/download", "releases/latest/download")) })
            Expect(!item.TryPackage(out _), "unsafe or unpinned package accepted");
        foreach (var bad in new[] { "http://example.org/a", "https://127.0.0.1/a", "https://[::1]/a", "https://u:p@example.org/a",
            "https://example.org:443/a", "https://example.org/a?b", "https://example.org/a#x", "https://example.org//a",
            "https://example.org/a/../b", "https://example.org/a%2Fb", "https://example.org/%2e%2e", "https://example.org/%252e",
            "https://example.org/%ff", "https://cdn.ramirinko.top/a", "https://raw.githubusercontent.com/a",
            "https://api.github.com/a", "https://intranet/a", "https://test.local/a" })
            Expect(!HostedDownloads.ValidUrl(bad, "author", out _), "unexpected author URL " + bad);
        foreach (string ip in new[] { "127.0.0.1", "10.0.0.1", "169.254.169.254", "172.16.1.1", "192.168.0.1",
            "100.64.1.2", "198.18.0.1", "0.0.0.0", "224.0.0.1", "::1", "::ffff:10.0.0.1", "fc00::42", "fe80::5", "2001:db8::1" })
            Expect(!HostedDownloads.PublicAddress(IPAddress.Parse(ip)), "non-public author address " + ip);
        Expect(HostedDownloads.PublicAddress(IPAddress.Parse("8.8.8.8")) &&
            HostedDownloads.PublicAddress(IPAddress.Parse("2606:4700:4700::1111")), "public IP blocked");
        using (var direct = HostedDownloads.CreateHandler(false))
            Expect(!direct.UseProxy && !direct.UseCookies && !direct.AllowAutoRedirect && direct.Credentials == null &&
                direct.ConnectCallback != null, "author transport must pin DNS and avoid proxy or credentials");
        foreach (string mode in new[] { "valid", "short", "bad-hash", "overrun" })
        {
            // Each negative case must actually reach its own origin, even after a valid download.
            byte[] payload = System.Text.Encoding.UTF8.GetBytes("author fixture " + mode);
            string digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string file = Path.Combine(root, "author-" + mode + ".zip");
            using var client = new HttpClient(new PackageHandler(request =>
            {
                Expect(request.RequestUri?.AbsoluteUri == author && request.Headers.Authorization == null &&
                    !request.Headers.Contains("Cookie") && !request.Headers.Contains("X-Repository-Ticket"),
                    "author request received credentials");
                byte[] body = mode switch
                {
                    "short" => payload[..^1], "bad-hash" => new byte[payload.Length], "overrun" => [.. payload, 0], _ => payload
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
            }));
            RepositoryDownloadRoutes.WorkshopTestRoute = (true, true,
                () => throw new InvalidOperationException("author download attempted CC"));
            try
            {
                var result = await DownloadAndVerifyAsync(new Uri(author), file, digest, null, default, client, "en", payload.Length, "author");
                Expect(result.Ok == (mode == "valid"), "author pinning: " + mode);
            }
            finally { RepositoryDownloadRoutes.WorkshopTestRoute = null; }
        }
        foreach (string mode in new[] { "ok", "author", "private", "twice", "lookalike" })
        {
            int calls = 0;
            using var origin = new HttpClient(new PackageHandler(request =>
            {
                calls++;
                Expect(request.Headers.Range?.Ranges.Single().From == 12 && request.Headers.Authorization == null &&
                    !request.Headers.Contains("X-Repository-Ticket") && !request.Headers.Contains("Cookie"), "unsafe redirect headers");
                if (calls == 2 && mode == "ok") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent));
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri(mode switch
                {
                    "private" => "https://127.0.0.1/file",
                    "lookalike" => "https://release-assets.githubusercontent.com.example.org/file",
                    _ => "https://release-assets.githubusercontent.com/github-production-release-asset/file?sig=opaque"
                });
                return Task.FromResult(response);
            }));
            try
            {
                using var response = await HostedDownloads.SendAsync(origin, new Uri(mode == "author" ? author : release),
                    mode != "author", 12, default);
                Expect(mode == "ok" && calls == 2, "unexpected external redirect accepted");
            }
            catch (HttpRequestException) when (mode != "ok")
            {
                Expect(calls == (mode == "twice" ? 2 : 1), "blocked redirect sent");
            }
        }

        foreach (string mode in new[] { "r2", "cc", "auto-quota", "manual-quota", "auto-ticket", "auto-hash",
            "github-ranges", "github-404", "auto-github-hash", "auto-github-quota", "manual-github-quota",
            "manual-hash", "cc-ranges", "cc-theme", "auto-theme", "manual-theme", "auto-r2-first",
            "auto-r2-theme", "auto-r2-cancel", "manual-r2-failed", "auto-r2-timeout",
            "github-first-ok", "github-first-timeout", "github-first-dns", "github-first-503",
            "github-first-disabled", "github-first-no-cc", "github-first-cancel", "github-first-hash",
            "github-first-size", "github-first-redirect", "github-first-404", "github-first-session" })
        {
            bool theme = mode.EndsWith("theme", StringComparison.Ordinal);
            bool automatic = mode.StartsWith("auto", StringComparison.Ordinal);
            bool manualFailure = mode.StartsWith("manual", StringComparison.Ordinal);
            bool r2First = mode.Contains("r2", StringComparison.Ordinal);
            bool retryMirror = mode is "auto-r2-first" or "auto-r2-theme" or "auto-r2-timeout";
            using var cancel = new CancellationTokenSource();
            using var session = new CancellationTokenSource();
            bool github = mode.Contains("github");
            bool githubFirst = mode.StartsWith("github-first-", StringComparison.Ordinal);
            bool rangesMode = mode.EndsWith("-ranges");
            byte[] bytes = new byte[rangesMode ? 8 * 1024 * 1024 : 160];
            new Random(42).NextBytes(bytes);
            System.Text.Encoding.ASCII.GetBytes(mode).CopyTo(bytes, 0);
            string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            string key = theme ? "theme-packs/a/1.vitheme" : mode == "cc-ranges"
                ? "workshop/data/leonidasub/2026.12.7/LocalizationPlus-Database-Radio-2026.12.7.zip"
                : "workshop/demo/1.zip";
            if (github) key = "github-releases/" + digest;
            string upstream = mode == "github-first-disabled" ? "NativeFirstPerson" : "NativeQuit";
            var uri = githubFirst
                ? new Uri($"https://github.com/0xAuro/{upstream}/releases/download/v0.4.2/{upstream}-v0.4.2.zip")
                : new Uri(github ? release : "https://dl.ramirinko.top/" + key);
            string folder = Directory.CreateDirectory(Path.Combine(root, mode)).FullName;
            string destination = Path.Combine(folder, "package.zip");
            int r2 = 0, quota = 0, ticket = 0, cc = 0;
            string Ticket(int n) => $"package-test-ticket-{n:D4}";
            using var origin = new HttpClient(new PackageHandler(request =>
            {
                Expect(request.RequestUri == uri && request.Method == HttpMethod.Get, "Unexpected R2 endpoint");
                Expect(!request.Headers.Contains("X-Repository-Ticket") && !request.Headers.Contains("X-Repository-Grant") &&
                    request.Headers.Authorization == null, "CC credential leaked to origin");
                r2++;
                if (mode is "auto-r2-timeout" or "github-first-timeout") throw new TimeoutException();
                if (mode == "github-first-session")
                {
                    session.Cancel();
                    throw new OperationCanceledException(session.Token);
                }
                if (mode is "github-first-dns" or "github-first-disabled" or "github-first-no-cc")
                    throw new HttpRequestException(HttpRequestError.NameResolutionError);
                if (mode == "github-first-404") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                if (mode == "github-first-redirect")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(author) } });
                if (mode == "github-first-size")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes[..^1]) });
                if (mode is "auto-r2-cancel" or "github-first-cancel")
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }
                if (mode is "auto-r2-theme" or "github-first-hash")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bytes.Length]) });
                if (mode is "auto-r2-first" or "manual-r2-failed" or "github-first-503")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }));
            async Task<HttpResponseMessage> Mirror(HttpRequestMessage request)
            {
                Expect(!githubFirst || r2 == 1, "Mirror contacted before GitHub");
                var target = request.RequestUri!;
                Expect(target.Scheme == "https" && target.Host == RepositoryDownloadRoutes.EdgeHost, "Unexpected mirror host");
                if (target.AbsolutePath == "/api/repository/quota")
                {
                    quota++;
                    long usedBytes = mode.EndsWith("quota", StringComparison.Ordinal) ? 1_499_999_999L : 0;
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                        { usedBytes, limitBytes = 1_500_000_000L, remainingBytes = 1_500_000_000L - usedBytes, resetAt = DateTimeOffset.UtcNow }) };
                }
                if (target.AbsolutePath == "/api/repository/ticket")
                {
                    ticket++;
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    Expect(request.Method == HttpMethod.Post && body.RootElement.GetProperty("path").GetString() == key, "Wrong ticket path");
                    if (mode == "auto-ticket") return new(HttpStatusCode.Forbidden);
                    if (mode == "github-404") return new(HttpStatusCode.NotFound);
                    return new(HttpStatusCode.OK) { Content = body.RootElement.TryGetProperty("ranges", out var ranges)
                        ? JsonContent.Create(new { tickets = Enumerable.Range(0, ranges.GetArrayLength()).Select(Ticket).ToArray() })
                        : JsonContent.Create(new { ticket = Ticket(0) }) };
                }
                Expect(target.AbsoluteUri == RepositoryDownloadRoutes.CcRoot + key && request.Method == HttpMethod.Get, "Unexpected CC request");
                Interlocked.Increment(ref cc);
                string token = request.Headers.GetValues("X-Repository-Ticket").Single();
                if (request.Headers.Range is { } header)
                {
                    var range = header.Ranges.Single();
                    int offset = (int)range.From!.Value, end = (int)range.To!.Value;
                    Expect(token == Ticket(offset / (2 * 1024 * 1024)), "Wrong scoped range ticket");
                    var content = new ByteArrayContent(bytes, offset, end - offset + 1);
                    content.Headers.ContentRange = new ContentRangeHeaderValue(offset, end, bytes.Length);
                    return new(HttpStatusCode.PartialContent) { Content = content };
                }
                Expect(token == Ticket(0), "Missing download ticket");
                bool corrupt = mode is "auto-hash" or "manual-hash" or "auto-theme" or "manual-theme" or "auto-github-hash";
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? new byte[bytes.Length] : bytes) };
            }

            if (githubFirst)
            {
                bool fallback = mode is "github-first-timeout" or "github-first-dns" or "github-first-503";
                bool success = mode == "github-first-ok" || fallback;
                // Exercise manual CC, automatic with CC initially off, and manual origin only.
                var (useCc, auto) = mode switch
                {
                    "github-first-no-cc" => (false, false),
                    "github-first-timeout" => (false, true),
                    "github-first-dns" or "github-first-ok" => (true, false),
                    _ => (true, true)
                };
                RepositoryDownloadRoutes.WorkshopTestRoute = (useCc, auto, () => new PackageHandler(Mirror));
                OnlineOperation.WorkshopTestSession = session.Token;
                try
                {
                    var item = Catalog("github", uri.AbsoluteUri, bytes.Length, "1.0.5", digest, vise: true) with
                    {
                        Id = mode == "github-first-disabled" ? FirstPersonId : QuitId, Version = "0.4.2"
                    };
                    var result = await DownloadItemAsync(item, uri, destination, null, cancel.Token, origin, "en");
                    Expect(result.Ok == success, mode + " unexpected GitHub result");
                    if (success)
                        Expect(result.Sha256 == digest && File.ReadAllBytes(destination).SequenceEqual(bytes), mode + " wrong payload");
                }
                catch (OperationCanceledException) when (mode == "github-first-cancel" && cancel.IsCancellationRequested) { }
                catch (OperationCanceledException) when (mode == "github-first-session" && session.IsCancellationRequested) { }
                catch (HttpRequestException) when (mode is "github-first-redirect" or "github-first-404" or
                    "github-first-disabled" or "github-first-no-cc") { }
                finally
                {
                    RepositoryDownloadRoutes.WorkshopTestRoute = null;
                    OnlineOperation.WorkshopTestSession = default;
                }
                Expect(r2 == 1 && quota == (fallback ? 1 : 0) && ticket == quota && cc == quota,
                    mode + " violated GitHub fallback policy");
                continue;
            }
            RepositoryDownloadRoutes.WorkshopTestRoute = (!r2First, automatic, () => new PackageHandler(Mirror));
            try
            {
                if (theme)
                {
                    var entry = new LauncherThemeCatalogEntry("demo", "Demo", "vi", "1", bytes.Length, digest,
                        uri, null, new Dictionary<string, string>());
                    destination = await new LauncherThemeCatalogClient(origin).DownloadAsync(entry, folder, null, default);
                }
                else
                {
                    var result = await DownloadAndVerifyAsync(uri, destination, digest, null, cancel.Token, origin, "en", bytes.Length,
                        github ? "github" : "");
                    Expect(result.Ok && result.Sha256 == digest, "Bad workshop hash");
                    if (mode is "cc" or "github-ranges")
                    {
                        string other = Path.Combine(folder, "other-build.zip");
                        var hit = await DownloadAndVerifyAsync(uri, other, digest, null, cancel.Token, origin, "en",
                            bytes.Length, github ? "github" : "");
                        Expect(hit.Ok && File.ReadAllBytes(other).SequenceEqual(bytes), mode + " cache reuse");
                        // The counters below must still describe only the first transfer.
                    }
                }
                Expect(!manualFailure && File.ReadAllBytes(destination).SequenceEqual(bytes), mode + " unexpectedly succeeded");
            }
            catch (OperationCanceledException) when (mode == "auto-r2-cancel" && cancel.IsCancellationRequested) { }
            catch (Exception error) when (manualFailure && error is HttpRequestException or LauncherThemeDownloadException)
            {
                Expect(!Directory.EnumerateFiles(folder).Any(), mode + " left an invalid package");
            }
            finally { RepositoryDownloadRoutes.WorkshopTestRoute = null; }
            Expect(r2 == (automatic || r2First || mode == "github-404" ? 1 : 0), mode + " ignored the selected route");
            Expect(quota == (r2First && !retryMirror ? 0 : 1), mode + " missing quota check");
            Expect(ticket == (mode.EndsWith("quota") ? 0 : quota), mode + " wrong ticket count");
            Expect(cc == (rangesMode ? 4 : mode is "auto-ticket" or "github-404" ? 0 : ticket), mode + " wrong mirror GET count");
            Expect(!Directory.EnumerateFiles(folder, "*.cc*").Any(), "Mirror staging file leaked");
        }
        using var blocked = new HttpClient(new PackageHandler(_ => throw new InvalidOperationException("Unexpected external request")));
        try
        {
            await DownloadAndVerifyAsync(new Uri("https://github.com/example/project/releases/download/1/archive.zip"),
                Path.Combine(root, "blocked.zip"), null, null, default, blocked, "en", 25);
            throw new InvalidOperationException("Unapproved host accepted");
        }
        catch (InvalidDataException) { }
    }
}
