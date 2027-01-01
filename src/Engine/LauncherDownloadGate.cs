using System.Diagnostics;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// One pause switch per task, one bandwidth budget per process. ExecutionContext
/// carries the task into concurrent range requests. Only a live response body
/// can be paused, never a queued install, hash check or filesystem commit.
/// </summary>
internal sealed class LauncherDownloadGate
{
    private static readonly AsyncLocal<Binding?> Current = new();
    private static readonly object Sync = new();
    private readonly Dictionary<string, Binding> _active = new(StringComparer.Ordinal);
    internal event Action? ActivityChanged;

    private void NotifyActivity()
    {
        if (ActivityChanged is not { } listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception error)
            {
                try { Trace.TraceWarning($"Transfer listener failed ({error.GetType().Name})"); }
                catch (Exception) { /* A diagnostic sink can also fail. */ }
            }
        }
    }

    internal static bool IsBound => Current.Value is { Closed: false };
    private static int _limit;
    private static long _next;
    private static TaskCompletionSource _changed = NewSignal();

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Binding(LauncherDownloadGate owner, string id, Binding? parent) : IDisposable
    {
        internal LauncherDownloadGate Owner => owner;
        internal string Id => id;
        internal volatile bool Closed;
        internal readonly HashSet<Body> Streams = [];
        internal TaskCompletionSource? Paused;
        internal volatile bool Shaped;

        public void Dispose()
        {
            if (Current.Value == this) Current.Value = parent;
            lock (owner._active)
            {
                if (Closed) return;
                Closed = true;
                if (owner._active.GetValueOrDefault(id) != this) return;
                owner.SetPaused(id, false);
                owner._active.Remove(id);
            }
            owner.NotifyActivity();
        }
    }

    internal IDisposable Bind(string taskId) =>
        Current.Value = new Binding(this, taskId, Current.Value);

    internal Dictionary<string, bool> Snapshot()
    {
        lock (_active) return _active.ToDictionary(pair => pair.Key, pair => pair.Value.Paused != null, StringComparer.Ordinal);
    }

    internal bool CanPause(string taskId)
    {
        lock (_active) return _active.ContainsKey(taskId);
    }

    internal bool IsPaused(string taskId)
    {
        lock (_active) return _active.TryGetValue(taskId, out var task) && task.Paused != null;
    }

    internal void SetPaused(string taskId, bool paused)
    {
        lock (_active)
        {
            if (!_active.TryGetValue(taskId, out var task) || (task.Paused != null) == paused) return;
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
    internal static bool Shaped => Current.Value is { Closed: false } task && (LimitMbps != 0 || task.Shaped);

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
            if (Current.Value is { Closed: false } task) task.Shaped = true;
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
            lock (_task.Owner._active)
            {
                if (_task.Closed)
                {
                    _task = null;
                    return;
                }
                if (_task.Owner._active.TryGetValue(_task.Id, out var previous) && previous != _task)
                {
                    previous.Closed = true;
                    _task.Owner.SetPaused(_task.Id, false);
                }
                first = _task.Streams.Count == 0;
                _task.Streams.Add(this);
                _task.Owner._active[_task.Id] = _task;
            }
            if (first) _task.Owner.NotifyActivity();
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
                lock (_task?.Owner._active ?? Sync)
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
                lock (_task?.Owner._active ?? Sync)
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
            lock (_task.Owner._active)
            {
                if (!_task.Streams.Remove(this) || _task.Streams.Count != 0) return;
                if (_task.Owner._active.GetValueOrDefault(_task.Id) != _task) return;
                _task.Owner._active.Remove(_task.Id);
                _task.Paused?.TrySetResult();
                _task.Paused = null;
            }
            _task.Owner.NotifyActivity();
        }
    }
}
