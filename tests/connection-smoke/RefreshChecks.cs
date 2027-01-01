namespace LauncherVI;

internal sealed record LauncherConfiguration(LauncherBackground Background);
internal sealed record LauncherBackground(string ImageUrl);

internal static class RefreshChecks
{
    private sealed class Styles(string value) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(value) });
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        string[] granted = ["creator", "sponsor", "admin", "owner"];
        check(AccountRankStyles.Worn(granted, null).SequenceEqual(["owner", "sponsor"]), "staff priority");
        check(AccountRankStyles.Worn(granted, ["creator", "other", "creator"]).SequenceEqual(["creator"]),
            "manual badges limited to granted roles");
        using var valid = new HttpClient(new Styles("""
            {"version":1,"tags":[{"id":"fixture","label":{"zh-CN":"A","zh-TW":"A","en":"A","ja":"A"},
            "base":"#112233","foil":"#112233","text":"#112233"}]}
            """));
        var styles = new AccountRankStyles();
        check(await styles.RefreshAsync(() => valid, default, default), "publish validated badges");
        check(!await styles.RefreshAsync(() => throw new Exception("unexpected refresh"), default, default),
            "style refresh throttled");
        using var invalid = new HttpClient(new Styles("{}"));
        check(!await new AccountRankStyles().RefreshAsync(() => invalid, default, default) &&
            LauncherRankStyles.Find("fixture") != null, "invalid styles preserve previous snapshot");

        Task<LauncherConfiguration?> next = Task.FromResult<LauncherConfiguration?>(null);
        var refresh = new RepositoryConfigurationRefresh(_ => next, (_, max, _) => max == 8388608
            ? Task.FromResult(new byte[1]) : throw new Exception("image limit"));
        var images = new List<string>();
        var published = new List<string>();
        const string url = "https://example.invalid/image";
        Task Run(Task<LauncherConfiguration?> config, Task<string?> decoded, CancellationToken token = default)
        {
            next = config;
            return refresh.RunAsync(() => true, value => published.Add(value.Background.ImageUrl), _ => decoded, images.Add, token);
        }
        var first = new TaskCompletionSource<LauncherConfiguration?>();
        var late = Run(first.Task, Task.FromResult<string?>("late"));
        var ready = Task.FromResult<LauncherConfiguration?>(new(new(url)));
        await Run(ready, Task.FromResult<string?>("current"));
        first.SetResult(new(new(url)));
        await late;
        check(images.SequenceEqual(["current"]) && published.Count == 1, "superseded configuration ignored");
        using var stop = new CancellationTokenSource();
        var decoding = new TaskCompletionSource<string?>();
        var pending = Run(ready, decoding.Task, stop.Token);
        stop.Cancel();
        decoding.SetResult("stale");
        await pending;
        check(images.Count == 1 && published.Count == 2, "cancel during decode");
        await Run(Task.FromResult<LauncherConfiguration?>(new(new("http://example.invalid"))),
            Task.FromResult<string?>("insecure"));
        check(images.Count == 1 && published.Count == 3, "invalid artwork preserves configuration");
    }
}
