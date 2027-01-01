namespace LauncherVI;

internal static class GameExitTasks
{
    internal static Task Start(IModuleCompletion lifetime, Func<Task> report, Func<Task> snapshot, Task metrics) =>
        Task.WhenAll(
            lifetime.CompleteAsync("game.report", report),
            lifetime.CompleteAsync("game.snapshot", snapshot),
            lifetime.ObserveAsync("game.metrics", metrics));

    internal static async Task WaitForDeferredExitAsync(Task all)
    {
        if (!Environment.HasShutdownStarted)
            await Task.WhenAny(all, Task.Delay(1000)).ConfigureAwait(false);
    }
}
