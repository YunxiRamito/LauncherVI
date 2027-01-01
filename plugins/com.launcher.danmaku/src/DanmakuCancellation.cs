namespace LauncherV.Danmaku;

internal static class DanmakuCancellation
{
    // Signal immediately. A slow network callback must never hold the window or lifecycle lock.
    internal static async Task StopAsync(CancellationTokenSource source, Task? loop = null)
    {
        try
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
            if (loop != null) await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
        finally { source.Dispose(); }
    }
}
