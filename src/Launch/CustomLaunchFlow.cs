using System.ComponentModel;
using System.IO;

namespace LauncherVI;

internal readonly record struct CustomLaunchFailure(string Stage, Exception? Error, int? Code, double? Seconds);

// One flow per request. The process watcher outlives this preparation.
internal sealed class CustomLaunchFlow(LaunchPreparation preparation, ModuleLifetime lifetime,
    Action<CustomLaunchFailure> report)
{
    private bool _reported;
    internal string Stage { get; set; } = "launch-plan";

    internal void Fail(string stage, int? code = null, Exception? error = null)
    {
        if (_reported || preparation.ForceStopped || lifetime.Token.IsCancellationRequested) return;
        _reported = true;
        lifetime.TryRun("launch.custom.report", () => report(new(stage, error, code,
            (DateTime.UtcNow - preparation.StartedAt)?.TotalSeconds)));
    }

    // Register before starting the process. A cancelled preparation must still
    // hand the original launch and cloud context to the exit observer.
    internal async Task TrackAsync(Func<Task> start, Func<bool> attached, Func<Task> observe)
    {
        try { await start(); }
        finally
        {
            if (attached()) _ = lifetime.CompleteAsync("game.exit", observe);
        }
    }

    internal async Task RunAsync(Func<CancellationToken, Task> start, Func<bool> obsolete,
        Action watch, Func<string, Task> showError, Func<Task> restore)
    {
        if (preparation.Active || lifetime.Token.IsCancellationRequested) return;
        var token = preparation.Begin(lifetime.Token);
        try
        {
            await start(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || obsolete()) { }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            if (token.IsCancellationRequested || obsolete() || preparation.ForceStopped) return;
            Fail(Stage, error: error);
            await lifetime.RunAsync("launch.custom.error", () => showError(error.Message));
        }
        finally
        {
            preparation.Finish(() => lifetime.Cleanup("launch.watch", watch));
            await lifetime.CompleteAsync("launch.custom.restore", restore);
        }
    }
}
