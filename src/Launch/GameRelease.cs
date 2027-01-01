namespace LauncherVI;

internal static class GameRelease
{
    internal static void Complete(LaunchSessions.Attempt attempt, int? code, double? seconds,
        ModuleLifetime lifetime, GameSettingsSession.DeferredExit deferred, Func<bool> closed,
        Func<bool> exiting, Action shaders, Action dumps, Action exit, Action availability, Action stop)
    {
        // Resource release must run even after the lifetime stops accepting work.
        if (attempt.Finish(code, seconds, lifetime.Report))
        {
            if (!closed()) lifetime.TryRun("game.shaders", shaders);
            if (!closed()) lifetime.TryRun("game.dumps", dumps);
        }
        if (!closed() && deferred.TryComplete())
        {
            try { exit(); }
            catch (Exception error) { lifetime.Report("game.deferred-exit", error); }
        }
        if (!closed() && !exiting()) lifetime.TryRun("game.availability", availability);
        if (!closed() && !exiting()) lifetime.TryRun("game.stop-button", stop);
    }
}
