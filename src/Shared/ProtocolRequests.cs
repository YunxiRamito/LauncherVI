namespace LauncherVI;

// Each window serializes navigation and accepts the latest request after a dialog closes.
internal sealed class ProtocolRequests
{
    private readonly SemaphoreSlim _gate = new(1);
    private CancellationTokenSource? _current;
    private LauncherProtocolRequest? _last;
    private long _tick;
    internal int Generation { get; private set; }

    internal CancellationToken TokenFor(int generation) =>
        generation == Generation && _current != null ? _current.Token : new CancellationToken(true);

    internal static string PageResult(string? target, string? page) =>
        page != null && (page == (target ?? "home") || page == "settings/" + target ||
            (target == "settings" && page == "settings/general")) ? "page_opened" : "unverified";

    internal static string PickerResult(string? target, bool open, string? displayed) =>
        open && !string.IsNullOrWhiteSpace(target) && string.Equals(displayed, target, StringComparison.OrdinalIgnoreCase)
            ? "picker_opened" : "unverified";

    internal sealed record Navigation(Action Account, Func<Task> Repo, Action<string, string> Workshop,
        Func<string, CancellationToken, Task> Page, Func<string?> CurrentPage, Func<string, string?, CancellationToken, Task> Download,
        Func<(bool Open, string? Repo)> Picker, Func<string, CancellationToken, Task<string>> Delete, Func<bool> Reload);

    internal static bool Tracks(LauncherProtocolActivation activation) => activation is
        LauncherProtocolActivation.OpenPage or LauncherProtocolActivation.DownloadRepo
        or LauncherProtocolActivation.DeleteRepo or LauncherProtocolActivation.ReloadSettings;

    internal async Task DispatchAsync(LauncherProtocolRequest request, int generation, bool blocked,
        Navigation view, Action<string> publish)
    {
        var token = TokenFor(generation);
        bool Current() => !token.IsCancellationRequested && generation == Generation;
        if (!Current()) return;
        if (blocked)
        {
            if (Tracks(request.Activation)) publish("failed");
            return;
        }

        string outcome;
        switch (request.Activation)
        {
            case LauncherProtocolActivation.Account: view.Account(); return;
            case LauncherProtocolActivation.Repo: await view.Repo(); return;
            case LauncherProtocolActivation.Theme:
            case LauncherProtocolActivation.Plugin:
            case LauncherProtocolActivation.Mod:
                view.Workshop(request.Activation.ToString().ToLowerInvariant(), request.Target ?? "");
                return;
            case LauncherProtocolActivation.OpenPage:
                await view.Page(request.Target ?? "home", token);
                if (!Current()) return;
                outcome = PageResult(request.Target, view.CurrentPage());
                break;
            case LauncherProtocolActivation.DownloadRepo:
                if (string.IsNullOrWhiteSpace(request.Target)) { outcome = "invalid_repo_id"; break; }
                await view.Download(request.Target, request.Version, token);
                if (!Current()) return;
                var picker = view.Picker();
                outcome = PickerResult(request.Target, picker.Open, picker.Repo);
                break;
            case LauncherProtocolActivation.DeleteRepo:
                outcome = string.IsNullOrWhiteSpace(request.Target) ? "invalid_repo_id" : await view.Delete(request.Target, token);
                break;
            case LauncherProtocolActivation.ReloadSettings: outcome = view.Reload() ? "reloaded" : "failed"; break;
            default: return;
        }
        if (Current()) publish(outcome);
    }

    internal bool Accept(LauncherProtocolRequest request, long now)
    {
        if (request.Activation != LauncherProtocolActivation.ReloadSettings &&
            _last is { } last && now - _tick < 1200 && last.Activation == request.Activation &&
            Same(last.Target, request.Target) && Same(last.Version, request.Version) &&
            Same(last.Build, request.Build) && Same(last.Repo, request.Repo) && Same(last.Source, request.Source))
            return false;
        _last = request;
        _tick = now;
        return true;

        static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
    }

    internal async Task RunAsync(CancellationToken lifetime, Action<int> begin, Func<int, Task> run)
    {
        if (lifetime.IsCancellationRequested) return;
        int generation = ++Generation;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var previous = _current;
        _current = request;
        try
        {
            if (previous is not null) _ = CancelAsync(previous);
            begin(generation);
            await _gate.WaitAsync(request.Token);
            try
            {
                if (generation == Generation && !request.IsCancellationRequested) await run(generation);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_current == request) _current = null; }
    }

    private static async Task CancelAsync(CancellationTokenSource previous)
    {
        try { await previous.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* Superseded navigation must release the queue. */ }
    }
}
