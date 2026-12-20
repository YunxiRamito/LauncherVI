using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI;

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

    internal static async Task CheckPackageRoutesAsync(string root)
    {
        static void Expect(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        foreach (string mode in new[] { "r2", "cc", "auto-quota", "manual-quota", "auto-ticket", "auto-hash",
            "manual-hash", "cc-ranges", "cc-theme", "auto-theme", "manual-theme", "auto-r2-first",
            "auto-r2-theme", "auto-r2-cancel", "manual-r2-failed", "auto-r2-timeout" })
        {
            bool theme = mode.EndsWith("theme", StringComparison.Ordinal);
            bool automatic = mode.StartsWith("auto", StringComparison.Ordinal);
            bool manualFailure = mode.StartsWith("manual", StringComparison.Ordinal);
            bool r2First = mode.Contains("r2", StringComparison.Ordinal);
            bool retryMirror = mode is "auto-r2-first" or "auto-r2-theme" or "auto-r2-timeout";
            using var cancel = new CancellationTokenSource();
            byte[] bytes = new byte[mode == "cc-ranges" ? 8 * 1024 * 1024 : 160];
            new Random(42).NextBytes(bytes);
            string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            string key = theme ? "theme-packs/a/1.vitheme" : mode == "cc-ranges"
                ? "workshop/data/leonidasub/2026.12.7/LocalizationPlus-Database-Radio-2026.12.7.zip"
                : "workshop/demo/1.zip";
            var uri = new Uri("https://dl.ramirinko.top/" + key);
            string folder = Directory.CreateDirectory(Path.Combine(root, mode)).FullName;
            string destination = Path.Combine(folder, "package.zip");
            int r2 = 0, quota = 0, ticket = 0, cc = 0;
            string Ticket(int n) => $"package-test-ticket-{n:D4}";
            using var origin = new HttpClient(new PackageHandler(request =>
            {
                Expect(request.RequestUri == uri && request.Method == HttpMethod.Get, "Unexpected R2 endpoint");
                Expect(!request.Headers.Contains("X-Repository-Ticket"), "Leaked CC ticket to R2");
                r2++;
                if (mode == "auto-r2-timeout") throw new TimeoutException();
                if (mode == "auto-r2-cancel")
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }
                if (mode == "auto-r2-theme")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bytes.Length]) });
                if (mode is "auto-r2-first" or "manual-r2-failed")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }));
            async Task<HttpResponseMessage> Mirror(HttpRequestMessage request)
            {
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
                bool corrupt = mode is "auto-hash" or "manual-hash" or "auto-theme" or "manual-theme";
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? new byte[bytes.Length] : bytes) };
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
                    var result = await DownloadAndVerifyAsync(uri, destination, digest, null, cancel.Token, origin, "en", bytes.Length);
                    Expect(result.Ok && result.Sha256 == digest, "Bad workshop hash");
                }
                Expect(!manualFailure && File.ReadAllBytes(destination).SequenceEqual(bytes), mode + " unexpectedly succeeded");
            }
            catch (OperationCanceledException) when (mode == "auto-r2-cancel" && cancel.IsCancellationRequested) { }
            catch (Exception error) when (manualFailure && error is HttpRequestException or LauncherThemeDownloadException)
            {
                Expect(!Directory.EnumerateFiles(folder).Any(), mode + " left an invalid package");
            }
            finally { RepositoryDownloadRoutes.WorkshopTestRoute = null; }
            Expect(r2 == (automatic || r2First ? 1 : 0), mode + " ignored the selected route");
            Expect(quota == (r2First && !retryMirror ? 0 : 1), mode + " missing quota check");
            Expect(ticket == (mode is "auto-quota" or "manual-quota" ? 0 : quota), mode + " wrong ticket count");
            Expect(cc == (mode == "cc-ranges" ? 4 : mode == "auto-ticket" ? 0 : ticket), mode + " wrong mirror GET count");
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
