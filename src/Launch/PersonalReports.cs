using System.Runtime.CompilerServices;
using LauncherVI.Engine;

namespace LauncherVI;

// Bind the run to a login identity, never to a token that can rotate during play.
internal sealed class RunConsent(Func<object> login, Func<int> epoch, Func<bool> accepted, CancellationToken lifetime)
{
    private readonly object _owner = login();
    private readonly int _epoch = epoch();
    private readonly bool _enabled = accepted();

    internal bool Current() => _enabled && !lifetime.IsCancellationRequested && accepted() &&
        epoch() == _epoch && ReferenceEquals(_owner, login());
}

// One session per window. Exit and sampling can arrive in either order.
internal sealed class PersonalReports<T>(Func<string> file, Action<bool, bool> display, Action<Exception> report)
    where T : class
{
    private sealed class Capture
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal bool Exited;
        internal PersonalMetrics? Metrics;
        internal Func<bool>? Consent;
    }

    private readonly ConditionalWeakTable<T, Capture> _captures = new();
    private readonly SemaphoreSlim _queue = new(1, 1);
    private Task? _read;
    internal PersonalRunHistory History { get; private set; } = PersonalRunHistory.Empty;
    internal bool Busy { get; private set; }
    internal bool Failed { get; private set; }

    internal Task ReadAsync()
    {
        if (_read is { IsCompleted: false }) return _read;
        if (_read != null && !Failed) return Task.CompletedTask;
        return _read = UpdateAsync(null);
    }

    internal Task SampleAsync(T attempt, PersonalMetrics metrics, Func<bool> consent)
    {
        if (!Allowed(consent)) return Task.CompletedTask;
        var capture = _captures.GetValue(attempt, static _ => new());
        if (capture.Exited)
            return UpdateAsync(history => Allowed(consent) ? history.WithMetrics(capture.Id, metrics) : history);
        capture.Metrics = metrics;
        capture.Consent = consent;
        return Task.CompletedTask;
    }

    internal Task ExitAsync(T attempt, string repo, string? version, int code, double? seconds,
        DateTimeOffset? ended, bool forced, bool beforeWindow)
    {
        if (!PersonalRunHistory.ValidLabel(repo)) return Task.CompletedTask;
        var capture = _captures.GetValue(attempt, static _ => new());
        if (capture.Exited) return Task.CompletedTask;
        capture.Exited = true;
        var run = new PersonalRun(capture.Id, repo, PersonalRunHistory.ValidLabel(version) ? version : null,
            ended ?? DateTimeOffset.UtcNow, seconds is >= 0 and <= int.MaxValue ? (int)seconds.Value : null,
            code, forced, beforeWindow, null);
        var metrics = capture.Metrics;
        var consent = capture.Consent;
        capture.Consent = null;
        capture.Metrics = null;
        return UpdateAsync(history => history.Append(Allowed(consent) ? run with { Metrics = metrics } : run));
    }

    private bool Allowed(Func<bool>? consent)
    {
        try { return consent?.Invoke() == true; }
        catch (Exception error) { Report(error); return false; }
    }

    private void Report(Exception error)
    {
        try { report(error); }
        catch (Exception) { /* Reporting cannot interrupt a game exit. */ }
    }

    private void Display(bool edit)
    {
        try { display(Busy, edit); }
        catch (Exception error) { Report(error); }
    }

    internal async Task UpdateAsync(Func<PersonalRunHistory, PersonalRunHistory>? edit)
    {
        await _queue.WaitAsync();
        try
        {
            Busy = true;
            Display(edit != null);
            var path = file();
            History = await Task.Run(() => PersonalRunHistory.ReadOrUpdate(path, edit));
            Failed = false;
        }
        catch (Exception error)
        {
            Failed = true;
            Report(error);
        }
        finally
        {
            Busy = false;
            _queue.Release();
        }
        Display(edit != null);
    }
}
