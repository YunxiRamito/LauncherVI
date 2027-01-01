using System.Net;
using LauncherVI.Engine;

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DataDir { get; set; } = "";
        internal static string CacheDir => Path.Combine(DataDir, "cache");
        internal static void WriteAllTextAtomic(string path, string text) => File.WriteAllText(path, text);
    }
}

namespace LauncherVI
{
    internal enum OnlineMode { Normal, Offline }
    internal sealed record LauncherOnlineStatus(OnlineMode Mode)
    {
        internal static LauncherOnlineStatus Current { get; set; } = new(OnlineMode.Normal);
        internal static CancellationToken NetworkToken { get; set; }
    }

    internal static class LauncherSiteRoutes
    {
        internal static Uri[] OrderedSiteOrigins() => [new("https://primary.test"), new("https://mirror.test")];
    }

    internal static class ScoutDatabaseChecks
    {
        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> reply) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(reply(request, ct));
        }

        internal static async Task RunAsync(Action<bool, string> check)
        {
            const string valid = """{"totals":{"devices":2,"fpsSamples":5},"repos":[{"repo":"org/game"}]}""";
            const string empty = """{"totals":{"devices":2,"fpsSamples":5},"repos":[]}""";
            foreach (string bad in new[] { "<html>", "null", "[]", "{}", empty, valid.Replace("org/game", @"\uDEAD") })
                check(ScoutDatabase.Parse(bad) is null, "malformed or inconsistent data rejected");

            var root = Directory.CreateTempSubdirectory("vi-scout-");
            var original = LauncherConnectionHttp.Create;
            try
            {
                LauncherPaths.DataDir = root.FullName;
                string cache = Path.Combine(Directory.CreateDirectory(LauncherPaths.CacheDir).FullName, "scout-summary.json");
                string widget = Path.Combine(root.CreateSubdirectory("portwatch-cache").FullName, "site-stats.json");
                var hosts = new List<string>();
                LauncherConnectionHttp.Create = () => new Handler((request, _) =>
                {
                    var uri = request.RequestUri!;
                    check(uri.PathAndQuery == "/api/stats/summary" && request.Headers.Authorization is null,
                        "the database still requests the complete public summary");
                    hosts.Add(uri.Host);
                    return new(HttpStatusCode.OK) { Content = new StringContent(uri.Host == "primary.test" ? empty : valid) };
                });
                var result = await ScoutDatabase.LoadAsync();
                check(result is { FromCache: false, Devices: 2, Samples: 5 } && result.Repos.Single().Name == "org/game" &&
                    hosts.SequenceEqual(["primary.test", "mirror.test"]) && File.ReadAllText(cache) == valid, "fallback and cache");

                LauncherConnectionHttp.Create = () => new Handler((request, _) => request.RequestUri!.Host == "primary.test"
                    ? throw new HttpRequestException() : new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(empty) });
                check(await ScoutDatabase.LoadAsync() is { FromCache: true, Samples: 5 } && File.ReadAllText(cache) == valid,
                    "failed routes leave the cache untouched");

                int requests = 0;
                LauncherConnectionHttp.Create = () => new Handler((_, _) => ++requests == 1
                    ? throw new TaskCanceledException("route timed out")
                    : new(HttpStatusCode.OK) { Content = new StringContent(valid) });
                check(await ScoutDatabase.LoadAsync() is { FromCache: false } && requests == 2, "retry after route timeout");

                using var network = new CancellationTokenSource();
                LauncherOnlineStatus.NetworkToken = network.Token;
                requests = 0;
                LauncherConnectionHttp.Create = () => new Handler((_, token) =>
                {
                    requests++;
                    network.Cancel();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("transport stayed online");
                });
                check(await ScoutDatabase.LoadAsync() is { FromCache: true } && requests == 1,
                    "switching offline cancels remaining routes but allows cache");
                LauncherOnlineStatus.NetworkToken = default;

                using var cancel = new CancellationTokenSource();
                LauncherConnectionHttp.Create = () => new Handler((_, token) =>
                {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("transport did not receive cancellation");
                });
                try { await ScoutDatabase.LoadAsync(cancel.Token); check(false, "cancellation must propagate"); }
                catch (OperationCanceledException) { check(File.ReadAllText(cache) == valid, "cancel preserves cache"); }

                LauncherOnlineStatus.Current = new(OnlineMode.Offline);
                LauncherConnectionHttp.Create = () => throw new InvalidOperationException("offline mode created a network client");
                File.WriteAllText(cache, "{");
                File.WriteAllText(widget, valid);
                check(await ScoutDatabase.LoadAsync() is { FromCache: true, Samples: 5 }, "widget fallback with damaged cache");
                File.WriteAllText(widget, new string(' ', 4 * 1024 * 1024) + valid);
                check(await ScoutDatabase.LoadAsync() is null, "oversized widget cache ignored");
            }
            finally
            {
                LauncherOnlineStatus.NetworkToken = default;
                LauncherOnlineStatus.Current = new(OnlineMode.Normal);
                LauncherConnectionHttp.Create = original;
                root.Delete(recursive: true);
            }
        }
    }
}
