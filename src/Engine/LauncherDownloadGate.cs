using System.Diagnostics;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// One pause switch per task, one bandwidth budget per process. ExecutionContext
/// carries the task into concurrent range requests. Only a live response body
/// can be paused, never a queued install, hash check or filesystem commit.
/// </summary>
internal static class LauncherDownloadGate
{
    private static readonly AsyncLocal<Binding?> Current = new();
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Binding> Active = new(StringComparer.Ordinal);
    internal static event Action? ActivityChanged;
    internal static bool IsBound => Current.Value != null;
    private static int _limit;
    private static long _next;
    private static TaskCompletionSource _changed = NewSignal();

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Binding(string id, Binding? parent) : IDisposable
    {
        internal string Id => id;
        internal readonly HashSet<Body> Streams = [];
        internal TaskCompletionSource? Paused;
        internal volatile bool Shaped;

        public void Dispose()
        {
            Current.Value = parent;
            SetPaused(id, false);
        }
    }

    internal static IDisposable Bind(string taskId) =>
        Current.Value = new Binding(taskId, Current.Value);

    internal static bool CanPause(string taskId)
    {
        lock (Sync) return Active.ContainsKey(taskId);
    }

    internal static bool IsPaused(string taskId)
    {
        lock (Sync) return Active.TryGetValue(taskId, out var task) && task.Paused != null;
    }

    internal static void SetPaused(string taskId, bool paused)
    {
        lock (Sync)
        {
            if (!Active.TryGetValue(taskId, out var task) || (task.Paused != null) == paused) return;
            if (paused)
            {
                task.Shaped = true;
                task.Paused = NewSignal();
            }
            else
            {
                task.Paused!.TrySetResult();
                task.Paused = null;
            }
            foreach (var body in task.Streams) body.UpdateReadDeadline(paused);
        }
    }

    // A user-imposed delay is not a slow mirror sample.
    internal static bool Shaped => Current.Value is { } task && (LimitMbps != 0 || task.Shaped);

    // UI values are whole MiB/s, zero removes the cap immediately.
    internal static int LimitMbps
    {
        get => Volatile.Read(ref _limit);
        set
        {
            lock (Sync)
            {
                int limit = Math.Max(0, value);
                if (_limit == limit) return;
                Volatile.Write(ref _limit, limit);
                _next = 0;
                _changed.TrySetResult();
                _changed = NewSignal();
            }
        }
    }

    private static async ValueTask PaceAsync(int bytes, CancellationToken token)
    {
        if (bytes == 0 || LimitMbps == 0) return;
        Task changed;
        TimeSpan delay;
        lock (Sync)
        {
            if (_limit == 0) return;
            if (Current.Value is { } task) task.Shaped = true;
            long now = Stopwatch.GetTimestamp();
            long ticks = (long)Math.Ceiling(bytes * (double)Stopwatch.Frequency / (_limit * 1048576d));
            // Carry short timer rounding errors into the next chunk, but never
            // build up idle credit for a large burst after a pause.
            _next = Math.Max(_next, now - Stopwatch.Frequency / 100) + ticks;
            if (_next <= now) return;
            delay = Stopwatch.GetElapsedTime(now, _next);
            changed = _changed.Task;
        }
        await Task.WhenAny(changed, Task.Delay(delay, token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    // Owns only the idle timer, not the linked cancellation source or the stream.
    internal sealed class Body : IDisposable
    {
        private readonly Binding? _task = Current.Value;
        private readonly CancellationTokenSource _idle;
        private readonly TimeSpan _timeout;
        private bool _reading;

        internal Body(CancellationTokenSource idle, TimeSpan timeout)
        {
            _idle = idle;
            _timeout = timeout;
            _idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (_task is null) return;
            bool first;
            lock (Sync)
            {
                first = _task.Streams.Count == 0;
                _task.Streams.Add(this);
                Active[_task.Id] = _task;
            }
            if (first) ActivityChanged?.Invoke();
        }

        internal void UpdateReadDeadline(bool paused)
        {
            if (_reading) _idle.CancelAfter(paused ? Timeout.InfiniteTimeSpan : _timeout);
        }

        private async ValueTask WaitAsync(bool beginRead)
        {
            while (true)
            {
                Task paused;
                lock (Sync)
                {
                    if (_task?.Paused is not { } signal)
                    {
                        if (beginRead)
                        {
                            _reading = true;
                            _idle.CancelAfter(_timeout);
                        }
                        return;
                    }
                    paused = signal.Task;
                }
                await paused.WaitAsync(_idle.Token).ConfigureAwait(false);
            }
        }

        internal async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer)
        {
            _idle.Token.ThrowIfCancellationRequested();
            await WaitAsync(beginRead: true).ConfigureAwait(false);
            int read;
            try { read = await stream.ReadAsync(buffer, _idle.Token).ConfigureAwait(false); }
            finally
            {
                lock (Sync)
                {
                    _reading = false;
                    _idle.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
            // Only task-center transfers share the cap. LauncherNet also serves
            // untracked interface assets, including repository icons.
            if (_task != null) await PaceAsync(read, _idle.Token).ConfigureAwait(false);
            // Do not publish a chunk or EOF if paused during an in-flight read.
            await WaitAsync(beginRead: false).ConfigureAwait(false);
            _idle.Token.ThrowIfCancellationRequested();
            return read;
        }

        public void Dispose()
        {
            if (_task is null) return;
            lock (Sync)
            {
                if (!_task.Streams.Remove(this) || _task.Streams.Count != 0) return;
                Active.Remove(_task.Id);
                _task.Paused?.TrySetResult();
                _task.Paused = null;
            }
            ActivityChanged?.Invoke();
        }
    }
}
