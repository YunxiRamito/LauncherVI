namespace LauncherVI;

/// <summary>One run's presentation, independent from sampling and upload completion.</summary>
internal sealed class StarScoutReportHost : IDisposable
{
    private readonly LauncherInfoWindowClient _client;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Closed { get; }
    internal bool WaitForBackup { get; set; }
    internal readonly TaskCompletionSource FirstUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Percent { get; private set; }
    internal bool Done { get; private set; }
    internal bool Success { get; private set; }
    internal bool Canceled { get; private set; }

    internal StarScoutReportHost(LauncherInfoWindowClient client)
    {
        _client = client;
        Closed = client.UntilShutdown(_closed.Task);
    }

    internal void SendProgress(int percent, string _) => Update(percent, false, false, false);
    internal void Complete(bool ok, string _) => Update(100, true, ok, false);
    public void Dispose() => Update(0, true, false, true);

    internal void CloseNotice()
    {
        FirstUpdate.TrySetResult();
        _closed.TrySetResult();
    }

    private void Update(int percent, bool done, bool ok, bool canceled)
    {
        if (!_client.TryDispatch(() =>
        {
            if (Done) return;
            Percent = percent;
            Done = done;
            Success = ok;
            Canceled = canceled;
            _client.ScoutChanged(this);
        })) CloseNotice();
    }
}
