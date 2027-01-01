namespace LauncherVI;

// A retry can replace a skin with a classic theme under the same ID.
// Only carry consent across refreshes when it still refers to the same package.
internal sealed class WelcomeThemeSelection
{
    private Dictionary<string, LauncherThemeCatalogEntry> _choices = new(StringComparer.Ordinal);
    private IReadOnlyList<LauncherThemePack> _installed = [];
    private IReadOnlyList<LauncherThemePackIncompatibility> _incompatible = [];
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);

    internal IReadOnlyCollection<LauncherThemeCatalogEntry> Choices => _choices.Values;
    internal LauncherThemeCatalogEntry? Apply { get; private set; }
    internal bool Selected(string id) => _selected.Contains(id);
    internal bool Installed(string id) => _installed.Any(pack => pack.Id == id);
    internal bool Downloadable(LauncherThemeCatalogEntry entry) => !Installed(entry.Id) && Compatible(entry);
    internal LauncherThemePackIncompatibility? Blocked(string id) => _incompatible.FirstOrDefault(pack => pack.Id == id);
    internal bool Compatible(LauncherThemeCatalogEntry entry) => Blocked(entry.Id) == null &&
        entry.ThemeSchema is 1 or 2 && LauncherVersionRequirement.Allows(entry.MinLauncherVersion);

    internal void Refresh(LauncherThemeCatalog? catalog, IReadOnlyList<LauncherThemePack> installed,
        IReadOnlyList<LauncherThemePackIncompatibility>? incompatible = null)
    {
        var next = (catalog?.Packs ?? []).ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        // Keep blocked listings visible. Only the workshop can confirm removal of the local copy.
        _incompatible = incompatible ?? [];
        foreach (var pack in installed)
        {
            // A newer remote release must not disable an already usable local copy.
            if (next.TryGetValue(pack.Id, out var listed) && listed.ThemeSchema == pack.SchemaVersion &&
                Compatible(listed)) continue;
            next[pack.Id] = new LauncherThemeCatalogEntry(pack.Id, pack.DisplayName, pack.GameVariant,
                "installed", 0, new string('0', 64), new Uri("https://example.invalid/installed"), null,
                new Dictionary<string, string>(), minLauncherVersion: pack.MinLauncherVersion)
                { ThemeSchema = pack.SchemaVersion };
        }

        bool Retain(string id)
        {
            if (!next.TryGetValue(id, out var entry) || !Compatible(entry)) return false;
            var previous = _installed.FirstOrDefault(pack => pack.Id == id);
            var local = installed.FirstOrDefault(pack => pack.Id == id);
            if (previous != null || local != null) return SameLocal(previous, local);
            var old = _choices[id];
            return old.CatalogOrigin == entry.CatalogOrigin && old.ThemeSchema == entry.ThemeSchema &&
                old.Version == entry.Version && old.Sha256 == entry.Sha256 && old.Url == entry.Url &&
                old.SizeBytes == entry.SizeBytes;
        }

        _selected.RemoveWhere(id => !Retain(id));
        Apply = Apply is { } selected && Retain(selected.Id) ? next[selected.Id] : null;
        _choices = next;
        _installed = installed;
    }

    private static bool SameLocal(LauncherThemePack? previous, LauncherThemePack? current) =>
        previous != null && current != null && previous.ManifestDigest == current.ManifestDigest &&
        previous.SchemaVersion == current.SchemaVersion && LauncherVersionRequirement.Allows(current.MinLauncherVersion);

    internal void SetDownload(LauncherThemeCatalogEntry entry, bool selected)
    {
        if (_choices.GetValueOrDefault(entry.Id) != entry || !Downloadable(entry)) return;
        if (selected) _selected.Add(entry.Id);
        else
        {
            _selected.Remove(entry.Id);
            if (Apply == entry) Apply = null;
        }
    }

    internal void SetApply(LauncherThemeCatalogEntry entry, bool selected)
    {
        if (_choices.GetValueOrDefault(entry.Id) != entry || !Compatible(entry)) return;
        if (selected && !Installed(entry.Id)) _selected.Add(entry.Id);
        if (selected) Apply = entry;
        else if (Apply == entry) Apply = null;
    }

    internal void Clear() { _selected.Clear(); Apply = null; }

    internal (IReadOnlyList<LauncherThemeCatalogEntry> Downloads, string? ApplyId) Confirm(
        IReadOnlyList<LauncherThemePack> installed, string source,
        IReadOnlyList<LauncherThemePackIncompatibility>? incompatible = null)
    {
        bool Allowed(LauncherThemeCatalogEntry entry) =>
            Compatible(entry) && !installed.Any(pack => pack.Id == entry.Id) &&
            incompatible?.Any(pack => pack.Id == entry.Id) != true && entry.BelongsTo(source);

        _selected.RemoveWhere(id => !Allowed(_choices[id]));
        if (Apply is { } chosen && !_selected.Contains(chosen.Id) &&
            !SameLocal(_installed.FirstOrDefault(pack => pack.Id == chosen.Id),
                installed.FirstOrDefault(pack => pack.Id == chosen.Id)))
            Apply = null;
        return (_selected.Select(id => _choices[id]).ToArray(), Apply?.Id);
    }
}
