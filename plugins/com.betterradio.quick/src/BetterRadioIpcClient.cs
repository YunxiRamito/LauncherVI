using System.Text.Json;

namespace BetterRadio.Quick;

/// <summary>Strict, sequential v1/0.2 JSON lines over a pair of already trusted streams.</summary>
internal sealed class BetterRadioIpcClient(Stream input, Stream output, string mode = "observe",
    Func<Task, Task<bool>>? release = null) : IBetterRadioClient, IBridgeLifetime
{
    internal const int MaxFrameBytes = 262144;
    private readonly SemaphoreSlim _turn = new(1);
    private readonly CancellationTokenSource _closing = new();
    private readonly object _gate = new();
    private Task _pendingRead = Task.CompletedTask;
    private Task<bool>? _released;
    private readonly byte[] _buffer = new byte[4096];
    private int _start, _end;
    private Capabilities? _session;
    public Capabilities? Session => _closing.IsCancellationRequested ? null : _session;

    public async Task<Reply> SendAsync(string method, object parameters, CancellationToken cancellation = default)
    {
        string id = Guid.NewGuid().ToString("D");
        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_closing.IsCancellationRequested || (Session is null) != (method == "hello"))
                return Reply.Failure("NOT_READY", id);
            if (mode is not ("offline" or "attached") && method is not ("hello" or "get_status") ||
                mode != "attached" && method == "play_playlist") return Reply.Failure("METHOD_NOT_SUPPORTED", id);
            if (Session is { } session && (!session.Has(method) || !Supported.Contains(method)))
                return Reply.Failure("METHOD_NOT_SUPPORTED", id);
            if (method == "login_qr" && Session?.CanLogin(JsonSerializer.SerializeToElement(parameters).Text("intent")) != true)
                return Reply.Failure("METHOD_NOT_SUPPORTED", id);

            byte[] frame = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, id, method, @params = parameters }, Radio.Json);
            if (frame.Length >= MaxFrameBytes) return Reply.Failure("INVALID_PARAMS", id);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(method switch
            {
                "login_qr" => 20,
                "hello" or "get_status" or "get_hotkey" or "get_default_playlist" or "cancel_login" => 2,
                _ => 15
            }));
            await output.WriteAsync(frame, deadline.Token).AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
            await output.WriteAsync("\n"u8.ToArray(), deadline.Token).AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
            await output.FlushAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            using JsonDocument doc = await ReadFrameAsync(deadline.Token).ConfigureAwait(false);
            JsonElement root = doc.RootElement;
            Validate(root);
            if (root.GetProperty("v").GetInt32() != 1 || root.Text("id") != id)
                throw new InvalidDataException();
            bool ok = root.GetProperty("ok").GetBoolean();
            if (ok == root.TryGetProperty("error", out var error) ||
                ok != root.TryGetProperty("result", out var data) || (ok ? data : error).ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            if (!ok)
            {
                string code = error.Text("code");
                if (method == "hello" || code is "UNSUPPORTED_VERSION" or "UNAUTHORIZED") Dispose();
                return Reply.Failure(Radio.ValidId(code) ? code : "INTERNAL_ERROR", id,
                    error.TryGetProperty("retryAfterMs", out var retry) && retry.ValueKind == JsonValueKind.Number
                        ? retry.GetInt32() : null);
            }

            if (method == "hello")
            {
                if (data.GetProperty("protocolVersion").GetInt32() != 1 || data.Text("contract") != "0.2" ||
                    release != null && data.Text("serviceVersion") != BridgeProcess.ServiceVersion)
                {
                    Dispose();
                    return Reply.Failure("UNSUPPORTED_VERSION", id);
                }
                var hello = data.Deserialize<Capabilities>(Radio.Json);
                if (hello?.Methods is not { Length: > 0 and <= 80 } || hello.LoginIntents is null ||
                    !Radio.ValidId(hello.InstanceId) || !hello.Has("hello") || data.Text("serviceVersion").Length == 0)
                    throw new InvalidDataException();
                _session = hello;
            }
            return new(id, data.Clone());
        }
        catch (OperationCanceledException)
        {
            Dispose();
            cancellation.ThrowIfCancellationRequested();
            return Reply.Failure("TIMEOUT", id);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            Dispose();
            return Reply.Failure("DISCONNECTED", id);
        }
        finally
        {
            _turn.Release();
        }
    }

    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "hello", "get_status", "get_account", "login_qr", "poll_login", "cancel_login", "logout",
        "list_accounts", "switch_account", "remove_account", "get_vip", "get_playlists", "play_playlist",
        "get_default_playlist", "set_default_playlist", "get_hotkey", "set_hotkey"
    };

    internal async Task<JsonDocument> ReadFrameAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                // An anonymous Windows pipe may finish its synchronous read only after EOF.
                // Stop waiting on cancellation, then join that read before draining the pipe.
                var read = input.ReadAsync(_buffer, ct).AsTask();
                _pendingRead = read;
                _end = await read.WaitAsync(ct).ConfigureAwait(false);
                if (_end == 0) throw new EndOfStreamException();
            }
            int nl = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            int count = (nl < 0 ? _end : nl) - _start;
            if (line.Length + count >= MaxFrameBytes) throw new InvalidDataException();
            line.Write(_buffer, _start, count);
            _start += count;
            if (nl < 0) continue;
            _start++;
            return JsonDocument.Parse(line.ToArray());
        }
    }

    // GetString also validates UTF-8 in unknown response fields, which JSON parsing can defer.
    private static void Validate(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!keys.Add(property.Name)) throw new InvalidDataException();
                    Validate(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var value in element.EnumerateArray()) Validate(value);
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
    }

    public void Dispose() => _ = ReleaseAsync();

    public Task<bool> ReleaseAsync()
    {
        lock (_gate)
        {
            if (_released != null) return _released;
            _released = release == null ? Task.FromResult(true) : Task.Run(CloseBridgeAsync);
            _closing.Cancel();
            if (release == null)
            {
                try { output.Dispose(); }
                finally { input.Dispose(); }
            }
            return _released;
        }
    }

    private async Task<bool> CloseBridgeAsync()
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try { return await release!(_pendingRead).ConfigureAwait(false); }
        finally { _turn.Release(); }
    }
}
