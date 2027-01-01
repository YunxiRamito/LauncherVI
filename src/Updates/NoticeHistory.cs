using System.IO;
using System.Security;
using LauncherVI.Engine;

namespace LauncherVI.Updates;

// UI owns the list. Background writes consume immutable snapshots in acknowledgment order.
internal sealed class NoticeHistory(string path, Action<string, string> write, Action<Exception> report)
{
    private readonly List<string> _ids = [];
    private Task _tail = Task.CompletedTask;
    internal bool Loaded { get; private set; }
    internal bool Contains(string id) => _ids.Contains(id);

    internal async Task LoadAsync(CancellationToken token)
    {
        if (Loaded || token.IsCancellationRequested) return;
        try
        {
            var ids = await Task.Run(() =>
            {
                var file = new FileInfo(path);
                return file is { Exists: true, Length: <= 16 * 1024 } && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    ? File.ReadLines(path).Where(LauncherNotices.ValidId).TakeLast(128).ToArray() : [];
            }, token).WaitAsync(token);
            if (!Loaded && !token.IsCancellationRequested) _ids.AddRange(ids);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { report(e); }
        finally { if (!token.IsCancellationRequested) Loaded = true; }
    }

    internal Task AcknowledgeAsync(string id, CancellationToken token)
    {
        if (!Loaded || token.IsCancellationRequested || !LauncherNotices.ValidId(id) || Contains(id))
            return Task.CompletedTask;
        if (_ids.Count == 128) _ids.RemoveAt(0);
        _ids.Add(id);
        return _tail = PersistAsync(_tail, string.Join('\n', _ids));
    }

    private async Task PersistAsync(Task previous, string snapshot)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { /* The module observes each write independently. */ }
        try { await Task.Run(() => write(path, snapshot)).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { report(e); }
    }
}
