using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Http.Json;

namespace LauncherVI;

internal sealed class RepositorySlowTransferException() : IOException("CC 传输持续缓慢，正在切换下载源。");

internal static partial class RepositoryDownloadRoutes
{
    private const int StreamLimit = 32;
    private const long MiB = 1024 * 1024;
    private static readonly SemaphoreSlim Slots = new(StreamLimit, StreamLimit);
    private sealed class Slot : IDisposable
    {
        public void Dispose() => Slots.Release();
    }

    internal static async Task<IDisposable> EnterSlotAsync(CancellationToken cancellation)
    {
        await Slots.WaitAsync(cancellation).ConfigureAwait(false);
        return new Slot();
    }

    private sealed record Interval(long Start, long End);
    private sealed record Batch(string[]? Tickets, string? Ticket);

    // All CC jobs in the process share the same budget. Do not hold a partial
    // allocation while waiting for more slots or queue already-issued tickets.
    internal static async Task<bool> TryParallelAsync(HttpClient client, Uri uri, string part, long start,
        long total, string sha256, IProgress<(long Received, long Total)>? progress, bool switched,
        TimeSpan idleTimeout, CancellationToken cancellation, Action<RepositorySpeedMeter>? onMeasured = null)
    {
        if (start < 0 || total <= start || total - start < 8 * MiB ||
            sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit)) return false;
        if (!uri.IsAbsoluteUri || !uri.AbsoluteUri.StartsWith(CcRoot, StringComparison.Ordinal) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) throw new HttpRequestException("CC 文件地址无效。");
        int desired = (int)Math.Min(StreamLimit, 1 + (total - start - 1) / (2 * MiB));
        int count = 0;
        var scratch = new FileStream?[desired];
        try
        {
            while (count < desired && Slots.Wait(0, cancellation)) count++;
            if (count < 2) return false;

            if (File.Exists(part) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("下载断点不能是链接。");
            // Only ever append a contiguous prefix to .part. An interrupted or
            // downgraded launcher must never interpret a sparse file as complete.
            await using var target = new FileStream(part, start == 0 ? FileMode.OpenOrCreate : FileMode.Open,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            if (target.Length != start) throw new InvalidDataException("断点已变化，请重新下载。");
            target.Position = start;
            long width = (total - start) / count;
            var ranges = Enumerable.Range(0, count).Select(i => new Interval(start + i * width,
                i == count - 1 ? total - 1 : start + (i + 1) * width - 1)).ToArray();
            using var batchRequest = new HttpRequestMessage(HttpMethod.Post, Api + "ticket")
            {
                Content = JsonContent.Create(new { path = uri.AbsoluteUri[CcRoot.Length..], ranges })
            };
            var proof = await AccountGrantAsync(null, cancellation, issuingTicket: true).ConfigureAwait(false);
            if (proof?.IsCurrent() == true) batchRequest.Headers.Add("X-Repository-Grant", proof.Value);
            var batch = await ReadAsync<Batch>(client, batchRequest, cancellation).ConfigureAwait(false);
            if (batch.Tickets == null && batch.Ticket != null) return false; // pre-batch server
            if (proof != null && !proof.IsCurrent()) return false;
            if (batch.Tickets is not { } tickets || tickets.Length != count ||
                tickets.Distinct(StringComparer.Ordinal).Count() != count ||
                tickets.Any(t => t is not { Length: >= 20 and <= 256 } ||
                    !t.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new HttpRequestException("CC 分片凭据无效。");

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var meter = new RepositorySpeedMeter(true);
            bool allowSwitch = !switched && Automatic;
            long received = start, lastPost = 0;
            Exception? failure = null;
            for (int i = 1; i < count; i++)
                scratch[i] = new FileStream(part + "." + Guid.NewGuid().ToString("N"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

            async Task Transfer(int index)
            {
                try
                {
                    var range = ranges[index];
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.Range = new(range.Start, range.End);
                    request.Headers.Add("X-Repository-Ticket", tickets[index]);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    idle.CancelAfter(idleTimeout);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                        .ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new RepositoryMirrorQuotaException();
                    var headers = response.Content.Headers;
                    long remaining = range.End - range.Start + 1;
                    if (response.StatusCode != HttpStatusCode.PartialContent ||
                        headers.ContentRange is not { Unit: "bytes" } actual || actual.From != range.Start ||
                        actual.To != range.End || actual.Length != total || headers.ContentLength != remaining ||
                        headers.ContentEncoding.Count != 0)
                        throw new HttpRequestException("CC 返回的分片范围无效。");
                    await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    using var body = new Engine.LauncherDownloadGate.Body(idle, idleTimeout);
                    var buffer = new byte[65536];
                    var output = scratch[index] ?? target;
                    while (remaining > 0)
                    {
                        int read;
                        try
                        {
                            read = await body.ReadAsync(input, buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)))
                                .ConfigureAwait(false);
                        }
                        catch (IOException) { throw new HttpRequestException("CC 分片传输中断。"); }
                        if (read == 0) throw new HttpRequestException("CC 分片传输中断。");
                        await output.WriteAsync(buffer.AsMemory(0, read), stop.Token).ConfigureAwait(false);
                        remaining -= read;
                        lock (meter)
                        {
                            received += read;
                            if (meter.Observe(read) && allowSwitch && total - received > MiB && Automatic)
                            {
                                meter.Switched();
                                throw new RepositorySlowTransferException();
                            }
                            long now = Environment.TickCount64;
                            if (now - lastPost >= 150 || received == total)
                            {
                                ReportRoute(true, switched);
                                progress?.Report((received, total));
                                lastPost = now;
                            }
                        }
                    }
                }
                catch (Exception error)
                {
                    if (Interlocked.CompareExchange(ref failure, error, null) == null) stop.Cancel();
                }
            }

            await Task.WhenAll(Enumerable.Range(0, count).Select(Transfer)).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (failure is OperationCanceledException) throw new HttpRequestException("CC 分片连接超时。");
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            for (int i = 1; i < count; i++)
            {
                var stream = scratch[i]!;
                stream.Position = 0;
                await stream.CopyToAsync(target, cancellation).ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
                scratch[i] = null;
            }
            if (target.Length != total) throw new InvalidDataException("CC 分片合并长度无效。");
            onMeasured?.Invoke(meter);
            return true; // caller verifies full SHA-256 before publishing
        }
        finally
        {
            if (count > 0) Slots.Release(count);
            foreach (var file in scratch)
                if (file != null) await file.DisposeAsync().ConfigureAwait(false);
        }
    }
}
