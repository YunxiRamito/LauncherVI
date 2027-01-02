using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI.Updates;

public sealed partial class UpdateFeedClient
{
    // The running application opts in. The updater, recovery tools and legacy
    // clients only ever see the original complete, signed schema-1 package.
    public string? DeltaBaseVersion { get; init; }
    internal string DeltaInstallDirectory { get; init; } = AppContext.BaseDirectory;

    private async Task<bool> TryRebuildAsync(UpdateRelease release, Uri[] sources, string destination,
        Action<long, long>? progress, CancellationToken token)
    {
        if (DeltaBaseVersion is not { } from || release.Channel != "alpha" ||
            !UpdateVersion.IsValid(from) || !UpdateVersion.IsValid(release.Version) ||
            UpdateVersion.Compare(from, V2Floor) < 0 || UpdateVersion.Compare(from, release.Version) >= 0)
            return false;

        if (!UpdateRuntimeIdentity.Matches(UpdateRuntimeIdentity.Capture(DeltaInstallDirectory), release.Runtime))
            return false;

        // Only static package hosts can serve optional assets. No caller-supplied
        // URL, redirect policy, or extra network client comes from a patch plan.
        var candidates = sources.Where(uri => uri.Host == "dl.ramirinko.top" ||
            IsGitHubReleaseUri(uri) || IsGitHubProxyReleaseUri(uri)).ToArray();
        string stem = $"LauncherVI-{release.Version}-from-{from}";
        var recipe = await FindDeltaAsync(candidates, stem, from, release, token).ConfigureAwait(false);
        if (recipe is null) return false;

        var (feed, patches) = recipe.Value;
        var ordered = candidates.Prepend(feed).Distinct().ToArray();
        foreach (var patch in patches)
        {
            token.ThrowIfCancellationRequested();
            // The destination already includes a unique download id.
            string path = destination + ".delta";
            string output = destination + ".rebuild";
            bool ownsPatch = false, ownsOutput = false;
            try
            {
                Uri source = await DownloadArtifactAsync(patch, ordered, path, progress, token).ConfigureAwait(false);
                ownsPatch = true;
                // Keep the verified input locked between the file check and reopening it in the decoder.
                await using (var input = File.OpenRead(path))
                {
                    if (input.Length != patch.SizeBytes || !CryptographicOperations.FixedTimeEquals(
                        await SHA256.HashDataAsync(input, token).ConfigureAwait(false), Convert.FromHexString(patch.Sha256)))
                        throw new InvalidDataException("Staged patch changed.");
                    DeltaArchive.Rebuild(path, DeltaInstallDirectory, output, token);
                    ownsOutput = true;
                }
                await using (var zip = File.OpenRead(output))
                {
                    if (zip.Length != release.SizeBytes || !CryptographicOperations.FixedTimeEquals(
                        await SHA256.HashDataAsync(zip, token).ConfigureAwait(false), Convert.FromHexString(release.Sha256)))
                        throw new InvalidDataException("Rebuilt ZIP does not match the complete signed release.");
                }
                token.ThrowIfCancellationRequested();
                File.Move(output, destination);
                ownsOutput = false;
                LastDownloadFeedUri = source;
                LogDelta($"verified {patch.PackageFile} bytes={patch.SizeBytes} complete={release.SizeBytes}");
                return true;
            }
            catch (Exception error) when (RecoverableDeltaFailure(error))
            {
                token.ThrowIfCancellationRequested();
                LogDelta($"fallback {patch.PackageFile} reason={error.GetType().Name}");
                // Both patch flavors depend on all unchanged files.
                if (error is DeltaBaseMismatchException) break;
            }
            finally
            {
                if (ownsOutput) DeltaArchive.TryDeleteTemporary(output);
                if (ownsPatch) DeltaArchive.TryDeleteTemporary(path);
            }
        }
        return false;
    }

    private async Task<(Uri Feed, Artifact[] Patches)?> FindDeltaAsync(Uri[] sources, string stem,
        string from, UpdateRelease release, CancellationToken token)
    {
        // A missing optional index must not delay a full update by a transfer timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        foreach (Uri feed in sources)
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            probe.CancelAfter(TimeSpan.FromMilliseconds(1250));
            try
            {
                using var response = await GetAsync(ResolvePackageUri(feed, stem + ".delta.json"), probe.Token)
                    .ConfigureAwait(false);
                byte[] bytes = await ReadBoundedAsync(response.Content, 16384, probe.Token).ConfigureAwait(false);
                using var signed = ReadSignedPayload(bytes, _trustedRsaPublicKeyPem);
                return (feed, ParseDelta(signed.RootElement, stem, from, release));
            }
            catch (Exception error) when (RecoverableDeltaFailure(error) || error is OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) break;
            }
        }
        return null;
    }

    // The target digest binds this independent signature to the exact bytes
    // selected by the fresh, trusted v2 envelope, including across mirror lag.
    private static Artifact[] ParseDelta(JsonElement data, string stem, string from, UpdateRelease release)
    {
        if (data.GetProperty("schema").GetInt32() != 1 ||
            RequiredString(data, "kind", 32) != "launcher-delta-v1" ||
            RequiredString(data, "channel", 24) != release.Channel ||
            RequiredString(data, "from", 43) != from || RequiredString(data, "to", 43) != release.Version ||
            RequiredString(data, "runtime", 160) != release.Runtime ||
            RequiredString(data, "targetSha256", 64) != release.Sha256 ||
            data.GetProperty("targetSize").GetInt64() != release.SizeBytes)
            throw new InvalidDataException("Mismatched delta target.");

        List<Artifact> result = [];
        foreach (string mode in new[] { "binary", "files" })
        {
            if (!data.TryGetProperty(mode, out var entry)) continue;
            string hash = RequiredString(entry, "sha256", 64);
            long size = entry.GetProperty("sizeBytes").GetInt64();
            if (size is <= 0 or > (128L << 20) || size >= release.SizeBytes || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid delta artifact.");
            result.Add(new($"{stem}.{mode}.delta", size, hash));
        }
        if (result.Count == 0) throw new InvalidDataException("Missing delta artifacts.");
        return result.OrderBy(item => item.SizeBytes).ToArray();
    }

    private static bool RecoverableDeltaFailure(Exception error) =>
        error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or FormatException or CryptographicException or InvalidOperationException
            or KeyNotFoundException or ArgumentException or OverflowException or NotSupportedException;

    private void LogDelta(string message)
    {
        try { TransferLog?.Invoke("delta " + message); }
        catch (Exception) { /* Diagnostics cannot change the transfer result. */ }
    }
}
