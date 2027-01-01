using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

internal static class ParallelDownloadChecks
{
    private const int MiB = 1024 * 1024;
    private const int Offset = 3079;
    private const string Key = "fixture/asset.bin";
    private static readonly Uri Asset = new(RepositoryDownloadRoutes.CcRoot + Key);
    private enum Mode { Complete, Legacy, WrongRange, DuplicateTickets, Interrupted }

    private sealed class PauseFirstChunk(LauncherDownloadGate transfers) : IProgress<(long Received, long Total)>
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report((long Received, long Total) value)
        {
            if (Ready.Task.IsCompleted) return;
            transfers.SetPaused(Key, true);
            Ready.TrySetResult();
        }
    }

    internal static async Task RunAsync(Action<bool, string> check, string data)
    {
        // Unaligned prefix and tail, with different bytes in each chunk.
        var transfers = new LauncherDownloadGate();
        var bytes = new byte[10 * MiB + 19273];
        new Random(101).NextBytes(bytes);
        string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string part = Path.Combine(data, "parallel.bin.part");
        Directory.CreateDirectory(data);
        foreach (var mode in Enum.GetValues<Mode>())
        {
            await File.WriteAllBytesAsync(part, bytes[..Offset]);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // Exercise the upper bound without allocating a 100 MiB mock body.
            int total = mode == Mode.Legacy ? 100 * MiB : bytes.Length;
            var mirror = new Mirror(bytes, total, mode);
            using var client = new HttpClient(mirror);
            using var scope = transfers.Bind(Key);
            var progress = mode == Mode.Complete ? new PauseFirstChunk(transfers) : null;
            Task<bool> transfer = RepositoryDownloadRoutes.TryParallelAsync(client, Asset, part, Offset, total,
                sha, progress, false, TimeSpan.FromSeconds(5), cancellation.Token);
            if (progress != null)
            {
                await Task.WhenAny(progress.Ready.Task, transfer).WaitAsync(cancellation.Token);
                await Task.Delay(80, cancellation.Token);
                check(transfers.IsPaused(Key) && !transfer.IsCompleted,
                    "CC pause also holds siblings whose headers arrived after the pause");
                transfers.SetPaused(Key, false);
            }
            bool success = false, cancelled = false, rejected = false;
            if (mode == Mode.Interrupted)
            {
                // Hold the second range open while higher offsets complete. A sparse file length
                // must never be treated as a usable resume point after cancellation.
                await Task.WhenAny(transfer, mirror.OtherRangesSent.Task).WaitAsync(cancellation.Token);
                check(mirror.OtherRangesSent.Task.IsCompletedSuccessfully, "CC ranges can finish out of order");
                cancellation.Cancel();
            }
            try { success = await transfer; }
            catch (OperationCanceledException) when (mode == Mode.Interrupted && cancellation.IsCancellationRequested)
            { cancelled = true; }
            catch (HttpRequestException) when (mode is Mode.WrongRange or Mode.DuplicateTickets)
            { rejected = true; }
            var actual = await File.ReadAllBytesAsync(part);
            check(mirror.Batches == 1 && mirror.Ranges.Count == (mode == Mode.Legacy ? 32 : 6),
                $"CC issues one bounded range batch ({mode})");
            check(!Directory.EnumerateFiles(data).Any(f => f.StartsWith(part + ".", StringComparison.OrdinalIgnoreCase)), $"CC removes segment scratch files ({mode})");
            switch (mode)
            {
                case Mode.Complete:
                    check(success && mirror.Requests.Count == mirror.Ranges.Count && mirror.Peak is > 1 and <= 32 &&
                          actual.AsSpan().SequenceEqual(bytes), "CC merges concurrent ranges and preserves the existing prefix");
                    break;
                case Mode.Legacy:
                    check(!success && mirror.Requests.IsEmpty && actual.AsSpan().SequenceEqual(bytes.AsSpan(0, Offset)),
                        "A single legacy ticket falls back without spending a range ticket or changing the partial file");
                    break;
                case Mode.WrongRange:
                    check(rejected && actual.AsSpan().SequenceEqual(bytes.AsSpan(0, Offset)),
                        "CC rejects a shifted first Content-Range without appending later bytes");
                    break;
                case Mode.DuplicateTickets:
                    check(rejected && mirror.Requests.IsEmpty && actual.AsSpan().SequenceEqual(bytes.AsSpan(0, Offset)),
                        "CC rejects repeated tickets before starting any transfer");
                    break;
                case Mode.Interrupted:
                    check(cancelled && actual.Length >= Offset && actual.Length <= mirror.Ranges[1].Start &&
                          actual.AsSpan().SequenceEqual(bytes.AsSpan(0, actual.Length)),
                        "CC cancellation leaves only a continuous, resumable prefix");
                    break;
            }
        }
        using var unused = new HttpClient(new Mirror(bytes, bytes.Length, Mode.Complete));
        check(!await RepositoryDownloadRoutes.TryParallelAsync(unused, Asset, part, Offset, Offset + 8 * MiB - 1,
                sha, null, false, TimeSpan.FromSeconds(5), default) &&
              !await RepositoryDownloadRoutes.TryParallelAsync(unused, Asset, part, Offset, bytes.Length,
                "invalid", null, false, TimeSpan.FromSeconds(5), default),
            "Short remainders and invalid hashes do not request parallel tickets");
    }

    private sealed class Mirror(byte[] bytes, int total, Mode mode) : HttpMessageHandler
    {
        internal readonly List<(long Start, long End)> Ranges = [];
        internal readonly ConcurrentDictionary<int, byte> Requests = new();
        internal readonly TaskCompletionSource OtherRangesSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Batches, Peak;
        private int _active, _sent;
        private static string Ticket(int index) => $"single_use_range_ticket_{index:D2}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                if (request.RequestUri != new Uri(Asset, "/api/repository/ticket") || ++Batches != 1)
                    throw new InvalidOperationException("Unexpected ticket request");
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var body = json.RootElement;
                if (body.GetProperty("path").GetString() != Key) throw new InvalidOperationException("Wrong asset");
                long next = Offset;
                foreach (var range in body.GetProperty("ranges").EnumerateArray())
                {
                    long start = range.GetProperty("start").GetInt64(), end = range.GetProperty("end").GetInt64();
                    if (start != next || end < start || end >= total) throw new InvalidOperationException("Invalid range partition");
                    Ranges.Add((start, end));
                    next = end + 1;
                }
                if (next != total) throw new InvalidOperationException("Missing tail");
                var tickets = Enumerable.Range(0, Ranges.Count).Select(Ticket).ToArray();
                if (mode == Mode.DuplicateTickets) tickets[^1] = tickets[0];
                return new(HttpStatusCode.OK) { Content = mode == Mode.Legacy
                    ? JsonContent.Create(new { ticket = Ticket(0) })
                    : JsonContent.Create(new { tickets }) };
            }

            var header = request.Headers.Range;
            var span = header?.Ranges.Single();
            int index = Ranges.FindIndex(r => r.Start == span?.From && r.End == span?.To);
            if (request.Method != HttpMethod.Get || request.RequestUri != Asset || header?.Unit != "bytes" ||
                index < 0 || request.Headers.GetValues("X-Repository-Ticket").Single() != Ticket(index) || !Requests.TryAdd(index, 0))
                throw new InvalidOperationException("Range ticket does not match GET");
            lock (Ranges) Peak = Math.Max(Peak, ++_active);
            try
            {
                if (mode == Mode.Interrupted && index == 1) await Task.Delay(Timeout.Infinite, token);
                await Task.Delay(index == 0 ? 35 : 5, token);
                var (from, to) = Ranges[index];
                var content = new ByteArrayContent(bytes, (int)from, (int)(to - from + 1));
                long shift = mode == Mode.WrongRange && index == 0 ? 1 : 0;
                content.Headers.ContentRange = new ContentRangeHeaderValue(from + shift, to + shift, bytes.Length);
                content.Headers.ContentLength = to - from + 1;
                if (Interlocked.Increment(ref _sent) == Ranges.Count - 1) OtherRangesSent.TrySetResult();
                return new(HttpStatusCode.PartialContent) { Content = content };
            }
            finally { lock (Ranges) _active--; }
        }
    }
}
