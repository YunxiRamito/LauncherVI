using LauncherVI.Engine;

int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    ++checks;
}

var tasks = new LauncherUpdateCoordinator();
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
Console.WriteLine($"Task center checks passed: {checks}");

// The production slot pool reads this value only when a download claims a slot.
namespace LauncherVI.Engine
{
    internal static class UpdateSettings
    {
        public static int NormalizeMaxConcurrency(int value) => value;
    }

    internal static class LauncherRuntime
    {
        public static class Settings
        {
            public static class Updates
            {
                public const int MaxConcurrency = 2;
            }
        }
    }
}
