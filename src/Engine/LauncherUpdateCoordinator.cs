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
    bool IsUpdate,
    DateTime StartedAt,
    bool CanCancel,
    bool IsCancelled,
    bool IsQueued,
    string RepoKey,
    DateTime? FinishedAt);

/// <summary>
/// Coordinates concurrent repository and workshop mod updates:
/// - Shared dynamic concurrency slot pool (controlled by <see cref="UpdateSettings.MaxConcurrency"/>).
/// - Per-repository write lock so downloads for the same repo run in parallel,
///   while directory writes/commits serialize safely.
/// - Tasks shared by the home page and Settings. Only this session's recent history is retained.
/// </summary>
internal sealed class LauncherUpdateCoordinator(Func<int> concurrencyLimit)
{
    internal LauncherDownloadGate Downloads { get; } = new();
    internal int BandwidthLimit { get => LauncherDownloadGate.LimitMbps; set => LauncherDownloadGate.LimitMbps = value; }

    private readonly object _slotGate = new();
    private readonly Queue<SlotWaiter> _waiters = new();
    private int _activeSlots;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoWriteLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskEntry> _tasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _activeRepos = new(StringComparer.OrdinalIgnoreCase);

    // A progress subscriber may disappear with its window. Publish an immutable list at
    // subscription time so byte reports don't allocate or run callbacks under a lock.
    private readonly object _observerGate = new();
    private volatile Action[] _observers = [];
    internal event Action Changed
    {
        add { lock (_observerGate) _observers = [.. _observers, value]; }
        remove
        {
            lock (_observerGate)
            {
                int index = Array.LastIndexOf(_observers, value);
                if (index >= 0) _observers = [.. _observers[..index], .. _observers[(index + 1)..]];
            }
        }
    }

    private int EffectiveMaxConcurrency() =>
        UpdateSettings.NormalizeMaxConcurrency(concurrencyLimit());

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

    internal UpdateTaskHandle Track(string kind, string title, string subtitle = "", string repo = "",
        bool isUpdate = true, bool canCancel = true, CancellationToken parent = default)
    {
        // The download gate spans windows, so task keys must also be unique across coordinators.
        string key = $"{kind}-{Guid.NewGuid():N}";
        string repoKey = NormalizeRepoKey(repo);
        if (repoKey.Length > 0)
            _activeRepos.AddOrUpdate(repoKey, 1, (_, c) => c + 1);
        var entry = new TaskEntry(key, kind, title, subtitle, repoKey, isUpdate, canCancel);
        _tasks[key] = entry;
        RaiseChanged();
        return new UpdateTaskHandle(this, entry, parent);
    }

    internal IReadOnlyList<UpdateTaskSnapshot> GetSnapshots() =>
        _tasks.Values
            .Select(e => e.Snapshot())
            .OrderByDescending(s => s.IsActive)
            .ThenBy(s => s.IsQueued)
            .ThenByDescending(s => s.FinishedAt)
            .ThenBy(s => s.StartedAt)
            .ToList();

    internal (int ActiveCount, int TotalCount, double AveragePercent, double TotalSpeedBps) GetSummary()
    {
        int active = 0;
        int total = 0;
        double percentSum = 0;
        double speedSum = 0;
        foreach (var entry in _tasks.Values)
        {
            var snap = entry.Snapshot();
            total++;
            if (snap.IsActive)
            {
                active++;
                speedSum += snap.SpeedBytesPerSecond;
                percentSum += Math.Clamp(snap.Percent, 0, 100);
            }
        }
        // Older completed jobs must not make a newly started download appear almost finished.
        double overall = active > 0 ? Math.Clamp(percentSum / active, 0, 100) : 0;
        return (active, total, overall, speedSum);
    }

