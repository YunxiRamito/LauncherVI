namespace LauncherVI;

internal sealed class LauncherThemePack
{
    internal readonly TaskCompletionSource<LauncherThemeSoundPlayer> Loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class LauncherThemeSoundPlayer
{
    internal int Stops;
    internal TaskCompletionSource? Retiring;
    internal bool Play(LauncherThemePack pack, string profile, string action) => Stops == 0;
    internal void Preload(LauncherThemePack pack, string profile) => pack.Loaded.TrySetResult(this);
    internal Task RetireAsync()
    {
        Stops++;
        return Retiring?.Task ?? Task.CompletedTask;
    }
}

internal static class ThemeSoundSessionChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var error = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new ModuleManager(_ => error.TrySetResult());
        var session = new ThemeSoundSession();
        var pack = new LauncherThemePack();
        session.Select(manager.Theme, pack, "skin");
        var first = await pack.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(3));
        first.Retiring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Select(manager.Theme, pack, "skin");
        check(first.Stops == 0, "same sound provider retained");
        var replacement = new LauncherThemePack();
        session.Select(manager.Theme, replacement, "skin");
        var second = await replacement.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check(first.Stops == 1 && !first.Retiring.Task.IsCompleted && session.Play(replacement, "skin", "tick"),
            "new provider ready while old decoder is busy");
        first.Retiring.SetException(new IOException());
        await error.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check(manager.Theme.Health.Failures == 1 && session.Play(replacement, "skin", "tick"), "decoder failure contained");
        second.Retiring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Theme.OnClose("sound", () => session.Close(manager.Theme));
        manager.Dispose();
        session.Close(manager.Theme);
        session.Select(manager.Theme, pack, "skin");
        check(second.Stops == 1 && !session.Play(replacement, "skin", "tick"), "close retires once without waiting");
        second.Retiring.SetResult();
    }
}
