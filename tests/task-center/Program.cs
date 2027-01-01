using LauncherVI.Engine;

int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    ++checks;
}

var leftOwner = new LauncherUpdateCoordinator(() => 1);
var rightOwner = new LauncherUpdateCoordinator(() => 1);
int leftEvents = 0, rightEvents = 0;
leftOwner.Downloads.ActivityChanged += () => leftEvents++;
rightOwner.Downloads.ActivityChanged += () => rightEvents++;
using (var left = leftOwner.Track("repo", "A"))
using (var right = rightOwner.Track("repo", "B"))
using (var idleA = new CancellationTokenSource())
using (var idleB = new CancellationTokenSource())
using (left.BindDownload())
using (var bodyA = new LauncherDownloadGate.Body(idleA, TimeSpan.FromSeconds(10)))
{
    using (right.BindDownload())
    using (var bodyB = new LauncherDownloadGate.Body(idleB, TimeSpan.FromSeconds(10)))
    {
        leftOwner.Downloads.SetPaused(right.Id, true);
        Check(!rightOwner.Downloads.IsPaused(right.Id) && leftEvents == 1 && rightEvents == 1,
            "foreign task ID cannot control another coordinator");
        leftOwner.Downloads.SetPaused(left.Id, true);
        Check(leftOwner.Downloads.IsPaused(left.Id) && !rightOwner.Downloads.IsPaused(right.Id),
            "first coordinator pause must not affect second");
        leftOwner.Downloads.SetPaused(left.Id, false);
        rightOwner.Downloads.SetPaused(right.Id, true);
        Check(!leftOwner.Downloads.IsPaused(left.Id) && rightOwner.Downloads.IsPaused(right.Id),
            "second coordinator pause must not affect first");
        leftOwner.Downloads.SetPaused(left.Id, true);
    }
    Check(!rightOwner.Downloads.CanPause(right.Id) && leftOwner.Downloads.IsPaused(left.Id),
        "closing second transfer preserves first pause");
    leftOwner.Downloads.SetPaused(left.Id, false);
    Check(leftOwner.Downloads.CanPause(left.Id) && !leftOwner.Downloads.IsPaused(left.Id),
        "first transfer can resume independently");
}

Check(leftEvents == 2 && rightEvents == 2, "transfer events go only to their owning coordinator");
using (var idle = new CancellationTokenSource())
{
    var old = leftOwner.Downloads.Bind("shared");
    using var oldBody = new LauncherDownloadGate.Body(idle, TimeSpan.FromSeconds(10));
    ExecutionContext? captured = ExecutionContext.Capture();
    leftOwner.Downloads.SetPaused("shared", true);
    var pendingRead = oldBody.ReadAsync(Stream.Null, new byte[1]).AsTask();
    Check(!pendingRead.IsCompleted, "old response paused before rebinding");
    using var current = leftOwner.Downloads.Bind("shared");
    using var currentBody = new LauncherDownloadGate.Body(idle, TimeSpan.FromSeconds(10));
    Check(await pendingRead.WaitAsync(TimeSpan.FromSeconds(2)) == 0, "replacement releases old waiter");
    leftOwner.Downloads.SetPaused("shared", true);
    old.Dispose();
    oldBody.Dispose();
    ExecutionContext.Run(captured!, _ =>
    {
        using var late = new LauncherDownloadGate.Body(idle, TimeSpan.FromSeconds(10));
        Check(!LauncherDownloadGate.IsBound, "late context cannot reopen disposed binding");
    }, null);
    Check(leftOwner.Downloads.IsPaused("shared"), "stale stream cannot remove a new binding");
}

