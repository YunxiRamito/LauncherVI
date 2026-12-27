using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace LauncherVI;

internal static partial class RepositoryDownloadRoutes
{
    static partial void SelectPackageClient(ref HttpClient client);

    internal static HttpClient PackageClient(HttpClient fallback)
    {
        SelectPackageClient(ref fallback);
        return fallback;
    }

    // Keep the original transport (including theme range requests) for R2.
    // At most one attempt per source. A rejected quota check counts as an attempt.
    internal static async Task<string> DownloadPackageAsync(Uri original, string destination,
        long size, long limit, string? expected, Action<long, long>? report, CancellationToken cancellation,
        Func<Task<string>> fromOrigin, Func<Exception, bool>? retryable = null,
        bool githubFirst = false, bool allowGithubFallback = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsMirrorable(original, expected)) return await fromOrigin().ConfigureAwait(false);
        if (size < 0 || size > limit || limit <= 0) throw new InvalidDataException("Invalid package size");
        bool triedCc = false, preferGithub = githubFirst && HostedDownloads.Release(original, expected);
        var settings = Settings();
        Task<string?> Mirror(bool force) => TryDownloadPackageCcAsync(original, destination, size, limit,
            expected, report, cancellation, () => triedCc = true, force);
        if (!preferGithub && await Mirror(false).ConfigureAwait(false) is { } digest) return digest;
        cancellation.ThrowIfCancellationRequested();
        var session = OnlineOperation.SessionToken;
        session.ThrowIfCancellationRequested();
        ReportRoute(false, triedCc, !IsR2(original));
        try { return await fromOrigin().ConfigureAwait(false); }
        catch (Exception error) when (!triedCc && !cancellation.IsCancellationRequested &&
            !session.IsCancellationRequested && !OnlineOperation.SessionToken.IsCancellationRequested &&
            (preferGithub
                ? allowGithubFallback && (settings.Auto || settings.UseCc) && GithubUnavailable(error)
                : settings.Auto && Automatic && (error is HttpRequestException or IOException or InvalidDataException
                    or OperationCanceledException or TimeoutException || retryable?.Invoke(error) == true)))
        {
            if (await Mirror(true).ConfigureAwait(false) is { } retry) return retry;
            cancellation.ThrowIfCancellationRequested();
            throw;
        }
    }

    // Generic HTTP errors include blocked redirects. Only retry known connectivity failures
    // and temporary outages, after excluding caller and session cancellation above.
    private static bool GithubUnavailable(Exception error) => error is
        TimeoutException or OperationCanceledException or
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } or
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } or
        IOException { InnerException: System.Net.Sockets.SocketException };

    // Never send tickets through the caller's HTTP client.
    private static async Task<string?> TryDownloadPackageCcAsync(Uri original, string destination,
        long size, long limit, string? expected, Action<long, long>? report, CancellationToken cancellation,
        Action onCcAttempt, bool switched)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsMirrorable(original, expected)) return null;
        bool automatic = Automatic;
        string scratch = destination + "." + Guid.NewGuid().ToString("N") + ".cc";
        var timeout = TimeSpan.FromSeconds(30);
        try
        {
            var uri = await ResolveAsync(original, size, cancellation, onCcAttempt: onCcAttempt, forceCc: switched,
                sha256: expected).ConfigureAwait(false);
            if (uri == original) return null;
            using var client = CreateTransferClient(uri) ?? throw new HttpRequestException("CC 文件地址无效。");
            ReportRoute(true, switched);
            RepositorySpeedMeter? meter = null;
            if (size <= 0 || expected is not { Length: 64 } ||
                !await TryParallelAsync(client, uri, scratch, 0, size, expected,
                    report is null ? null : new PackageProgress(report), switched, timeout, cancellation,
                    value => meter = value).ConfigureAwait(false))
            {
                using var slot = await EnterSlotAsync(cancellation).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                await AttachTicketAsync(client, request, cancellation).ConfigureAwait(false);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                idle.CancelAfter(timeout);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new RepositoryMirrorQuotaException();
                long? length = response.Content.Headers.ContentLength;
                if (response.StatusCode != HttpStatusCode.OK || length > limit || (size > 0 && length.HasValue && length != size))
                    throw new HttpRequestException("CC 返回的安装包无效。");
                await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                using var body = new Engine.LauncherDownloadGate.Body(idle, timeout);
                // A legacy single-ticket server can leave an empty parallel staging file.
                await using var output = new FileStream(scratch, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                meter = new RepositorySpeedMeter(true);
                byte[] buffer = new byte[81920];
                while (true)
                {
                    int count = await body.ReadAsync(input, buffer).ConfigureAwait(false);
                    if (count == 0) break;
                    if (output.Position + count > limit || (size > 0 && output.Position + count > size))
                        throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                    if (meter.Observe(count) && !switched && automatic && Automatic && size - output.Position > MiB)
                    {
                        meter.Switched();
                        throw new RepositorySlowTransferException();
                    }
                    report?.Invoke(output.Position, size > 0 ? size : length ?? 0);
                }
                if (length.HasValue && output.Position != length) throw new InvalidDataException();
            }
            string digest;
            await using (var verified = File.OpenRead(scratch))
            {
                if (verified.Length <= 0 || verified.Length > limit || (size > 0 && verified.Length != size))
                    throw new InvalidDataException();
                digest = Convert.ToHexString(await SHA256.HashDataAsync(verified, cancellation).ConfigureAwait(false)).ToLowerInvariant();
                if (!string.IsNullOrEmpty(expected) && !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(scratch, destination, overwrite: true);
            meter?.Complete();
            return digest;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && !OnlineOperation.SessionToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or TimeoutException)
        {
            if (!automatic && !(error is RepositoryNotMirroredException && HostedDownloads.Release(original, expected)))
                throw new HttpRequestException(error is RepositoryMirrorQuotaException ? error.Message :
                    "CC 安装包下载或校验失败，请稍后重试或切换到 R2。", error);
            return null;
        }
        finally
        {
            File.Delete(scratch);
        }
    }

    private sealed class PackageProgress(Action<long, long> report) : IProgress<(long Received, long Total)>
    {
        public void Report((long Received, long Total) value) => report(value.Received, value.Total);
    }
}
