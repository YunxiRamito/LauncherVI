using System.IO;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class WorkshopPackageCache
{
    internal static void RequireStagingSpace(string destination, long bytes, string language)
    {
        if (DownloadPackageCache.HasSpace(destination, bytes)) return;
        string volume = Path.GetPathRoot(Path.GetFullPath(destination))!;
        string size = LauncherPaths.FormatBytes(bytes);
        throw new InvalidDataException(LauncherWorkshopStore.Loc(language,
            $"工坊暂存空间不足。请确保 {volume} 至少有 {size} 可用空间后重试。",
            $"工坊暫存空間不足。請確保 {volume} 至少有 {size} 可用空間後重試。",
            $"Not enough space for Workshop staging. Make sure {volume} has at least {size} free and try again.",
            $"ワークショップの一時保存に必要な空き容量が不足しています。{volume} に {size} 以上の空きを確保してから、もう一度お試しください。"));
    }

    internal static async Task<string> FetchAsync(string destination, string? hash, long size,
        Func<Task<string>> download, CancellationToken cancellation, string language = "zh-CN",
        long remainingArchiveBytes = 0)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!LauncherWorkshopCatalogParser.ValidPackageMetadata(size, hash))
            throw new InvalidDataException("Invalid workshop package size or SHA-256.");
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false)
            ?? throw new InvalidDataException("Invalid workshop package SHA-256.");
        // Workshop creates a fresh staging file, even for cache hits. No .part
        // from a different downloader can contribute bytes to this copy.
        long stagingBytes = checked(size + Math.Max(0, remainingArchiveBytes));
        RequireStagingSpace(destination, stagingBytes, language);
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
        // A same-volume cache copy must leave room for the remaining components.
        if (remainingArchiveBytes <= 0 ||
            !string.Equals(Path.GetPathRoot(destination), Path.GetPathRoot(DownloadPackageCache.Location),
                StringComparison.OrdinalIgnoreCase) || DownloadPackageCache.HasSpace(destination, stagingBytes))
            await lease.StoreAsync(destination, size, cancellation).ConfigureAwait(false);
        return actual;
    }

    internal static async Task RememberAsync(string source, string hash, long size, CancellationToken cancellation)
    {
        using var lease = await DownloadPackageCache.AcquireAsync(hash, cancellation).ConfigureAwait(false);
        if (lease != null) await lease.StoreAsync(source, size, cancellation).ConfigureAwait(false);
    }
}
