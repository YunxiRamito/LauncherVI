using System.IO;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class WorkshopPackageCache
{
    internal static async Task<string> FetchAsync(string destination, string? hash, long size,
        Func<Task<string>> download, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!LauncherWorkshopCatalogParser.ValidPackageMetadata(size, hash))
            throw new InvalidDataException("Invalid workshop package size or SHA-256.");
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false)
            ?? throw new InvalidDataException("Invalid workshop package SHA-256.");
        if (await lease.RestoreAsync(destination, size, cancellation, maxBytes: LauncherWorkshopStore.MaxPackageBytes)
            .ConfigureAwait(false))
            return hash!.ToLowerInvariant();

        // Restore verifies the copy. A fresh transfer must also match on disk even when
        // the optional cache store skips the copy or cannot write it.
        var actual = await download().ConfigureAwait(false);
        using var package = File.OpenRead(destination);
        if (package.Length != size || !string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase) ||
            !Convert.ToHexString(await SHA256.HashDataAsync(package, cancellation).ConfigureAwait(false))
                .Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Workshop package size or SHA-256 mismatch.");
        await lease.StoreAsync(destination, size, cancellation).ConfigureAwait(false);
        return actual;
    }

    internal static async Task RememberAsync(string source, string hash, long size, CancellationToken cancellation)
    {
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false);
        if (lease != null) await lease.StoreAsync(source, size, cancellation).ConfigureAwait(false);
    }
}
