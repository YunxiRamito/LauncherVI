namespace LauncherVI;

internal enum PortCheckDecision { Skip, Defer, Checking, Updating, Offline, Start }

// State transitions run on the caller's dispatcher. Cancellation callbacks run off it.
internal sealed class PortUpdateOperations : IDisposable
{
    private readonly List<CancellationTokenSource> _operations = [];
    private CancellationTokenSource? _check;
    private bool _closed;
    private int _schedule;
    private int _startup;

    internal (int Generation, TimeSpan Interval) Rearm(bool enabled, int minutes)
    {
        if (!enabled) _startup++;
        return (++_schedule, enabled ? TimeSpan.FromMinutes(minutes > 0 ? Math.Max(5, minutes) : 60) : TimeSpan.Zero);
    }

    internal bool Due(int generation, Func<bool> due) =>
        !_closed && generation == _schedule && !Running && due();

    internal void ScheduleStartup(bool enabled, Func<bool> due, ModuleLifetime repository, ModuleLifetime workshop,
        Func<Task> checkPorts, Func<Task> checkWorkshop)
    {
        if (_closed || !enabled) return;
        if (due())
            _ = repository.RunAsync("ports.startup", () =>
                ScheduleAsync(TimeSpan.FromSeconds(4), repository.Token, checkPorts));
        else
            _ = workshop.RunAsync("workshop.startup", () =>
                ScheduleWorkshopAsync(Task.Delay(TimeSpan.FromSeconds(10), workshop.Token), checkWorkshop));
    }

    private bool _checkingWorkshop;
    private bool _workshopStarted;
    internal bool Running => _operations.Count != 0;
    internal bool Checking => _check is not null;

    internal static (string Repo, string? Version)[] Snapshot(IEnumerable<string> repos,
        Func<string, bool> updating, Func<string, string?> version) =>
        repos.Distinct(StringComparer.OrdinalIgnoreCase).Where(repo => !updating(repo))
            .Select(repo => (repo, version(repo))).ToArray();

    internal PortCheckDecision Decide(bool automatic, bool autoCheck, bool playing, bool dialogOpen, bool offline)
    {
        if (_closed || (automatic && !autoCheck)) return PortCheckDecision.Skip;
        if (automatic && playing) return PortCheckDecision.Defer;
        if (Running || dialogOpen)
            return automatic ? PortCheckDecision.Skip :
                Checking ? PortCheckDecision.Checking : PortCheckDecision.Updating;
        return !automatic && offline ? PortCheckDecision.Offline : PortCheckDecision.Start;
    }

    internal async Task RunCheckAsync<T>(bool automatic, ModuleLifetime repository, ModuleLifetime workshop,
        Func<PortCheckState> state, Action defer, Action clear, Func<Task> checkWorkshop,
        Func<CancellationToken, Task<T>> check, Func<T, CancellationToken, Task> apply,
        PortCheckView<T> view)
    {
        if (_closed || repository.Token.IsCancellationRequested) return;
        var initial = state();
        var decision = Decide(automatic, initial.AutoCheck, initial.Playing, initial.DialogOpen, initial.Offline);
        void Status(string key) => repository.TryRun("ports.status", () => view.Status(key));
        if (decision == PortCheckDecision.Skip) return;
        if (decision == PortCheckDecision.Defer) { defer(); return; }
        if (decision != PortCheckDecision.Start)
        {
            Status(decision switch
            {
                PortCheckDecision.Checking => "contentChecking",
                PortCheckDecision.Offline => "contentCheckOffline",
                _ => "updatesInProgress"
            });
            return;
        }

        clear();
        try
        {
            bool completed = await CheckAsync(automatic, repository.Token, token =>
            {
                repository.TryRun("ports.busy", view.Started);
                if (!automatic) Status("contentChecking");
                token.ThrowIfCancellationRequested();
                _ = workshop.RunAsync("workshop.check", () => CheckWorkshopAsync(checkWorkshop));
                token.ThrowIfCancellationRequested();
                return check(token);
            }, result =>
            {
                if (!automatic) repository.TryRun("ports.result", () => view.Result(result));
                repository.TryRun("ports.chip", () => view.Chip(result));
                if (!automatic) repository.TryRun("ports.notice", () => view.Notice(result));
            }, () => !_closed && state() is { Playing: false, Offline: false, AutoCheck: true, AutoApply: true }, apply);
            if (!completed && !automatic) Status("consoleStateCancelled");
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException
            or System.IO.InvalidDataException or ArgumentException or System.Text.Json.JsonException
            or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException
            or System.Runtime.InteropServices.COMException)
        {
            repository.TryRun("ports.log", () => view.Log(error.Message));
            if (!automatic) repository.TryRun("ports.failure", () => view.Failed(error.Message));
        }
        finally { repository.TryRun("ports.refresh", view.Refresh); }
    }

