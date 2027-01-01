using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LauncherVI;

// Owned by the widget dispatcher. A superseded request cannot publish even if the client ignores cancellation.
internal sealed class DashboardRefresh
{
    private readonly ModuleLifetime _owner;
    private CancellationTokenSource? _current;

    internal DashboardRefresh(ModuleLifetime owner)
    {
        _owner = owner;
        owner.OnClose("dashboard.stop", Cancel);
    }

    internal bool Pending => _current != null;

    internal void Cancel()
    {
        if (_current is not { } previous) return;
        _current = null;
        _ = _owner.CompleteAsync("dashboard.cancel", async () =>
        {
            try { await previous.CancelAsync().ConfigureAwait(false); }
            finally { previous.Dispose(); }
        });
    }

    internal Task RunAsync<T>(Func<CancellationToken, Task<T>> fetch, Action<T?> publish) where T : class =>
        _owner.RunAsync("dashboard.refresh", async () =>
        {
            Cancel();
            var current = _current = CancellationTokenSource.CreateLinkedTokenSource(_owner.Token);
            var token = current.Token;
            try
            {
                T? result;
                try { result = await fetch(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException
                    or InvalidDataException or JsonException or InvalidOperationException or NotSupportedException or UriFormatException)
                {
                    result = null;
                }
                catch (Exception error)
                {
                    _owner.Report("dashboard.refresh", error);
                    result = null;
                }
                if (_current == current && !_owner.Token.IsCancellationRequested) publish(result);
            }
            finally
            {
                if (_current == current)
                {
                    _current = null;
                    current.Dispose();
                }
            }
        });
}

internal sealed class EstimateSession<T>(ModuleLifetime owner) where T : class
{
    private readonly DashboardRefresh _refresh = new(owner);
    internal T? Result { get; private set; }
    internal string Status { get; private set; } = "";
    internal bool Busy => _refresh.Pending && !owner.Token.IsCancellationRequested;

    internal void Clear(bool missing = false)
    {
        _refresh.Cancel();
        Result = null;
        Status = missing ? "EstimateMissing" : "";
    }

    private sealed record Response(T? Value);

    internal async Task<bool> SubmitAsync(Func<CancellationToken, Task<T?>> load, Action changed)
    {
        if (Busy || owner.Token.IsCancellationRequested) return false;
        Result = null;
        Status = "EstimateBusy";
        bool accepted = false;
        await _refresh.RunAsync(async token =>
        {
            changed();
            token.ThrowIfCancellationRequested();
            return new Response(await load(token));
        }, response =>
        {
            Result = response?.Value;
            Status = response is null ? "EstimateFailed" : Result is null ? "EstimateEmpty" : "";
            accepted = true;
        });
        return accepted;
    }
}