    internal bool Cancel(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var entry))
            return false;
        if (!entry.RequestCancel())
            return false;
        RaiseChanged();
        return true;
    }

    internal bool HasCompleted => _tasks.Values.Any(e => !e.IsActive);
    internal bool HasActiveContentTransfer => _tasks.Values.Any(e => e.IsContentTransfer && e.IsActive);

    internal void ClearCompleted()
    {
        bool removed = false;
        foreach (var (key, entry) in _tasks)
        {
            if (!entry.IsActive && _tasks.TryRemove(key, out _))
                removed = true;
        }
        if (removed) RaiseChanged();
    }

    private bool CompleteEntry(TaskEntry entry, bool ok, string? status, bool cancelled = false, bool requirePending = false)
    {
        if (!entry.TryComplete(ok, status, cancelled, requirePending))
            return false;
        if (entry.RepoKey.Length > 0)
        {
            _activeRepos.AddOrUpdate(entry.RepoKey, 0, (_, c) => Math.Max(0, c - 1));
            if (_activeRepos.TryGetValue(entry.RepoKey, out int remain) && remain == 0)
                _activeRepos.TryRemove(new KeyValuePair<string, int>(entry.RepoKey, 0));
        }
        const int historyLimit = 24;
        if (_tasks.Count > historyLimit)
        {
            foreach (var old in _tasks.Values.Where(e => !e.IsActive)
                         .OrderByDescending(e => e.FinishedAt).Skip(historyLimit))
                _tasks.TryRemove(old.Id, out _);
        }
        RaiseChanged();
        return true;
    }

    private static void Warn(string source, Exception error)
    {
        try { System.Diagnostics.Trace.TraceWarning("Task {0} failed: {1}", source, error.GetType().Name); }
        catch (Exception failure) when (failure is not OutOfMemoryException) { }
    }

    private void RaiseChanged()
    {
        foreach (var notify in _observers)
        {
            try { notify(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Warn("observer", error);
            }
        }
    }

    private static string NormalizeRepoKey(string? repo) => (repo ?? string.Empty).Trim().ToLowerInvariant();

    internal sealed class UpdateTaskHandle : IDisposable
    {
        private readonly LauncherUpdateCoordinator _owner;
        private readonly TaskEntry _entry;
        private readonly CancellationToken _parent;
        private bool _disposed;

        internal UpdateTaskHandle(LauncherUpdateCoordinator owner, TaskEntry entry, CancellationToken parent)
        {
            _owner = owner;
            _entry = entry;
            _parent = parent;
        }

        internal string Id => _entry.Id;
        internal IDisposable BindDownload() => _owner.Downloads.Bind(Id);
        internal CancellationToken Token => _entry.Token;

        internal void ReportQueued(string status)
        {
            _entry.ReportQueued(status);
            _owner.RaiseChanged();
        }

        internal void Cancelled(string status)
        {
            _disposed = true;
            _owner.CompleteEntry(_entry, ok: false, status, cancelled: true);
        }

        // A skip may continue the parent launch, but never after task-centre cancellation won.
        internal bool TrySkip(string status)
        {
            if (!_owner.CompleteEntry(_entry, ok: false, status, cancelled: true, requirePending: true)) return false;
            _disposed = true;
            return true;
        }

        internal void ReportBytes(long received, long total) => ReportBytes(received, total, restart: false);

        internal void ReportBytes(long received, long total, bool restart)
        {
            _entry.ReportBytes(received, total, restart);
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

        // A verified download is still disposable until it wins the race with Cancel.
        internal bool TryHandoff(string status)
        {
            if (!_owner.CompleteEntry(_entry, true, status, requirePending: true)) return false;
            _disposed = true;
            return true;
        }

        internal void Complete(bool ok = true, string? status = null)
        {
            _disposed = true;
            _owner.CompleteEntry(_entry, ok, status, cancelled: !ok && _parent.IsCancellationRequested);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // The parent may request cancellation during a non-interruptible write.
            // Keep the task active until the work actually unwinds.
            _owner.CompleteEntry(_entry, ok: false, status: null, cancelled: _parent.IsCancellationRequested);
        }
    }

    internal sealed class TaskEntry(string id, string kind, string title, string subtitle, string repoKey, bool isUpdate,
        bool canCancel)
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

        private bool _isQueued;
        private bool _cancelled;
        private DateTime? _finishedAt;
        private long _lastSampleTick;

        internal string Id => id;
        internal string RepoKey => repoKey;
        internal DateTime? FinishedAt { get { lock (_gate) return _finishedAt; } }
        internal bool IsContentTransfer => kind is "repo" or "mod" or "plugin" or "extra" or "theme";

        internal void ReportQueued(string status)
        {
            lock (_gate)
            {
                if (!_isActive || _isCancelling) return;
                _isQueued = true;
                _status = status;
            }
        }
        internal bool IsActive { get { lock (_gate) return _isActive; } }
        internal CancellationToken Token => _cancel.Token;

        internal bool RequestCancel()
        {
            lock (_gate)
            {
                if (!canCancel || !_isActive || _isCancelling) return false;
                _isCancelling = true;
                _speedBps = 0;
            }
            _ = CancelAsync();
            return true;
        }

        private async Task CancelAsync()
        {
            try { await _cancel.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (AggregateException error) { Warn("cancellation callback", error); }
        }

        internal void ReportBytes(long received, long total, bool restart)
        {
            long now = Environment.TickCount64;
            lock (_gate)
            {
                if (!_isActive || _isCancelling) return;
                _isQueued = false;
                _lastSampleTick = now;
                if (restart)
                {
                    _received = _total = 0;
                    _percent = _speedBps = 0;
                    _samples.Clear();
                }
                bool largerFileStarted = total > 0 && total > _total && received < total;
                if (total > 0) _total = total;
                long effectiveReceived = largerFileStarted
                    ? Math.Max(0, received)
                    : (received >= 0 ? Math.Max(_received, received) : _received);
                if (_total > 0)
                {
                    effectiveReceived = Math.Min(effectiveReceived, _total);
                    double nextPercent = Math.Clamp((double)effectiveReceived / _total * 100d, 0, 100);
                    if (largerFileStarted || nextPercent > _percent)
                        _percent = nextPercent;
                }
                _received = effectiveReceived;

                if (largerFileStarted)
                    _samples.Clear();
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
                _isQueued = false;
                double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) * 100d : 0;
                if (clamped > _percent) _percent = clamped;
            }
        }

        internal void ReportStatus(string status, double? percent = null)
        {
            lock (_gate)
            {
                if (!_isActive) return;
                _isQueued = false;
                _status = status ?? string.Empty;
                if (percent.HasValue && double.IsFinite(percent.Value))
                {
                    double clamped = Math.Clamp(percent.Value, 0, 100);
                    if (clamped > _percent) _percent = clamped;
                }
            }
        }

        internal bool TryComplete(bool ok, string? status, bool cancelled, bool requirePending)
        {
            lock (_gate)
            {
                if (!_isActive || (requirePending && _isCancelling)) return false;
                _isActive = false;
                _finishedAt = DateTime.UtcNow;
                _cancelled = !ok && (cancelled || _isCancelling);
                _isError = !ok && !_cancelled;
                _isCancelling = _isQueued = false;
                _samples.Clear();
                _speedBps = 0;
                if (ok) _percent = 100;
                _status = status ?? string.Empty;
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
                    _isActive && !_isCancelling && Environment.TickCount64 - _lastSampleTick <= 3000 ? _speedBps : 0,
                    _status, _isActive, _isError, _isCancelling, isUpdate, _startedAt,
                    canCancel && _isActive, _cancelled, _isQueued, repoKey, _finishedAt);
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