    internal async Task RunManualAsync(ModuleLifetime repository, bool dialogOpen, int count,
        Func<CancellationToken, Task> apply, Action refresh, Action<string> log, Action<string> failed)
    {
        if (_closed || dialogOpen || count == 0 || repository.Token.IsCancellationRequested) return;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(repository.Token);
        Begin(action, checking: false);
        try
        {
            repository.TryRun("ports.busy", refresh);
            action.Token.ThrowIfCancellationRequested();
            await apply(action.Token);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested) { }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException
            or System.IO.InvalidDataException or ArgumentException or System.Text.Json.JsonException
            or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            repository.TryRun("ports.log", () => log(error.Message));
            repository.TryRun("ports.failure", () => failed(error.Message));
        }
        finally
        {
            End(action);
            repository.TryRun("ports.refresh", refresh);
        }
    }

    internal async Task<bool> CheckAsync<T>(bool automatic, CancellationToken lifetime,
        Func<CancellationToken, Task<T>> check, Action<T> publish,
        Func<bool> canApply, Func<T, CancellationToken, Task> apply)
    {
        using var action = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Begin(action, checking: true);
        try
        {
            action.Token.ThrowIfCancellationRequested();
            var result = await check(action.Token);
            action.Token.ThrowIfCancellationRequested();
            publish(result);
            if (automatic && !action.IsCancellationRequested && canApply())
                await apply(result, action.Token);
            return !action.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
            return false;
        }
        finally { End(action); }
    }

    internal async Task ScheduleAsync(TimeSpan delay, CancellationToken token, Func<Task> check)
    {
        int startup = _startup;
        await Task.Delay(delay, token);
        if (startup == _startup && !_closed && !Running && !token.IsCancellationRequested) await check();
    }

    internal async Task ScheduleWorkshopAsync(Task delay, Func<Task> check)
    {
        int startup = _startup;
        await delay;
        if (startup == _startup && !_workshopStarted) await CheckWorkshopAsync(check);
    }

    internal async Task CheckWorkshopAsync(Func<Task> check)
    {
        if (_closed || _checkingWorkshop) return;
        _workshopStarted = true;
        _checkingWorkshop = true;
        try { await check(); }
        finally { _checkingWorkshop = false; }
    }

    internal void Begin(CancellationTokenSource action, bool checking)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (checking && Running) throw new InvalidOperationException("Update already active");
        if (checking) _check = action;
        _operations.Add(action);
    }

    internal void End(CancellationTokenSource action)
    {
        if (ReferenceEquals(_check, action)) _check = null;
        _operations.Remove(action);
    }

    internal void CancelCurrent()
    {
        if (_operations.LastOrDefault() is { } action) _ = UpdateOperation.CancelAsync(action);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        foreach (var action in _operations.ToArray())
            _ = UpdateOperation.CancelAsync(action);
    }
}

internal readonly record struct PortCheckState(bool AutoCheck, bool AutoApply, bool Playing, bool DialogOpen, bool Offline);

internal sealed record PortCheckView<T>(Action Started, Action<string> Status, Action<T> Result, Action<T> Chip,
    Action<T> Notice, Action<string> Log, Action<string> Failed, Action Refresh);
