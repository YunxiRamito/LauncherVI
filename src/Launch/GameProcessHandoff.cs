using System.Diagnostics;

namespace LauncherVI;

internal readonly record struct StartedGame(Process Process, DateTimeOffset StartedAt);

// A wrapper is a stop target, never a started game. Only a verified child may replace it.
internal static class GameProcessHandoff
{
    internal static async Task<StartedGame?> StartAsync(LaunchSessions.Attempt attempt, Func<Process> start,
        Func<Process, CancellationToken, Task<Process?>>? observeChild, Func<Process, bool> abandoned,
        CancellationToken token, TimeProvider clock, Func<bool>? current = null, DarnerNative? darner = null)
    {
        token.ThrowIfCancellationRequested();
        if (current?.Invoke() == false || !attempt.IsVisible) throw new OperationCanceledException(token);
        var startedAt = clock.GetUtcNow();
        token.ThrowIfCancellationRequested();
        var process = start();
        if (observeChild is null)
        {
            // Cancellation after Process.Start must not leave a live game without an owner.
            attempt.AttachGame(process, process.Id);
            return new StartedGame(process, startedAt);
        }

        attempt.AttachWrapper(process);
        while (true)
        {
            var child = await observeChild(process, token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!attempt.IsVisible || !ReferenceEquals(attempt.Process, process) || abandoned(process))
                    throw new OperationCanceledException(token);
                if (child is null) return null;
                if (darner?.ReplacingWrapper == true)
                {
                    attempt.ReplaceWrapper(child);
                    process = child;
                    continue;
                }
                startedAt = darner is null ? clock.GetUtcNow() : new DateTimeOffset(child.StartTime.ToUniversalTime());
                attempt.AttachGame(child, child.Id, keepWrapperOutput: darner is not null);
                return new StartedGame(child, startedAt);
            }
            finally
            {
                if (child is not null && !ReferenceEquals(attempt.Process, child)) child.Dispose();
            }
        }
    }
}
