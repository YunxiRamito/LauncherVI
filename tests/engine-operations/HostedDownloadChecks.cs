using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class RepositoryDownloadRoutes
{
    internal static (bool Auto, Func<HttpMessageHandler> Handler)? HostedTest;
    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler)
    {
        if (HostedTest is { } test) (useCc, automatic, handler) = (true, test.Auto, test.Handler);
    }
}

internal static partial class HostedDownloads
{
    static partial void ConfigureClient(bool github, ref HttpClient? client)
    {
        if (!github || RepositoryDownloadRoutes.HostedTest is not { } test)
            throw new InvalidOperationException("Unexpected upstream network request");
        client = new HttpClient(test.Handler());
    }
}

internal static class HostedDownloadChecks
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => reply(request);
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        const string url = "https://github.com/skicarver522/VI-Emotes/releases/download/v1.2.1/VI-Emotes-v1.2.1.zip";
        const string token = "fixture-short-lived-range-ticket";
        byte[] bytes = "synthetic release asset"u8.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        string key = "github-releases/" + sha.ToLowerInvariant();
        var asset = RepositoryCatalog.Parse(JsonSerializer.Serialize(new
        {
            repos = new[] { new { repo = "demo/vise", versions = new[] { new
            {
                name = "1.2", executable = new { storage = "github", publicUrl = url, assetId = "demo",
                    fileName = "demo.zip", sizeBytes = bytes.Length, sha256 = sha }
            } } } }
        })).Find("demo/vise")!.Versions.Single().Executable!;
        check(asset.GitHubRelease?.AbsoluteUri == url && asset.PublicR2Url == null, "GitHub asset keeps the exact release URL");
        foreach (string mode in new[] { "cc", "fallback", "unlisted", "quota" })
        {
            int quotas = 0, tickets = 0, cc = 0, upstream = 0;
            async Task<HttpResponseMessage> Reply(HttpRequestMessage request)
            {
                Uri uri = request.RequestUri!;
                check(request.Headers.Authorization == null && !request.Headers.Contains("X-Repository-Grant"),
                    "no console bearer or account grant at file endpoints");
                if (uri.AbsoluteUri == url)
                {
                    upstream++;
                    check(!request.Headers.Contains("X-Repository-Ticket"), "no CC ticket on GitHub fallback");
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request };
                }
                check(uri.Host == RepositoryDownloadRoutes.EdgeHost, "CC only receives logical keys");
                if (uri.AbsolutePath.EndsWith("/quota"))
                {
                    quotas++;
                    long usedBytes = mode == "quota" ? 1500000000L : 0;
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { usedBytes,
                        limitBytes = 1500000000, remainingBytes = 1500000000 - usedBytes, resetAt = DateTimeOffset.UtcNow }) };
                }
                if (uri.AbsolutePath.EndsWith("/ticket"))
                {
                    tickets++;
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    check(body.RootElement.GetProperty("path").GetString() == key, "CC ticket bound to lowercase release SHA");
                    return mode == "unlisted" ? new(HttpStatusCode.NotFound) :
                        new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ticket = token }) };
                }
                cc++;
                check(uri.AbsoluteUri == RepositoryDownloadRoutes.CcRoot + key &&
                    request.Headers.GetValues("X-Repository-Ticket").Single() == token, "CC uses approved key and one-use ticket");
                return mode == "fallback" ? new(HttpStatusCode.ServiceUnavailable) :
                    new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request };
            }

            RepositoryDownloadRoutes.HostedTest = (mode == "fallback", () => new Handler(Reply));
            using var client = new HttpClient(new Handler(Reply));
            try
            {
                foreach (bool extra in new[] { false, true })
                {
                    string dir = Path.Combine(root, $"hosted-{mode}-{extra}");
                    string file = Path.Combine(dir, asset.FileName);
                    try
                    {
                        if (extra)
                            await RepositoryExtras.DownloadRoutedAsync(url, file, bytes.Length, 1024, null, default, sha);
                        else
                            await new RepositoryDownloader(client).DownloadAsync(asset, dir, "test-bearer", null, default);
                        check(mode != "quota" && File.ReadAllBytes(file).SequenceEqual(bytes), "GitHub verified before publication");
                    }
                    catch (RepositoryMirrorQuotaException) when (mode == "quota")
                    {
                        check(!File.Exists(file), "manual CC quota blocks installation");
                    }
                }
                check(quotas == 2 && tickets == (mode == "quota" ? 0 : 2) &&
                    cc == (mode is "cc" or "fallback" ? 2 : 0) &&
                    upstream == (mode is "fallback" or "unlisted" ? 2 : 0), mode + " route counts for build and extra");
            }
            finally
            {
                RepositoryDownloadRoutes.HostedTest = null;
                RepositorySpeedMeter.Reset();
            }
        }
    }
}