foreach (var state in new[] { "failure", "replaced", "cancelled", "ready" })
{
    var entries = new List<string> { "repository" };
    using var stop = new CancellationTokenSource();
    int faults = 0;
    bool current = true;
    async Task<string> Discover(List<string> staged)
    {
        staged.Clear();
        staged.Add("workshop");
        await Task.Yield();
        if (state == "failure") throw new IOException("registry unavailable");
        if (state == "replaced") current = false;
        if (state == "cancelled") stop.Cancel();
        return "catalog";
    }
    string? catalog = null;
    try
    {
        catalog = await LauncherVI.LaunchExtraQueue.IncludeWorkshopAsync(entries, Discover, () => current,
            _ => faults++, stop.Token);
        Check(state != "cancelled", "cancellation takes precedence over a finished optional scan");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Check(faults == (state == "failure" ? 1 : 0) && (state == "ready"
        ? catalog == "catalog" && entries.SequenceEqual(["workshop"])
        : catalog == null && entries.SequenceEqual(["repository"])), "atomic workshop selection " + state);
}

var batch = new LauncherUpdateCoordinator(() => 1);
using var batchStop = new CancellationTokenSource();
IEnumerable<(int, string, string)> Interrupted(bool cancel)
{
    yield return (1, "first", "one");
    if (!cancel) throw new IOException("catalog unavailable");
    batchStop.Cancel();
    yield return (2, "second", "two");
}
foreach (bool cancel in new[] { false, true })
{
    try
    {
        LauncherVI.LaunchExtraQueue.Register(batch, "repo", Interrupted(cancel), "queued", batchStop.Token);
        throw new InvalidOperationException("interrupted batch accepted");
    }
    catch (IOException) when (!cancel) { }
    catch (OperationCanceledException) when (cancel) { }
    Check(batch.GetSummary().ActiveCount == 0 && !batch.HasActiveContentTransfer,
        "partial batch releases all handles");
}
var retry = LauncherVI.LaunchExtraQueue.Register(batch, "repo", new[] { (3, "next", "retry") }, "queued", default);
Check(batch.GetSummary().ActiveCount == 1, "next batch takes ownership");
retry.Single().Handle.Dispose();

int limit = 1;
var tasks = new LauncherUpdateCoordinator(() => limit);
var independent = new LauncherUpdateCoordinator(() => 1);
using (var busy = await tasks.AcquireSlotAsync(default))
using (var other = await independent.AcquireSlotAsync(default))
{
    var queued = tasks.AcquireSlotAsync(default);
    var separate = independent.AcquireSlotAsync(default);
    Check(!queued.IsCompleted && !separate.IsCompleted, "each pool queues its second transfer");
    limit = 2;
    tasks.NotifyConcurrencyChanged();
    using var granted = await queued.WaitAsync(TimeSpan.FromSeconds(2));
    Check(!separate.IsCompleted, "raising one limit cannot wake a second pool");
    other.Dispose();
    using var next = await separate.WaitAsync(TimeSpan.FromSeconds(2));
}
int calls = 0;
void Observe() => ++calls;
void ClosedWindow() => throw new ObjectDisposedException("test observer");
tasks.Changed += ClosedWindow;
tasks.Changed += Observe;
using var save = tasks.Track("save", "Backup", isUpdate: false, canCancel: false);
Check(calls == 1 && tasks.GetSummary().ActiveCount == 1, "throwing observer cannot break Track");
Check(!tasks.Cancel(save.Id) && !save.Token.IsCancellationRequested, "cannot cancel during a protected write");
save.ReportStatus("archiving", 75);
save.Complete();
Check(!tasks.Cancel(save.Id) && !tasks.GetSnapshots().Single().IsError, "successful backup is immutable");
tasks.Changed -= ClosedWindow;
tasks.Changed -= Observe;
Check(calls == 3, "observer receives changes despite failing peer");
using var download = tasks.Track("repo", "Repo", "1.0", "OWNER/Repo");
using var waiting = tasks.Track("mod", "Queued mod", repo: "owner/repo");
waiting.ReportQueued("queued");
Check(calls == 3, "unsubscribed observers do not receive progress");
Check(tasks.HasActiveContentTransfer && tasks.IsRepoUpdating("Owner/Repo"), "content task has ownership");
Check(tasks.GetSnapshots().Select(t => t.Id).SequenceEqual([download.Id, waiting.Id, save.Id]),
    "running, waiting and recently completed are separated");
Check(tasks.GetSummary().AveragePercent == 0, "new download excludes previous session history");
download.ReportBytes(93, 100);
download.ReportBytes(0, 100);
Check(tasks.GetSummary().AveragePercent == 46.5, "out of order samples remain monotonic");
download.ReportBytes(0, 100, restart: true);
Check(tasks.GetSummary().AveragePercent == 0, "retry clears the previous attempt even at identical size");
download.ReportBytes(40, 100);
download.ReportStatus("verify", double.NaN);
Check(tasks.GetSummary().AveragePercent == 20, "invalid samples do not poison total progress");
Check(tasks.Cancel(waiting.Id) && waiting.Token.IsCancellationRequested && !tasks.Cancel(waiting.Id),
    "cancel only targets selected job once");
waiting.Complete(false, "cancelled");
var cancelled = tasks.GetSnapshots().Single(task => task.Id == waiting.Id);
Check(cancelled.IsCancelled && !cancelled.IsQueued && !cancelled.IsError && !cancelled.CanCancel,
    "cancellation is not a failure");
Check(tasks.IsRepoUpdating("owner/repo") && tasks.GetSummary().AveragePercent == 40,
    "cancelling a sibling keeps the remaining task live");
tasks.ClearCompleted();
Check(tasks.GetSnapshots().Single().Id == download.Id, "history cleanup preserves active task");
download.Complete(false, "offline");
download.ReportBytes(100, 100);
download.ReportStatus("late");
download.Complete();
var failed = tasks.GetSnapshots().Single();
Check(failed.IsError && failed.Status == "offline" && failed.BytesReceived == 40 && failed.FinishedAt != null,
    "late results cannot overwrite failures");
Check(!tasks.IsRepoUpdating("owner/repo") && !tasks.HasActiveContentTransfer, "release repository on failure");
using var shader = tasks.Track("shader", "Precompile", isUpdate: false);
Check(!tasks.HasActiveContentTransfer && tasks.GetSummary().ActiveCount == 1, "shader job is not a download");
for (int i = 0; i < 50; ++i)
{
    using var item = tasks.Track("verify", "Check");
    item.Complete();
}
Check(tasks.GetSummary() is { ActiveCount: 1, TotalCount: 25 }, "retain at most 24 terminal rows and all live tasks");
shader.Cancelled("cancelled by parent");
Check(tasks.GetSnapshots().Any(t => t.Id == shader.Id && t.IsCancelled && !t.IsError), "external cancellation");
tasks.ClearCompleted();
Check(tasks.GetSummary() is { ActiveCount: 0, TotalCount: 0 }, "empty state");
using var parent = new CancellationTokenSource();
using (var extra = tasks.Track("extra", "Files", parent: parent.Token))
{
    parent.Cancel();
    Check(tasks.GetSnapshots().Single().IsActive, "parent cancellation waits for pending writes");
}
Check(tasks.GetSnapshots().Single() is { IsError: false, IsCancelled: true }, "parent cancellation is not failure");
using (var installed = tasks.Track("repo", "Installed", parent: parent.Token))
    installed.Complete(true);
Check(tasks.GetSnapshots().Single(t => t.Kind == "repo") is { IsCancelled: false, IsError: false },
    "completed install survives parent cancellation");
var pool = new LauncherUpdateCoordinator(() => 1);
using var slow = pool.Track("repo", "slow");
using var peer = pool.Track("repo", "peer");
using var resume = new ManualResetEventSlim();
var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var callback = slow.Token.Register(() =>
{
    entered.TrySetResult();
    resume.Wait(TimeSpan.FromSeconds(6));
    throw new IOException();
});
var cancelling = Task.Run(() => pool.Cancel(slow.Id));
try
{
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(await cancelling.WaitAsync(TimeSpan.FromSeconds(2)) && slow.Token.IsCancellationRequested,
        "cancel returns while subscriber is blocked");
    Check(!slow.TryHandoff("verified"), "blocked cancellation rejects verified handoff");
    Check(!slow.TrySkip("skipped"), "task cancellation prevents skip-and-launch");
    using var skipped = pool.Track("shader", "optional", isUpdate: false);
    Check(skipped.TrySkip("skipped") && !pool.Cancel(skipped.Id) &&
        pool.GetSnapshots().Single(t => t.Id == skipped.Id) is { IsCancelled: true, IsError: false, Status: "skipped" },
        "skip hands off without claiming compiler success or failure");
    using var accepted = pool.Track("launcher", "accepted");
    Check(accepted.TryHandoff("verified") && !pool.Cancel(accepted.Id),
        "handoff rejects later cancellation");
    Check(pool.Cancel(peer.Id) && peer.Token.IsCancellationRequested, "peer remains cancellable");
}
finally { resume.Set(); }
bool notified = false;
pool.Changed += () => throw new IOException();
pool.Changed += () => notified = true;
using var listener = new BrokenListener();
System.Diagnostics.Trace.Listeners.Add(listener);
try { slow.Cancelled("cancelled"); }
finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
Check(notified, "observer and logger failures do not suppress a healthy observer");
Console.WriteLine($"Task center checks passed: {checks}");

// The production slot pool reads this value only when a download claims a slot.
namespace LauncherVI.Engine
{
    internal static class UpdateSettings
    {
        public static int NormalizeMaxConcurrency(int value) => value;
    }
}


sealed class BrokenListener : System.Diagnostics.TraceListener
{
    public override void Write(string? message) => throw new IOException();
    public override void WriteLine(string? message) => throw new IOException();
}
