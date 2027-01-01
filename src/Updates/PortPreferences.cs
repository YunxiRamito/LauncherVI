using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class PortPreferences(WindowSettings settings, CancellationToken lifetime, Action rejected,
    Action rearm, Action concurrencyChanged)
{
    internal void AutoCheck(bool enabled) =>
        Change(s => s.AutoCheck, (s, value) => s.AutoCheck = value, enabled, rearm);
    internal void AutoApply(bool enabled) =>
        Change(s => s.AutoApply, (s, value) => s.AutoApply = value, enabled);
    internal void Interval(int minutes) =>
        Change(s => s.IntervalMinutes, (s, value) => s.IntervalMinutes = value, Math.Clamp(minutes, 5, 1440), rearm);
    internal void Concurrency(int count) =>
        Change(s => s.MaxConcurrency, (s, value) => s.MaxConcurrency = value,
            UpdateSettings.NormalizeMaxConcurrency(count), concurrencyChanged);

    private void Change<T>(Func<UpdateSettings, T> read, Action<UpdateSettings, T> write, T value, Action? changed = null)
    {
        if (lifetime.IsCancellationRequested) return;
        var owner = settings.Current.Updates;
        T previous = read(owner);
        bool Matches(UpdateSettings updates) => EqualityComparer<T>.Default.Equals(read(updates), previous);
        bool saved = settings.TryCommit(draft =>
        {
            if (lifetime.IsCancellationRequested || !ReferenceEquals(owner, settings.Current.Updates) ||
                !Matches(owner) || !Matches(draft.Updates)) return false;
            write(draft.Updates, value);
            return true;
        }, (live, _) => write(live.Updates, value));
        if (lifetime.IsCancellationRequested) return;
        if (saved) changed?.Invoke();
        else rejected();
    }
}
