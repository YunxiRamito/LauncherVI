using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class PluginHttpAccess
{
    internal static readonly AsyncLocal<HttpMessageHandler?> Transport = new();
    internal HttpClient CreateClient() => new(Transport.Value ?? throw new InvalidOperationException());
}

internal static class PortWatchChecks
{
    private sealed class Replay(string json, bool stall) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.PathAndQuery == "/api/stats/summary?view=widget")
                return new() { Content = new StringContent("""{"totals":{"devices":17,"samples":99},"repos":[{"repo":"owner/project","topGpus":[{"gpu":"RTX 4070","avgFps":65,"fpsSamples":3,"fpsRange":[60,70]}]}]}""") };
            if (request.RequestUri!.AbsolutePath == "/data/community.json")
                return new() { Content = new StringContent(json) };
            if (stall && request.RequestUri.AbsolutePath == "/api/lab/samples")
            {
                Waiting.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new(System.Net.HttpStatusCode.NotFound);
        }
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        string dir = Path.Combine(LauncherPaths.DataDir, "portwatch-cache");
        foreach (bool closeFirst in new[] { true, false })
        {
            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var active = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int stale = 0;
            var first = new PortWatchClient(() => TimeSpan.FromMinutes(2), () => Notify(closeFirst));
            var second = new PortWatchClient(() => TimeSpan.FromMinutes(2), () => Notify(!closeFirst));
            void Notify(bool closingWindow)
            {
                if (closingWindow) stale++;
                else published.TrySetResult();
            }
            string Data(string label) => """{"builds":{"demo":{"name":"LABEL","testers":2}}}""".Replace("LABEL", label);
            string expected = Data(closeFirst ? "B" : "A");
            var stalled = new Replay(Data(closeFirst ? "A" : "B"), true);
            PluginHttpAccess.Transport.Value = stalled;
            var old = closeFirst ? first : second;
            var oldLoop = old.StartAsync(closing.Token);
            var initial = old.Current;
            int initialUpdates = stale;
            await stalled.Waiting.Task.WaitAsync(closing.Token);
            PluginHttpAccess.Transport.Value = new Replay(expected, false);
            var peer = closeFirst ? second : first;
            peer.SetPollingPaused(true);
            var peerLoop = peer.StartAsync(active.Token);
            published = new(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.SetPollingPaused(false);
            PluginHttpAccess.Transport.Value = null;
            await published.Task.WaitAsync(active.Token);
            closing.Cancel();
            await oldLoop.WaitAsync(active.Token);
            check(stale == initialUpdates && ReferenceEquals(old.Current, initial), "closed window retains snapshot");
            check(File.ReadAllText(Path.Combine(dir, "community.json")) == expected, "cancelled batch overwrote peer cache");
            check(peer.Current is { SiteStatsFromCache: false, SiteStats.TotalDevices: 17 } &&
                peer.Current.SiteStats.Repos.Single().ByGpu.Single().Samples == 3,
                "widget uses the compact summary and keeps same-GPU data");
            check(File.ReadAllText(Path.Combine(dir, "site-stats.json")).Contains("\"fpsRange\":[60,70]"),
                "MCP cache keeps the GPU quartiles");
            check(!Directory.EnumerateFiles(dir, "*.tmp").Any() && !peerLoop.IsCompleted, "peer polling and cache cleanup");
            active.Cancel();
            await peerLoop.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }
}
