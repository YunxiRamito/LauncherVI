namespace LauncherVI;

// Per-dialog snapshot. Reuse the settings search ranker and template, including the
// preference for an exact page name over a field with an identical label.
internal sealed class CommandPaletteIndex
{
    private readonly List<SettingSearchResult> _entries = [];
    private readonly List<SettingSearchResult> _shortcuts = [];
    private readonly Dictionary<SettingSearchResult, Func<Task>> _actions =
        new(ReferenceEqualityComparer.Instance);

    internal void Add(SettingSearchResult result, Func<Task> run, bool shortcut = false)
    {
        _entries.Add(result);
        _actions.Add(result, run);
        if (shortcut) _shortcuts.Add(result);
    }

    internal IReadOnlyList<SettingSearchResult> Find(string query) =>
        query.Length == 0 ? _shortcuts : SettingSearchResult.Find(_entries, query);

    internal Func<Task>? ActionFor(SettingSearchResult result) => _actions.GetValueOrDefault(result);
}
