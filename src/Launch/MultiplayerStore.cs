using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class MultiplayerStore
{
    private readonly SemaphoreSlim _gate = new(1);
    private MultiplayerCatalog? _saved;
    private static string FileName => Path.Combine(LauncherPaths.DataDir, "multiplayer-servers.json");
    private MultiplayerListing[] _listings = [];
    private string _language = "zh-CN";
    internal MultiplayerCatalog Snapshot { get; private set; } = MultiplayerCatalog.Default;
    internal void SetDirectory(MultiplayerListing[] listings, string language)
    {
        _listings = listings;
        _language = language;
        Snapshot = (_saved ?? MultiplayerCatalog.Default).WithDirectory(listings, language);
    }

    internal async Task<bool> UpdateAsync(Func<MultiplayerCatalog, MultiplayerCatalog>? change, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            string path = FileName;
            var previous = _saved ?? await Task.Run(() => MultiplayerCatalog.Read(path), token);
            token.ThrowIfCancellationRequested();
            var current = change?.Invoke(previous.WithDirectory(_listings, _language)).LocalOnly() ?? previous;
            if (change is not null)
                await Task.Run(() => LauncherPaths.WriteAllTextAtomic(path, JsonSerializer.Serialize(current)), token);
            _saved = current;
            Snapshot = current.WithDirectory(_listings, _language);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
        finally { _gate.Release(); }
    }
}
