namespace LauncherVI;

internal static class UpdatePromotion
{
    internal static async Task<bool> TryAsync(bool healthProbe, Func<bool> crashed, Func<bool> promote,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || crashed()) return false;
        if (promote()) return true;
        if (!healthProbe) return false;
        // The helper may still be publishing the pending record at the first probe.
        await Task.Delay(500, token).ConfigureAwait(false);
        return !token.IsCancellationRequested && !crashed() && promote();
    }
}
