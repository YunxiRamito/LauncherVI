using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Updates;

namespace LauncherVI;

internal sealed class UpdateNotesRequest
{
    private readonly UpdateOperation _operation = new();
    internal bool Busy => _operation.Busy;
    internal void Stop() => _operation.Stop();

    internal async Task<UpdateNotesResult?> ReadAsync(CancellationToken parent,
        Func<CancellationToken> networkToken, Func<CancellationToken, Task<UpdateNotesResult>> read,
        Func<bool> current, Action<Exception> report)
    {
        var network = networkToken();
        if (parent.IsCancellationRequested || network.IsCancellationRequested || !current()) return null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(parent, network);
        Stop();
        if (!_operation.TryBegin(request)) return null;
        bool Active() => _operation.Owns(request) && !request.IsCancellationRequested &&
            network == networkToken() && current();
        Task<UpdateNotesResult>? pending = null;
        try
        {
            UpdateNotesResult result;
            try
            {
                pending = read(request.Token);
                result = await pending.WaitAsync(request.Token);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (pending != null) _ = ObserveAsync(pending);
                return null;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or InvalidDataException or JsonException or ArgumentException or OperationCanceledException)
            {
                if (!Active()) return null;
                try { report(error); }
                catch (Exception) { /* Diagnostics cannot suppress the fallback. */ }
                result = new(null, true);
            }
            return Active() ? result : null;
        }
        finally { _operation.End(request); }
    }

    private static async Task ObserveAsync(Task late)
    {
        try { await late.ConfigureAwait(false); }
        catch (Exception) { /* A superseded read no longer owns the UI or its diagnostics. */ }
    }
}
