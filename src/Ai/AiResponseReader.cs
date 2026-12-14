using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;

namespace LauncherVI.Ai;

internal static class AiResponseReader
{
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    internal const int MaxEventBytes = 1024 * 1024;

    private static AiApiException TooLarge() =>
        new(413, "response_too_large", "AI 响应超出大小限制，已停止读取。");

    // Count the bytes actually delivered, including comments and line breaks, even for
    // chunked or decompressed responses. The caller consumes each buffer before the next read.
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
        HttpContent content, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength > MaxResponseBytes) throw TooLarge();
        await using Stream input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[8192];
        int remaining = MaxResponseBytes;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0) yield break;
            if (read > remaining) throw TooLarge();
            remaining -= read;
            yield return buffer.AsMemory(0, read);
        }
    }

    internal static async Task<string> ReadTextAsync(HttpContent content, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await foreach (var chunk in ReadChunksAsync(content, ct).ConfigureAwait(false))
            body.Write(chunk.Span);
        return Decode(body);
    }

    private static string Decode(MemoryStream bytes) =>
        Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF');

    internal static async Task ReadEventsAsync(HttpContent content, Action<string, string> onEvent,
        CancellationToken ct, bool allowJson = false)
    {
        using var line = new MemoryStream();
        var data = new StringBuilder();
        string eventName = "";
        int eventBytes = 0;
        bool json = false, afterCr = false;
        int prefixOffset = 0;

        void Dispatch()
        {
            if (data.Length > 0) onEvent(eventName, data.ToString());
            data.Clear();
            eventBytes = 0;
            eventName = "";
        }

        void EndLine()
        {
            string value = Decode(line);
            eventBytes += (int)line.Length;
            line.SetLength(0);
            prefixOffset = 0;
            if (value.Length == 0) { Dispatch(); return; }
            if (eventBytes > MaxEventBytes) throw TooLarge();
            if (value.StartsWith("event:", StringComparison.Ordinal))
                eventName = value[6..].Trim();
            else if (value.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(value.AsSpan(value.StartsWith("data: ", StringComparison.Ordinal) ? 6 : 5));
            }
        }

        await foreach (var chunk in ReadChunksAsync(content, ct).ConfigureAwait(false))
        {
            var rest = chunk;
            while (!rest.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                if (afterCr && rest.Span[0] == '\n') rest = rest[1..];
                afterCr = false;
                if (rest.IsEmpty) break;
                if (json) { line.Write(rest.Span); break; }

                int end = rest.Span.IndexOfAny((byte)'\r', (byte)'\n');
                line.Write(end < 0 ? rest.Span : rest.Span[..end]);
                // Some gateways mislabel full JSON as SSE. Preserve the body until EOF.
                if (allowJson && data.Length == 0)
                {
                    byte[] bytes = line.GetBuffer();
                    if (prefixOffset == 0 && line.Length >= 3 && bytes.AsSpan(0, 3).SequenceEqual(Encoding.UTF8.Preamble))
                        prefixOffset = 3;
                    while (prefixOffset < line.Length && bytes[prefixOffset] is (byte)' ' or (byte)'\t')
                        prefixOffset++;
                    if (prefixOffset < line.Length && bytes[prefixOffset] == '{')
                    {
                        json = true;
                        if (end >= 0) line.Write(rest.Span[end..]);
                        break;
                    }
                }
                if (line.Length > MaxEventBytes) throw TooLarge();
                if (end < 0) break;
                afterCr = rest.Span[end] == '\r';
                EndLine();
                rest = rest[(end + 1)..];
            }
        }
        if (json) onEvent("", Decode(line));
        else
        {
            if (line.Length > 0) EndLine();
            Dispatch();
        }
    }
}
