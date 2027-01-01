using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class TrayLifetime
{
    private int _generation;
    private int _closed;

    private int _exitStarted;
    private int _restoreEpoch;
    internal int RestoreEpoch => _restoreEpoch;

    internal void Restore()
    {
        _restoreEpoch++;
        Interlocked.Increment(ref _generation);
    }

    internal void QueueExit(ModuleLifetime owner, Func<Action, bool> enqueue, Action close, Action exit,
        Action? fallback = null)
    {
        void Finish()
        {
            if (Interlocked.Exchange(ref _exitStarted, 1) != 0) return;
            owner.Cleanup("tray.close", close);
            owner.Cleanup("tray.exit", exit);
            if (fallback != null) owner.Cleanup("tray.fallback", fallback);
            else _ = owner.CompleteAsync("tray.fallback", ExitIfStillRunningAsync);
        }

        bool queued = false;
        owner.Cleanup("tray.queueExit", () => queued = enqueue(Finish));
        if (!queued) Finish();
    }

    // The module token is already cancelled when WinUI starts closing.
    private static async Task ExitIfStillRunningAsync()
    {
        await Task.Delay(1200).ConfigureAwait(false);
        Environment.Exit(0);
    }

    internal void Close(ModuleLifetime owner, Action stopTimer, IDisposable? menu, IDisposable? icon)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Restore();
        owner.Cleanup("tray.timer", stopTimer);
        if (menu != null) owner.Cleanup("tray.menu", menu.Dispose);
        if (icon != null) owner.Cleanup("tray.icon", icon.Dispose);
    }

    internal Task ReleaseAsync(CancellationToken token, Action? collect = null, Action<nint>? trim = null)
    {
        int generation = Interlocked.Increment(ref _generation);
        bool Current() => !token.IsCancellationRequested && Volatile.Read(ref _closed) == 0 &&
            Volatile.Read(ref _generation) == generation;
        if (!Current()) return Task.CompletedTask;
        return Task.Run(() =>
        {
            if (!Current()) return;
            using var process = Process.GetCurrentProcess();
            long before = process.WorkingSet64;
            if (collect != null) collect();
            else
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            if (!Current()) return;
            if (trim != null) trim(process.Handle);
            else EmptyWorkingSet(process.Handle);
            process.Refresh();
            LauncherLog.Write("tray", $"托盘释放界面内存：工作集 {before / 1048576d:0.0} MB → {process.WorkingSet64 / 1048576d:0.0} MB");
        }, token);
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(nint process);
}
