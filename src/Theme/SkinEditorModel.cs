using System.Text.Json;

namespace LauncherVI;

// Layout selections live outside the theme package. Each width range keeps its own
// author-relative adjustments, including after switching away from a theme.
internal readonly record struct SkinEditorScope(string Theme, int LayoutVersion, string Page, string Width)
{
    internal static SkinEditorScope For(string theme, int version, string page, double width) =>
        new(theme, version, page, width < 800 ? "compact" : width < 1200 ? "medium" : "wide");

    internal static bool Identifier(string? id) => id is { Length: >= 1 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal bool Valid => Identifier(Theme) && LayoutVersion > 0 && Identifier(Page) &&
        Width is "compact" or "medium" or "wide";
}

internal readonly record struct SkinEditorKey(SkinEditorScope Scope, string Slot);

internal readonly record struct SkinEditorOffset(double X, double Y, double Scale)
{
    internal static readonly SkinEditorOffset Identity = new(0, 0, 1);
    internal bool Valid => X is >= -1 and <= 1 && Y is >= -1 and <= 1 && Scale is >= .6 and <= 2;
}

internal enum SkinEditorReset { Component, Page, Theme }

/// <summary>A draft with a bounded, sparse undo journal. Gestures commit once on release.</summary>
internal sealed class SkinEditorModel
{
    internal const int MaxBytes = 1024 * 1024;
    private const int MaxEntries = 2048;
    private const int MaxHistory = 64;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 6,
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    private readonly Dictionary<SkinEditorKey, SkinEditorOffset> _values;
    private readonly List<Change[]> _history = new();
    private int _cursor;
    private sealed record Change(SkinEditorKey Key, SkinEditorOffset Before, SkinEditorOffset After);
    private sealed record Entry(SkinEditorKey Key, SkinEditorOffset Offset);
    private sealed record Document(int SchemaVersion, Entry[] Entries);

    internal SkinEditorModel() => _values = new();
    private SkinEditorModel(SkinEditorModel source) => _values = new(source._values);

    internal SkinEditorModel Fork() => new(this);
    internal bool Equivalent(SkinEditorModel other) => Count == other.Count &&
        _values.All(entry => other._values.TryGetValue(entry.Key, out var value) && value == entry.Value);
    internal bool HasScope(SkinEditorScope scope) => _values.Keys.Any(key => key.Scope == scope);
    internal bool CanUndo => _cursor > 0;
    internal bool CanRedo => _cursor < _history.Count;
    internal int Count => _values.Count;
    internal SkinEditorOffset Get(SkinEditorKey key) => _values.GetValueOrDefault(key, SkinEditorOffset.Identity);

    internal bool Set(SkinEditorKey key, SkinEditorOffset next)
    {
        if (!key.Scope.Valid || !SkinEditorScope.Identifier(key.Slot) || !next.Valid ||
            (_values.Count >= MaxEntries && !_values.ContainsKey(key))) return false;
        var old = Get(key);
        if (old != next) Record([new Change(key, old, next)]);
        return true;
    }

    internal void Reset(SkinEditorReset range, SkinEditorScope scope, string? slot)
    {
        bool Include(SkinEditorKey key) => range switch
        {
            SkinEditorReset.Component => key.Scope == scope && key.Slot == slot,
            SkinEditorReset.Page => key.Scope.Theme == scope.Theme &&
                key.Scope.LayoutVersion == scope.LayoutVersion && key.Scope.Page == scope.Page,
            SkinEditorReset.Theme => key.Scope.Theme == scope.Theme,
            _ => false
        };
        Record(_values.Where(pair => Include(pair.Key))
            .Select(pair => new Change(pair.Key, pair.Value, SkinEditorOffset.Identity)).ToArray());
    }

    internal void Undo()
    {
        if (CanUndo) Apply(_history[--_cursor], forward: false);
    }

    internal void Redo()
    {
        if (CanRedo) Apply(_history[_cursor++], forward: true);
    }

    private void Record(Change[] changes)
    {
        if (changes.Length == 0) return;
        _history.RemoveRange(_cursor, _history.Count - _cursor);
        if (_history.Count == MaxHistory) _history.RemoveAt(0);
        _history.Add(changes);
        _cursor = _history.Count;
        Apply(changes, forward: true);
    }

    private void Apply(Change[] changes, bool forward)
    {
        foreach (var change in changes)
        {
            var value = forward ? change.After : change.Before;
            if (value == SkinEditorOffset.Identity) _values.Remove(change.Key);
            else _values[change.Key] = value;
        }
    }

    internal string Serialize()
    {
        var entries = _values.Select(pair => new Entry(pair.Key, pair.Value)).ToArray();
        var json = JsonSerializer.Serialize(new Document(1, entries), Json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new InvalidDataException("Layout preferences exceed the size limit.");
        return json;
    }

    // Unknown schemas and malformed data are never overwritten merely by opening the editor.
    internal static SkinEditorModel Parse(string? json)
    {
        var model = new SkinEditorModel();
        if (json is null) return model;
        if (json.Length > MaxBytes || System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes ||
            JsonSerializer.Deserialize<Document>(json, Json) is not { SchemaVersion: 1, Entries: { Length: <= MaxEntries } } doc)
            throw new InvalidDataException("Unsupported layout preferences.");
        foreach (var entry in doc.Entries)
        {
            if (entry is null || !entry.Key.Scope.Valid || !SkinEditorScope.Identifier(entry.Key.Slot) ||
                !entry.Offset.Valid || !model._values.TryAdd(entry.Key, entry.Offset))
                throw new InvalidDataException("Invalid or duplicate layout entry.");
        }
        return model;
    }
}
