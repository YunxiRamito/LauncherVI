using LauncherVI;
using LauncherVI.Engine;

internal static class GraphicsReviewChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var target = new GraphicsTarget("repo", "v1", "dir");
        check(target.Matches("Repo", "repo", "V1", "REPO", ""), "optional version preference");
        check(!target.Matches("repo", "repo", "v2", "repo", ""), "picker moved");
        check(!target.Matches("repo", "repo", "v1", "repo", "v2"), "saved version moved");
        check(!target.Matches("repo", "repo", "v1", "other", "v1"), "saved repo moved");
        check(!(target with { Directory = " " }).Matches("repo", "repo", "v1", "repo", ""), "missing install");
        check(!(target with { Repo = "@local" }).Matches("@local", "@local", "v1", "@local", ""), "local excluded");
        check(GraphicsTarget.Eligibility(60, 30, "RTX 4070", "RTX 4070") == GraphicsEligibility.NoAdvice, "old FPS target");
        check(GraphicsTarget.Eligibility(60, 60, "RTX 4070", "RTX 4070 Laptop GPU") == GraphicsEligibility.DifferentGpu, "mobile mismatch");
        check(GraphicsTarget.Eligibility(60, 60, "RTX 4070", "NVIDIA GeForce RTX 4070") == GraphicsEligibility.Ready, "local GPU");
        var selected = target;
        var flow = new GraphicsReview();
        var ports = new LauncherPortOperation();
        var sample = new GraphicsPreview("repo", "v1", "dir", new() { Id = "id" },
            new() { ["quality"] = "low" }, ["quality"]);
        int saves = 0, trials = 0;
        Task<string?> Run(bool trial = false, Func<GraphicsPreview, Task<bool>>? confirm = null,
            Func<GraphicsPreview>? preview = null, bool allow = true, CancellationToken token = default) =>
            flow.RunAsync(trial, ports, () => selected == target, () => false,
                () => Task.FromResult<GraphicsPreview?>(preview?.Invoke() ?? sample),
                confirm ?? (_ => Task.FromResult(true)),
                _ => { check(ports.IsBusy, "exclusive save"); saves++; return allow; },
                (_, _, _) => { check(!ports.IsBusy, "trial launch owns its lock"); trials++; return Task.CompletedTask; }, token);

        var pending = new TaskCompletionSource<bool>();
        var first = Run(confirm: _ => pending.Task);
        check(!ports.IsBusy && await Run() is null, "review skips reentry without holding port");
        pending.SetResult(false);
        check(await first is null && saves == 0, "declined review");
        foreach (bool trial in new[] { true, false })
        {
            check(await Run(trial, _ =>
            {
                selected = target with { Directory = "other" };
                return Task.FromResult(true);
            }) is null && !ports.IsBusy && saves == 0 && trials == 0, "stale directory during confirmation");
            selected = target;
        }
        int reads = 0;
        check(await Run(preview: () => ++reads == 1 ? sample : sample with { Version = "v2" }) == "GraphicsChanged",
            "review rejects changed version");
        reads = 0;
        check(await Run(true, preview: () => ++reads == 1 ? sample : sample with { Lines = ["changed"] }) == "GraphicsChanged",
            "review rejects changed diff");
        using var stop = new CancellationTokenSource();
        check(await Run(confirm: _ => { stop.Cancel(); return Task.FromResult(true); }, token: stop.Token) is null,
            "cancel during confirmation");
        reads = 0;
        try { await Run(preview: () => ++reads == 1 ? sample : throw new IOException()); }
        catch (IOException) { check(!ports.IsBusy, "review releases lease on failed recheck"); }
        check(trials == 0 && saves == 0, "no effects after rejected reviews");
        check(await Run(allow: false) == "GraphicsFailed", "review persists failure");
        check(await Run() == "GraphicsSaved" && saves == 2, "retry after failure");
        check(await Run(true) is null && trials == 1 && saves == 2, "trial does not save");
    }
}
