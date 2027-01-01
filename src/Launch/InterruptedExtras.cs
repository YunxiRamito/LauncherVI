namespace LauncherVI;

// Session only. Rebuild choices from the live inventory on a later launch.
internal sealed class InterruptedExtras
{
    private readonly Dictionary<string, int> _pending = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string repo, string version, string path) =>
        string.Join('\0', repo, version, path.TrimEnd('\\', '/'));

    internal void Defer(string repo, string version, string path, int generation) =>
        _pending[Key(repo, version, path)] = generation;

    internal bool ShouldRetry(string repo, string version, string path, int generation) =>
        _pending.TryGetValue(Key(repo, version, path), out var previous) && previous != generation;

    internal void Clear(string repo, string version, string path) =>
        _pending.Remove(Key(repo, version, path));
}
