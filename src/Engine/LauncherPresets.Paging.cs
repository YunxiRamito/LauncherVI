namespace LauncherVI.Engine;

// The selection covers every eligible field, including rows that have no live checkbox.
internal sealed class PresetSelection
{
    private readonly PresetChange[] _ordered;
    internal HashSet<string> Selected { get; }
    internal IReadOnlyDictionary<string, PresetChange[]> Groups { get; }
    internal int Page { get; private set; }
    internal int PageSize { get; private set; }
    internal int PageCount => Math.Max(1, (_ordered.Length + PageSize - 1) / PageSize);
    internal IEnumerable<PresetChange> Visible => _ordered.Skip(Page * PageSize).Take(PageSize);

    internal PresetSelection(IEnumerable<PresetChange> active, Func<PresetChange, bool> include, int pageSize)
    {
        Groups = active.GroupBy(row => row.Group).ToDictionary(g => g.Key, g => g.ToArray());
        _ordered = Groups.Values.SelectMany(group => group).ToArray();
        Selected = _ordered.Where(include).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        PageSize = Math.Max(1, pageSize);
    }

    internal bool Move(int step)
    {
        int next = Math.Clamp(Page + step, 0, PageCount - 1);
        if (next == Page) return false;
        Page = next;
        return true;
    }

    internal bool Resize(int size)
    {
        size = Math.Max(1, size);
        if (PageSize == size) return false;
        Page = Page * PageSize / size;
        PageSize = size;
        return true;
    }

    internal bool? GroupState(string group)
    {
        var rows = Groups[group];
        int count = rows.Count(row => Selected.Contains(row.Key));
        return count == 0 ? false : count == rows.Length ? true : null;
    }

    internal void SetGroup(string group, bool include)
    {
        foreach (var row in Groups[group])
            if (include) Selected.Add(row.Key);
            else Selected.Remove(row.Key);
    }
}
