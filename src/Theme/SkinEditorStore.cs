using System.Text.Json;

namespace LauncherVI;

internal sealed class SkinEditorStore
{
    private string? _snapshot;
    private string? _file;
    private bool _readable;

    internal SkinEditorModel Saved { get; private set; } = new();

    internal bool Load(string file, bool refresh = false)
    {
        if (!refresh && _file == file) return _readable;
        _file = file;
        try
        {
            _snapshot = Read(file);
            Saved = SkinEditorModel.Parse(_snapshot);
            return _readable = true;
        }
        catch (Exception error) when (StorageError(error))
        {
            Saved = new();
            return _readable = false;
        }
    }

    // A failed save keeps both the preview and the undo journal intact. Cancelling
    // still restores the last persisted layout. Never write into another data root.
    internal bool Save(string file, SkinEditorModel draft, Action<string, string> writeAtomic)
    {
        if (!_readable || _file != file) return false;
        try
        {
            if (Read(file) != _snapshot) return false;
            if (draft.Equivalent(Saved)) return true;
            string json = draft.Serialize();
            if (json != _snapshot) writeAtomic(file, json);
            _snapshot = json;
            Saved = draft.Fork();
            return true;
        }
        catch (Exception error) when (StorageError(error)) { return false; }
    }

    private static string? Read(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > SkinEditorModel.MaxBytes) throw new InvalidDataException("Layout file too large.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException or
        NotSupportedException or ArgumentException or JsonException or InvalidDataException or System.Security.SecurityException;
}

internal sealed class SkinEditorSession(Func<string> file, Action<string, string> write)
{
    private readonly SkinEditorStore _store = new();
    internal SkinEditorModel Saved => _store.Saved;
    internal SkinEditorModel? Draft { get; private set; }
    private string? _origin;

    internal void Load()
    {
        // Keep the original snapshot for the entire edit, including view reattachment.
        if (Draft == null) _store.Load(file());
    }

    internal SkinEditorModel? Begin()
    {
        _origin = file();
        return Draft = _store.Load(_origin, refresh: true) ? Saved.Fork() : null;
    }

    internal void End()
    {
        Draft = null;
        _origin = null;
    }

    internal bool Commit(SkinEditorModel draft) =>
        ReferenceEquals(draft, Draft) && _origin is { } path && path == file() &&
        _store.Save(path, draft, write);
}
