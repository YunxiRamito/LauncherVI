using System.Collections.Concurrent;

namespace LauncherVI.Engine;

internal sealed record UpdateTaskSnapshot(
    string Id,
    string Kind,
    string Title,
    string Subtitle,
    double Percent,
    long BytesReceived,
    long TotalBytes,
    double SpeedBytesPerSecond,
    string Status,
    bool IsActive,
    bool IsError,
    bool IsCancelling,
    DateTime StartedAt);

/// <summary>
/// Coordinates concurrent repository and workshop mod updates:
/// - Shared dynamic concurrency slot pool (controlled by <see cref="UpdateSettings.MaxConcurrency"/>).
/// - Per-repository write lock so downloads for the same repo run in parallel,
///   while directory writes/commits serialize safely.
/// - Live task registry with smoothed per-item download speed for the expandable title-bar list.
/// </summary>
internal sealed class LauncherUpdateCoordinator
{
    private readonly object _slotGate = new();
    private readonly Queue<SlotWaiter> _waiters = new();
    private int _activeSlots;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoWriteLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskEntry> _tasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _activeRepos = new(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    internal event Action? Changed;

    internal static int EffectiveMaxConcurrency() =>
        UpdateSettings.NormalizeMaxConcurrency(LauncherRuntime.Settings.Updates.MaxConcurrency);

    /// <summary>Called when the user changes MaxConcurrency so queued waiters start immediately.</summary>
    internal void NotifyConcurrencyChanged()
    {
        lock (_slotGate)
            ReleaseNextWaitersLocked();
    }

    internal Task<IDisposable> AcquireSlotAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_slotGate)
        {
            if (_activeSlots < EffectiveMaxConcurrency())
            {
                _activeSlots++;
                return Task.FromResult<IDisposable>(new SlotLease(this));
            }
            var waiter = new SlotWaiter(cancellation);
            _waiters.Enqueue(waiter);
            if (cancellation.CanBeCanceled)
                waiter.Registration = cancellation.Register(() => waiter.TryCancel());
            return waiter.Task;
        }
    }

    private void ReleaseSlot()
    {
        lock (_slotGate)
        {
            if (_activeSlots > 0) _activeSlots--;
            ReleaseNextWaitersLocked();
        }
    }

    private void ReleaseNextWaitersLocked()
    {
        int limit = EffectiveMaxConcurrency();
        while (_activeSlots < limit && _waiters.Count > 0)
        {
            var waiter = _waiters.Dequeue();
            if (waiter.TryGrant(new SlotLease(this)))
                _activeSlots++;
        }
    }

    internal async Task<IDisposable> AcquireRepoWriteLockAsync(string repo, CancellationToken cancellation)
    {
        string key = NormalizeRepoKey(repo);
        if (key.Length == 0)
            return NoopLease.Instance;
        var gate = _repoWriteLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        return new SemaphoreLease(gate);
    }

    internal bool IsRepoUpdating(string repo)
    {
        string key = NormalizeRepoKey(repo);
        return key.Length > 0 && _activeRepos.TryGetValue(key, out int count) && count > 0;
    }

    internal UpdateTaskHandle Track(string kind, string title, string subtitle = "", string repo = "")
    {
        int id = Interlocked.Increment(ref _counter);
        string key = $"{kind}-{id}";
        string repoKey = NormalizeRepoKey(repo);
        if (repoKey.Length > 0)
            _activeRepos.AddOrUpdate(repoKey, 1, (_, c) => c + 1);
        var entry = new TaskEntry(key, kind, title, subtitle, repoKey);
        _tasks[key] = entry;
        Changed?.Invoke();
        return new UpdateTaskHandle(this, entry);
    }

    internal IReadOnlyList<UpdateTaskSnapshot> GetSnapshots() =>
        _tasks.Values
            .Select(e => e.Snapshot())
            .OrderByDescending(s => s.IsActive)
            .ThenByDescending(s => s.StartedAt)
            .ToList();

    internal (int ActiveCount, int TotalCount, double AveragePercent, double TotalSpeedBps) GetSummary()
    {
        int active = 0;
        int total = 0;
        long totalBytesSum = 0;
        long receivedBytesSum = 0;
        double noSizePercentSum = 0;
        int noSizeCount = 0;
        double speedSum = 0;
        foreach (var entry in _tasks.Values)
        {
            var snap = entry.Snapshot();
            total++;
            if (snap.IsActive)
            {
                active++;
                speedSum += snap.SpeedBytesPerSecond;
                if (snap.TotalBytes > 0)
                {
                    totalBytesSum += snap.TotalBytes;
                    receivedBytesSum += Math.Clamp(snap.BytesReceived, 0, snap.TotalBytes);
                }
                else
                {
                    noSizePercentSum += snap.Percent;
                    noSizeCount++;
                }
            }
        }
        double avg;
        if (active == 0)
            avg = total > 0 ? 100 : 0;
        else if (totalBytesSum > 0 && noSizeCount == 0)
            avg = Math.Clamp((double)receivedBytesSum / totalBytesSum * 100d, 0, 100);
        else if (totalBytesSum > 0)
        {
            double bytePct = Math.Clamp((double)receivedBytesSum / totalBytesSum * 100d, 0, 100);
            double noSizePct = noSizePercentSum / noSizeCount;
            avg = (bytePct * (active - noSizeCount) + noSizePct * noSizeCount) / active;
        }
        else
            avg = noSizePercentSum / active;
        return (active, total, avg, speedSum);
    }

    internal bool Cancel(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var entry))
            return false;
        if (!entry.RequestCancel())
            return false;
        Changed?.Invoke();
        return true;
    }

    internal bool HasCompleted => _tasks.Values.Any(e => !e.IsActive);

    internal void ClearCompleted()
    {
        bool removed = false;
        foreach (var (key, entry) in _tasks)
        {
            if (!entry.IsActive && _tasks.TryRemove(key, out _))
                removed = true;
        }
        if (removed) Changed?.Invoke();
    }

    private void CompleteEntry(TaskEntry entry, bool ok, string? status)
    {
        if (!entry.TryComplete(ok, status))
            return;
        if (entry.RepoKey.Length > 0)
        {
            _activeRepos.AddOrUpdate(entry.RepoKey, 0, (_, c) => Math.Max(0, c - 1));
            if (_activeRepos.TryGetValue(entry.RepoKey, out int remain) && remain == 0)
                _activeRepos.TryRemove(new KeyValuePair<string, int>(entry.RepoKey, 0));
        }
        Changed?.Invoke();
    }

    private void RaiseChanged() => Changed?.Invoke();

    private static string NormalizeRepoKey(string? repo) => (repo ?? string.Empty).Trim().ToLowerInvariant();

    internal sealed class UpdateTaskHandle : IDisposable
    {
        private readonly LauncherUpdateCoordinator _owner;
        private readonly TaskEntry _entry;
        private bool _disposed;

        internal UpdateTaskHandle(LauncherUpdateCoordinator owner, TaskEntry entry)
        {
            _owner = owner;
            _entry = entry;
        }

        internal CancellationToken Token => _entry.Token;

        internal void ReportBytes(long received, long total)
        {
            _entry.ReportBytes(received, total);
            _owner.RaiseChanged();
        }

        internal void ReportRatio(double ratio)
        {
            _entry.ReportRatio(ratio);
            _owner.RaiseChanged();
        }

        internal void ReportStatus(string status, double? percent = null)
        {
            _entry.ReportStatus(status, percent);
            _owner.RaiseChanged();
        }

        internal void Complete(bool ok = true, string? status = null)
        {
            _disposed = true;
            _owner.CompleteEntry(_entry, ok, status);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.CompleteEntry(_entry, ok: false, status: null);
        }
    }

    internal sealed class TaskEntry(string id, string kind, string title, string subtitle, string repoKey)
    {
        private readonly object _gate = new();
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private readonly CancellationTokenSource _cancel = new();
        private readonly Queue<(long TickMs, long Bytes)> _samples = new();
        private double _percent;
        private long _received;
        private long _total;
        private double _speedBps;
        private string _status = string.Empty;
        private bool _isActive = true;
        private bool _isError;
        private bool _isCancelling;

        internal string RepoKey { get; } = repoKey;
        internal bool IsActive { get { lock (_gate) return _isActive; } }
        internal CancellationToken Token => _cancel.Token;

        internal bool RequestCancel()
        {
            lock (_gate)
            {
                if (!_isActive || _isCancelling) return false;
                _isCancelling = true;
                _speedBps = 0;
            }
            try { _cancel.Cancel(); }
            catch (ObjectDisposedException) { }
            return true;
        }

        internal void ReportBytes(long received, long total)
        {
            long now = Environment.TickCount64;
            lock (_gate)
            {
                if (!_isActive || _isCancelling) return;
                if (total > 0) _total = total;
                // Keep progress monotonic during retries/source switches so the bar never snaps backwards.
                long effectiveReceived = received >= 0 ? Math.Max(_received, received) : _received;
                if (_total > 0)
                {
                    effectiveReceived = Math.Min(effectiveReceived, _total);
                    double nextPercent = Math.Clamp((double)effectiveReceived / _total * 100d, 0, 100);
                    if (nextPercent > _percent) _percent = nextPercent;
                }
                _received = effectiveReceived;

                _samples.Enqueue((now, _received));
                while (_samples.Count > 2 && now - _samples.Peek().TickMs > 2500)
                    _samples.Dequeue();
                if (_samples.Count >= 2)
                {
                    var oldest = _samples.Peek();
                    long dt = now - oldest.TickMs;
                    long db = _received - oldest.Bytes;
                    if (dt >= 150 && db >= 0)
                        _speedBps = db * 1000d / dt;
                }
            }
        }

        internal void ReportRatio(double ratio)
        {
            lock (_gate)
            {
                if (!_isActive || _isCancelling) return;
                double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) * 100d : 0;
                if (clamped > _percent) _percent = clamped;
            }
        }

        internal void ReportStatus(string status, double? percent = null)
        {
            lock (_gate)
            {
                if (!_isActive) return;
                _status = status ?? string.Empty;
                if (percent.HasValue)
                {
                    double clamped = Math.Clamp(percent.Value, 0, 100);
                    if (clamped > _percent) _percent = clamped;
                }
            }
        }

        internal bool TryComplete(bool ok, string? status)
        {
            lock (_gate)
            {
                if (!_isActive) return false;
                _isActive = false;
                _isError = !ok;
                _isCancelling = false;
                _speedBps = 0;
                if (ok) _percent = 100;
                if (status is not null) _status = status;
                return true;
            }
        }

        internal UpdateTaskSnapshot Snapshot()
        {
            lock (_gate)
            {
                return new UpdateTaskSnapshot(
                    id, kind, title, subtitle,
                    _percent, _received, _total,
                    _isActive && !_isCancelling ? _speedBps : 0,
                    _status, _isActive, _isError, _isCancelling, _startedAt);
            }
        }
    }

    private sealed class SlotWaiter(CancellationToken cancellation)
    {
        private readonly TaskCompletionSource<IDisposable> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Registration { get; set; }
        internal Task<IDisposable> Task => _tcs.Task;

        internal bool TryGrant(IDisposable lease)
        {
            Registration.Dispose();
            // A cancelled waiter never owned a slot. Only a granted lease releases one.
            return _tcs.TrySetResult(lease);
        }

        internal void TryCancel()
        {
            Registration.Dispose();
            _tcs.TrySetCanceled(cancellation);
        }
    }

    private sealed class SlotLease(LauncherUpdateCoordinator owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseSlot();
        }
    }

    private sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                gate.Release();
        }
    }

    private sealed class NoopLease : IDisposable
    {
        internal static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
