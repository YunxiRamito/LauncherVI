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
        HttpContent content, [EnumeratorCancellation] CancellationToken ct, TimeSpan? idleTimeout = null)
    {
        ct.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength > MaxResponseBytes) throw TooLarge();
        using var idle = idleTimeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var readToken = idle?.Token ?? ct;
        idle?.CancelAfter(idleTimeout.GetValueOrDefault());
        await using Stream input = await content.ReadAsStreamAsync(readToken).ConfigureAwait(false);
        byte[] buffer = new byte[8192];
        int remaining = MaxResponseBytes;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            idle?.CancelAfter(idleTimeout.GetValueOrDefault());
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), readToken).ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            idle?.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) yield break;
            if (read > remaining) throw TooLarge();
            remaining -= read;
            yield return buffer.AsMemory(0, read);
        }
    }

    internal static async Task<string> ReadTextAsync(HttpContent content, CancellationToken ct, TimeSpan? idleTimeout = null)
    {
        using var body = new MemoryStream();
        await foreach (var chunk in ReadChunksAsync(content, ct, idleTimeout).ConfigureAwait(false))
            body.Write(chunk.Span);
        return Decode(body);
    }

    private static string Decode(MemoryStream bytes) =>
        Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF');

    // Retry only a transport failure before the first semantic event. SSE comments keep the
    // connection alive, but cannot commit this request to a site or complete a tool round.
    internal static async Task RunOfficialAsync(IReadOnlyList<Uri> origins,
        Func<Uri, Action<AiStreamEvent>, Task> send, Action<AiStreamEvent> onEvent, CancellationToken ct,
        Func<bool>? current = null)
    {
        void CheckCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (current?.Invoke() == false) throw new OperationCanceledException(ct);
        }

        foreach (var origin in origins)
        {
            CheckCurrent();
            bool started = false, done = false;
            try
            {
                await send(origin, evt =>
                {
                    CheckCurrent();
                    started = true;
                    if (evt.Kind == AiStreamEventKind.Error)
                        throw new AiApiException(500, evt.ErrorCode ?? "stream_error", evt.ErrorMessage ?? "AI stream error");
                    done = evt.Kind == AiStreamEventKind.Done;
                    onEvent(evt);
                }).ConfigureAwait(false);
                CheckCurrent();
                if (done) return;
                if (started) throw IncompleteStream();
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                CheckCurrent();
                if (started) throw IncompleteStream();
            }
        }
        throw new AiApiException(0, "network_error", "连接官方 AI 服务失败，请稍后重试。");
    }

    internal static AiApiException IncompleteStream() =>
        new(0, "stream_incomplete", "官方 AI 回复中断，本次响应未完成，请重试。");

    internal static readonly TimeSpan OfficialIdleTimeout = TimeSpan.FromSeconds(30);

    internal static async Task ReadOfficialEventsAsync(HttpContent content, Action<AiStreamEvent> onEvent,
        CancellationToken ct, TimeSpan? idleTimeout = null)
    {
        bool terminal = false;
        await ReadEventsAsync(content, (name, data) =>
        {
            var evt = AiProtocolParsers.ParseOfficialSseEvent(name, data);
            if (evt is null) return;
            terminal = evt.Kind is AiStreamEventKind.Done or AiStreamEventKind.Error;
            onEvent(evt);
        }, ct, idleTimeout: idleTimeout ?? OfficialIdleTimeout, terminalReceived: () => terminal).ConfigureAwait(false);
    }

    internal static async Task ReadEventsAsync(HttpContent content, Action<string, string> onEvent,
        CancellationToken ct, bool allowJson = false, TimeSpan? idleTimeout = null, Func<bool>? terminalReceived = null)
    {
        using var line = new MemoryStream();
        var data = new StringBuilder();
        string eventName = "";
        int eventBytes = 0;
        bool json = false, afterCr = false;
        int prefixOffset = 0;

        void Dispatch()
        {
            // An empty official tool/error frame must not disappear between a
            // valid tool batch and its terminal event. Comments still stay silent.
            if (data.Length > 0 || (terminalReceived is not null && eventName.Length > 0))
                onEvent(eventName, data.ToString());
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

        await foreach (var chunk in ReadChunksAsync(content, ct, idleTimeout).ConfigureAwait(false))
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
                if (terminalReceived?.Invoke() == true) return;
                rest = rest[(end + 1)..];
            }
        }
        // Official SSE requires a complete blank-line delimiter. Preserve BYOK's EOF tolerance.
        if (terminalReceived is not null) return;
        if (json) onEvent("", Decode(line));
        else
        {
            if (line.Length > 0) EndLine();
            Dispatch();
        }
    }
}
