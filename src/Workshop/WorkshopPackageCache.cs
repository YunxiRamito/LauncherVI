using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class WorkshopPackageCache
{
    internal static async Task<string> FetchAsync(string destination, string? hash, long size,
        Func<Task<string>> download, CancellationToken cancellation)
    {
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false);
        if (lease == null) return await download().ConfigureAwait(false);
        if (await lease.RestoreAsync(destination, size, cancellation, maxBytes: 1L << 30).ConfigureAwait(false))
            return hash!.ToLowerInvariant();
        var actual = await download().ConfigureAwait(false);
        if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        await lease.StoreAsync(destination, size, cancellation).ConfigureAwait(false);
        return actual;
    }

    internal static async Task RememberAsync(string source, string hash, long size, CancellationToken cancellation)
    {
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false);
        if (lease != null) await lease.StoreAsync(source, size, cancellation).ConfigureAwait(false);
    }
}
