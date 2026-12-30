using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class MultiplayerStore
{
    private readonly SemaphoreSlim _gate = new(1);
    private MultiplayerCatalog? _saved;
    private static string FileName => Path.Combine(LauncherPaths.DataDir, "multiplayer-servers.json");
    internal MultiplayerCatalog Snapshot => _saved ?? MultiplayerCatalog.Default;

    internal async Task<bool> UpdateAsync(Func<MultiplayerCatalog, MultiplayerCatalog>? change, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            string path = FileName;
            var previous = _saved ?? await Task.Run(() => MultiplayerCatalog.Read(path), token);
            token.ThrowIfCancellationRequested();
            var current = change?.Invoke(previous) ?? previous;
            if (current != previous)
                await Task.Run(() => LauncherPaths.WriteAllTextAtomic(path, JsonSerializer.Serialize(current)), token);
            _saved = current;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
        finally { _gate.Release(); }
    }
}
