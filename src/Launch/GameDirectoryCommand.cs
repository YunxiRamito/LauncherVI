using System.IO;

namespace LauncherVI;

internal sealed class GameDirectoryCommand
{
    private long _generation;

    internal async Task RunAsync(Func<string> read, Action<string> reveal, Func<Task> configure,
        CancellationToken token, Func<string, bool>? exists = null)
    {
        token.ThrowIfCancellationRequested();
        long request = ++_generation;
        string path = read();
        bool present = await Task.Run(() => (exists ?? Directory.Exists)(path), token).WaitAsync(token);
        if (token.IsCancellationRequested || request != _generation || path != read()) return;
        if (present) reveal(path);
        else await configure();
    }
}
