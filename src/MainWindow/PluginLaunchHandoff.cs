using LauncherVI.Plugins;

namespace LauncherVI;

internal static class PluginLaunchHandoff
{
    internal static async Task<bool> ReleaseAsync(IEnumerable<ILaunchHandoffObserver> observers, int timeoutMs = 3000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        var token = timeout.Token;
        // Even a plugin blocking synchronously before its first await must not stall the UI.
        var releases = observers.Select(observer => Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return await observer.PrepareForGameLaunchAsync(token).ConfigureAwait(false);
            }
            catch (Exception) { return false; }
        })).ToArray();
        try
        {
            bool[] results = await Task.WhenAll(releases).WaitAsync(token).ConfigureAwait(false);
            return results.All(ok => ok);
        }
        catch (OperationCanceledException) { return false; }
    }
}
