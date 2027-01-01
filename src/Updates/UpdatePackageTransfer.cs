using System.Net.Http;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

internal sealed class UpdateNetworkSession(Func<CancellationToken> read)
{
    internal CancellationToken Token { get; } = read();
    internal bool Current => !Token.IsCancellationRequested && Token == read();
}

// Only silent transfers accept task-center cancellation. The explicit install dialog
// supplies its own token. Neither path can publish a cancelled transfer as verified.
internal sealed class UpdatePackageTransfer(LauncherUpdateCoordinator coordinator, Func<string, string> text, UpdateNetworkSession session)
{
    internal static VerifiedUpdatePackage? StageBackground(string staging, string package, UpdateRelease release,
        UpdateNetworkSession network, CancellationToken cancellation, Func<bool> current)
    {
        bool saved = false;
        try
        {
            if (cancellation.IsCancellationRequested || !network.Current || !current()) return null;

            StagedUpdateStore.Save(staging, release, package);
            saved = true;
            return new(release, package);
        }
        finally
        {
            if (!saved) UpdatePackageCleanup.Release(staging, package);
        }
    }

    internal async Task<string> DownloadAsync(UpdateFeedClient feed, UpdateRelease release,
        string staging, CancellationToken token, Action<long, long> progress, bool background)
    {
        var network = session.Token;
        if (!session.Current) throw new OperationCanceledException(network);
        using var task = coordinator.Track("launcher", text("taskCenterLauncher"), release.Version, canCancel: background);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, task.Token, network);
        using var online = new OnlineOperation(OnlineFeature.Updates, linked.Token);
        string? package = null;
        try
        {
            // Keep feed verification, hashing and file writes off the window dispatcher.
            package = await Task.Run(() => feed.DownloadVerifiedAsync(release, staging, linked.Token, (received, total) =>
            {
                task.ReportBytes(received, total, restart: received == 0);
                progress(received, total);
            }), linked.Token);
            // The last stream read is earlier than this UI continuation. Neither an
            // old network session nor a dismissed transfer can hand off its ZIP.
            if (!session.Current) throw new OperationCanceledException(network);
            token.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
            if (!task.TryHandoff(text("taskCenterVerified"))) throw new OperationCanceledException(task.Token);
            online.Complete(true);
            string verified = package;
            package = null;
            return verified;
        }
        catch (HttpRequestException error) when (network.IsCancellationRequested)
        {
            task.Cancelled(text("consoleStateCancelled"));
            throw new OperationCanceledException(null, error, network);
        }
        catch (OperationCanceledException)
        {
            task.Cancelled(text("consoleStateCancelled"));
            throw;
        }
        finally
        {
            if (package is not null) UpdatePackageCleanup.Release(staging, package);
        }
    }
}

// Report runs on the transfer thread. Drain and Dispose run on the window dispatcher.
internal sealed class UpdateDownloadProgress(CancellationToken token, UpdateNetworkSession session, Func<Action, bool> enqueue,
    Action<int> render) : IDisposable
{
    private int _latest = -1;
    private int _queued;
    private volatile bool _closed;

    public void Dispose() => _closed = true;

    internal void Report(long received, long total)
    {
        if (_closed || total <= 0 || token.IsCancellationRequested || session.Token.IsCancellationRequested) return;
        int percent = (int)Math.Clamp(received * 100d / total, 0, 100);
        if (Interlocked.Exchange(ref _latest, percent) == percent || Interlocked.Exchange(ref _queued, 1) != 0) return;
        if (!enqueue(Drain)) Dispose();
    }

    private void Drain()
    {
        Interlocked.Exchange(ref _queued, 0);
        if (!_closed && !token.IsCancellationRequested && session.Current)
            render(Volatile.Read(ref _latest));
    }
}
