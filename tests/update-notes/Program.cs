using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using LauncherVI.Updates;

namespace LauncherVI
{
    internal enum LauncherNetworkScope { Download, Website }
    internal sealed class LauncherConnectionSettings { }
    internal static class LauncherConnectionRuntime
    {
        internal static LauncherConnectionSettings Settings { get; } = new();
    }
    internal static class LauncherConnectionHttp
    {
        internal static SocketsHttpHandler CreateHandler(LauncherConnectionSettings _, LauncherNetworkScope __) => new();
    }
}

namespace LauncherVI.Engine
{
    internal static class LauncherLog
    {
        internal static List<string> Lines { get; } = [];
        internal static void Write(string category, string message) => Lines.Add($"[{category}] {message}");
    }

    internal static class LauncherNet
    {
        internal const string UserAgent = "LauncherVI-Test/1.0";
    }

    internal static class GithubApi
    {
        private static readonly Regex RepoPattern = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.Compiled);
        internal static bool IsValidRepo(string repo) => !string.IsNullOrWhiteSpace(repo) && RepoPattern.IsMatch(repo);
    }
}

namespace LauncherVI.UpdateNotesChecks
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static async Task<int> Main()
        {
            Check("Matches: exact 3-part with v prefix", () =>
                Assert(UpdateNotesClient.Matches("v0.2.4", "0.2.4")));
            Check("Matches: 3-part tag matches 4-part .0 FileVersion", () =>
                Assert(UpdateNotesClient.Matches("v0.2.4", "0.2.4.0")));
            Check("Matches: 4-part tag matches 3-part label", () =>
                Assert(UpdateNotesClient.Matches("0.2.4.0", "v0.2.4")));
            Check("Matches: prerelease rc.9 matches 4-part .9", () =>
                Assert(UpdateNotesClient.Matches("v0.2.2-rc.9", "0.2.2.9")));
            Check("Matches: prerelease alpha.8 matches 4-part .8", () =>
                Assert(UpdateNotesClient.Matches("v0.2.2-alpha.8", "0.2.2.8")));
            Check("Matches: different version rejected", () =>
                Assert(!UpdateNotesClient.Matches("v0.2.3", "0.2.4.0")));
            Check("FeedNotesUri: builds same-origin HTTPS notes path", () =>
            {
                bool ok = UpdateNotesClient.TryBuildFeedNotesUri(
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "0.2.4.0", out Uri? uri);
                Assert(ok && uri?.AbsoluteUri == "https://dl.ramirinko.top/launcher/notes/0.2.4.0.md");
            });
            Check("FeedNotesUri: rejects path traversal", () =>
                Assert(!UpdateNotesClient.TryBuildFeedNotesUri(
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "../secret", out _)));
            Check("GitHubUrl: direct api.github.com without ghproxy prefix", () =>
                Assert(UpdateNotesClient.BuildGitHubReleasesUrl("YunxiRamito/LauncherVI")
                    .StartsWith("https://api.github.com/repos/YunxiRamito/LauncherVI/releases", StringComparison.Ordinal)));

            await CheckAsync("Cascade 1: R2 primary returns markdown immediately", async () =>
            {
                var calls = new List<string>();
                using var client = MockClient(req =>
                {
                    calls.Add(req.RequestUri!.AbsoluteUri);
                    return TextResponse(HttpStatusCode.OK, "# v0.2.4\n- R2 notes", "text/markdown");
                });
                var res = await UpdateNotesClient.FetchAsync(client, "0.2.4.0",
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "YunxiRamito/LauncherVI", default);
                Assert(!res.Failed && res.Notes == "# v0.2.4\n- R2 notes" && calls.Count == 1);
            });

            await CheckAsync("Cascade 2: R2 404 falls back to gtahub and matches v0.2.4 to 0.2.4.0", async () =>
            {
                var calls = new List<string>();
                using var client = MockClient(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    calls.Add(u);
                    if (u.StartsWith("https://dl.ramirinko.top/", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (u.StartsWith("https://git.gtahub.st/", StringComparison.Ordinal))
                        return TextResponse(HttpStatusCode.OK,
                            """[{"tag_name":"v0.2.4","draft":false,"body":"gtahub changelog"},{"tag_name":"v0.2.3","draft":false,"body":"old"}]""",
                            "application/json");
                    throw new InvalidOperationException("Should not hit GitHub when gtahub succeeded");
                });
                var res = await UpdateNotesClient.FetchAsync(client, "0.2.4.0",
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "YunxiRamito/LauncherVI", default);
                Assert(!res.Failed && res.Notes == "gtahub changelog" && calls.Count == 2);
            });

            await CheckAsync("Cascade 3: R2 HTML error page + gtahub 500 falls back to direct GitHub", async () =>
            {
                using var client = MockClient(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.StartsWith("https://dl.ramirinko.top/", StringComparison.Ordinal))
                        return TextResponse(HttpStatusCode.OK, "<!doctype html><html>error</html>", "text/html");
                    if (u.StartsWith("https://git.gtahub.st/", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                    return TextResponse(HttpStatusCode.OK,
                        """[{"tag_name":"v0.2.4","draft":false,"body":"github direct changelog"}]""",
                        "application/json");
                });
                var res = await UpdateNotesClient.FetchAsync(client, "0.2.4.0",
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "YunxiRamito/LauncherVI", default);
                Assert(!res.Failed && res.Notes == "github direct changelog");
            });

            await CheckAsync("Cascade 4: all sources fail (403 rate limit / 503) reports Failed=true", async () =>
            {
                LauncherVI.Engine.LauncherLog.Lines.Clear();
                using var client = MockClient(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.StartsWith("https://dl.ramirinko.top/", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (u.StartsWith("https://git.gtahub.st/", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    var resp = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    resp.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                    return resp;
                });
                var res = await UpdateNotesClient.FetchAsync(client, "0.2.4.0",
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "YunxiRamito/LauncherVI", default);
                Assert(res.Notes is null && res.Failed
                    && LauncherVI.Engine.LauncherLog.Lines.Any(line => line.Contains("403") && line.Contains("速率限制")));
            });

            await CheckAsync("Cascade 5: release list succeeds without matching version reports Failed=false (no stale fallback)", async () =>
            {
                using var client = MockClient(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.StartsWith("https://dl.ramirinko.top/", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return TextResponse(HttpStatusCode.OK,
                        """[{"tag_name":"v0.2.3","draft":false,"body":"older notes"}]""",
                        "application/json");
                });
                var res = await UpdateNotesClient.FetchAsync(client, "0.2.4.0",
                    new Uri("https://dl.ramirinko.top/launcher/manifest.json"), "YunxiRamito/LauncherVI", default);
                Assert(res.Notes is null && !res.Failed);
            });

            Console.WriteLine($"UpdateNotesChecks: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        private static HttpClient MockClient(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            new(new StubHandler(responder));

        private static HttpResponseMessage TextResponse(HttpStatusCode status, string body, string mediaType) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

        private static void Check(string name, Action body)
        {
            try { body(); _passed++; }
            catch (Exception error) { _failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
        }

        private static async Task CheckAsync(string name, Func<Task> body)
        {
            try { await body(); _passed++; }
            catch (Exception error) { _failed++; Console.Error.WriteLine($"FAIL {name}: {error.Message}"); }
        }

        private static void Assert(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Assertion failed.");
        }

        private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(responder(request));
        }
    }
}
