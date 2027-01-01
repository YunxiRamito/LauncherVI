using System.Diagnostics;

namespace LauncherVI;

// Each exchange owns its clock. Only the last host wait resumes the execution clock.
internal sealed class CallbackBudget(TimeSpan execution, TimeSpan total)
{
    internal static readonly TimeSpan HostLimit = TimeSpan.FromMinutes(3);
    internal CallbackBudget() : this(TimeSpan.FromSeconds(5), HostLimit) { }

    private readonly Stopwatch _running = Stopwatch.StartNew();
    private TaskCompletionSource? _resume;
    private int _hostWaits;

    private void Pause()
    {
        lock (_running)
        {
            if (++_hostWaits != 1) return;
            _running.Stop();
            _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void Resume()
    {
        lock (_running)
        {
            if (--_hostWaits != 0) return;
            _running.Start();
            _resume!.SetResult();
            _resume = null;
        }
    }

    internal static void Post(SynchronizationContext ui, SendOrPostCallback dispatch, CallbackBudget? budget)
    {
        // A dispatcher can invoke inline or reject a callback after queuing it.
        int claimed = 0;
        budget?.Pause();
        bool Claim()
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return false;
            budget?.Resume();
            return true;
        }
        try { ui.Post(state => { if (Claim()) dispatch(state); }, null); }
        catch { Claim(); throw; }
    }

    // Waiting on dispatcher initialization or user input is not plugin execution.
    // Callers own the narrower deadline for the operation. The total limit still applies.
    internal async Task<T> HostWaitAsync<T>(Func<Task<T>> wait)
    {
        Pause();
        try { return await wait(); }
        finally { Resume(); }
    }

    internal async Task<T> WaitAsync<T>(Task<T> pending, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            TimeSpan remaining;
            Task? resume;
            lock (_running)
            {
                remaining = execution - _running.Elapsed;
                resume = _resume?.Task;
            }
            var limit = total - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero || limit <= TimeSpan.Zero) throw new TimeoutException();
            if (resume != null)
            {
                if (await Task.WhenAny(resume, pending).WaitAsync(limit, token).ConfigureAwait(false) == pending)
                    return await pending.ConfigureAwait(false);
                continue;
            }

            if (remaining > limit) remaining = limit;
            if (remaining < TimeSpan.FromMilliseconds(1)) remaining = TimeSpan.FromMilliseconds(1);
            try { return await pending.WaitAsync(remaining, token).ConfigureAwait(false); }
            catch (TimeoutException) when (!pending.IsCompleted) { }
        }
    }
}
