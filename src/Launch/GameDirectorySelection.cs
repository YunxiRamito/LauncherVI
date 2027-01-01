using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class GameDirectorySelection
{
    private int _active;

    internal sealed class Preview
    {
        private Func<bool>? _current;
        internal string? Path { get; private set; }
        internal void Clear() => (Path, _current) = (null, null);

        internal bool Apply(Func<string?, bool> save)
        {
            if (Path is null || _current?.Invoke() != true || !save(Path)) return false;
            Clear();
            return true;
        }

        internal async Task<(string Path, GameDirectoryProbe Probe)?> ChooseAsync(GameDirectorySelection selection,
            Func<Task<string?>> pick, Func<bool> visible, Func<bool> current, Action<string> checking, CancellationToken token)
        {
            bool Active() => visible() && current();
            async Task<string?> Browse()
            {
                var path = await pick();
                if (path != null && !token.IsCancellationRequested && Active())
                {
                    Clear();
                    checking(path);
                }
                return path;
            }
            return await selection.ChooseAsync(Browse, Active, path =>
            {
                Path = path;
                _current = current;
                return true;
            }, token);
        }
    }

    internal async Task<(string Path, GameDirectoryProbe Probe)?> ChooseAsync(
        Func<Task<string?>> pick, Func<bool> current, Func<string?, bool> select, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _active, 1) != 0) return null;
        try
        {
            if (token.IsCancellationRequested || !current()) return null;
            string? path = await pick();
            if (path is null || token.IsCancellationRequested || !current()) return null;
            var probe = await Task.Run(() => LauncherGameDirProbe.Inspect(path), token).WaitAsync(token);
            if (token.IsCancellationRequested || !current()) return null;
            if (probe.State == GameDirectoryState.Nested && !select(probe.NestedDirectory)) return null;
            if (probe.State == GameDirectoryState.Ready && !select(path)) return null;
            return (path, probe);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally { Volatile.Write(ref _active, 0); }
    }
}
