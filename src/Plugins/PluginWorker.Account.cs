using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record Profile(int Version, string Name, string Avatar, string Badge);
    private sealed record AccountRequest(string Id, int Version, string Method, Uri Uri, byte[]? Body,
        string? ContentType, string? Accept);
    private sealed record AccountReply(HttpStatusCode Status, string? ContentType, string? ETag);
    private readonly Dictionary<string, Transfer> _transfers = [];
    private LauncherSessionState.Snapshot? _login;
    private int _version;

    private sealed class Transfer(HttpClient client, CancellationToken lifetime) : IDisposable
    {
        internal readonly HttpClient Client = client;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal HttpResponseMessage? Response;
        internal int Reading;

        public void Dispose()
        {
            if (!Stop.IsCancellationRequested) _ = Stop.CancelAsync();
            Response?.Dispose();
            Client.Dispose();
            Stop.Dispose();
        }
    }

    private void CloseAccount()
    {
        lock (_transfers)
        {
            _login = null;
            var stale = _transfers.Values.ToArray();
            _transfers.Clear();
            foreach (var item in stale) item.Dispose();
        }
    }

    private void CloseRequest(string id, Transfer? expected = null)
    {
        lock (_transfers)
        {
            if (expected != null && _transfers.GetValueOrDefault(id) != expected) return;
            if (_transfers.Remove(id, out var transfer)) transfer.Dispose();
        }
    }

    private void AccountChanged(object? sender, EventArgs args)
    {
        lock (_transfers)
            if (_login != null && !CurrentLogin()) CloseAccount();
        _queue.Writer.TryWrite(new("account"));
    }

    private bool CurrentLogin() => _login?.SameLogin(LauncherAccountClient.CurrentSession) == true
        && _facade.Account.SignedIn && !_token.IsCancellationRequested;

    private Profile AccountInfo()
    {
        lock (_transfers)
        {
            var account = _facade.Account;
            var current = LauncherAccountClient.CurrentSession;
            if (!CurrentLogin())
            {
                CloseAccount();
                if (!account.SignedIn) return new(0, "", "", "");
                _login = current;
                _version++;
            }
            var profile = new Profile(_version, account.DisplayName, account.AvatarUrl, account.BadgeId);
            return CurrentLogin() ? profile : new(0, "", "", "");
        }
    }

    private async Task<AccountReply> SendAccountAsync(AccountRequest call)
    {
        if (call.Uri.Scheme is not ("http" or "https") || call.Uri.UserInfo.Length != 0 ||
            call.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE") ||
            call.Body?.Length > Limit / 2 || call.Id.Length != 32) throw new InvalidDataException();
        Transfer transfer;
        lock (_transfers)
        {
            if (!CurrentLogin() || call.Version != _version || _transfers.Count >= 8 || _transfers.ContainsKey(call.Id))
                throw new InvalidOperationException();
            var client = ((PluginAccountService)_facade.Account).CreateClient(_login) ?? throw new InvalidOperationException();
            transfer = new(client, _token);
            _transfers.Add(call.Id, transfer);
            transfer.Stop.Token.Register(() => CloseRequest(call.Id, transfer));
        }
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(call.Method), call.Uri);
            if (call.Body != null)
            {
                message.Content = new ByteArrayContent(call.Body);
                if (call.ContentType != null) message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(call.ContentType);
            }
            if (call.Accept != null) message.Headers.Accept.ParseAdd(call.Accept);
            transfer.Stop.CancelAfter(TimeSpan.FromSeconds(60));
            var response = await transfer.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                transfer.Stop.Token).ConfigureAwait(false);
            lock (_transfers)
            {
                if (!CurrentLogin() || _transfers.GetValueOrDefault(call.Id) != transfer)
                {
                    response.Dispose();
                    throw new IOException();
                }
                transfer.Response = response;
                return new(response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.ETag?.ToString());
            }
        }
        catch { CloseRequest(call.Id, transfer); throw; }
    }

    private async Task<byte[]> ReadAccountAsync(string id)
    {
        Transfer transfer;
        lock (_transfers)
        {
            transfer = _transfers[id];
            if (!CurrentLogin() || transfer.Response == null || Interlocked.Exchange(ref transfer.Reading, 1) != 0)
                throw new IOException();
        }
        try
        {
            transfer.Stop.CancelAfter(TimeSpan.FromSeconds(150));
            var token = transfer.Stop.Token;
            var stream = await transfer.Response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] bytes = new byte[32768];
            int count = await stream.ReadAsync(bytes, token).ConfigureAwait(false);
            lock (_transfers)
            {
                if (!CurrentLogin() || _transfers.GetValueOrDefault(id) != transfer) throw new IOException();
                if (count == 0) CloseRequest(id, transfer);
                return bytes[..count];
            }
        }
        catch { CloseRequest(id, transfer); throw; }
        finally { Volatile.Write(ref transfer.Reading, 0); }
    }

    private sealed partial class WorkerHost : IPluginAccount
    {
        private Profile ProfileInfo =>
#if MODULE_FAULT_TESTS
            IsDanmaku && ProbeSignedIn ? new Profile(1, "Offline", "", "") :
#endif
            Sync<Profile>(new("account"));
        public bool SignedIn => ProfileInfo.Version != 0;
        public string DisplayName => ProfileInfo.Name;
        public string AvatarUrl => ProfileInfo.Avatar;
        public string BadgeId => ProfileInfo.Badge;
        private event EventHandler? AccountUpdated;
        event EventHandler? IPluginAccount.Changed
        {
            add => AccountUpdated += value;
            remove => AccountUpdated -= value;
        }

        public HttpClient? CreateAuthorizedClient()
        {
#if MODULE_FAULT_TESTS
            if (IsDanmaku) return ProbeSignedIn ? new HttpClient(new OfflineDanmaku()) : null;
#endif
            int version = ProfileInfo.Version;
            return version == 0 ? null : new HttpClient(new AccountHandler(this, version)) { Timeout = Timeout.InfiniteTimeSpan };
        }

        private async Task ReleaseAsync(string id)
        {
            try { await Send<object?>(new("account.close", id)); }
            catch (Exception) { /* The host also releases outstanding requests on disconnect. */ }
        }

        private sealed class AccountHandler(WorkerHost host, int version) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
            {
                byte[]? body = null;
                if (message.Content != null)
                {
                    await message.Content.LoadIntoBufferAsync(Limit / 2).WaitAsync(token);
                    body = await message.Content.ReadAsByteArrayAsync(token);
                }
                string id = Guid.NewGuid().ToString("N");
                var call = new AccountRequest(id, version, message.Method.Method, message.RequestUri!, body,
                    message.Content?.Headers.ContentType?.ToString(), message.Headers.Accept.FirstOrDefault()?.ToString());
                try
                {
                    var reply = await host.Send<AccountReply>(new("account.send", HttpRequest: call)).WaitAsync(token);
                    var result = new HttpResponseMessage(reply.Status)
                    {
                        RequestMessage = message, Content = new StreamContent(new AccountStream(host, id))
                    };
                    if (reply.ContentType != null) result.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(reply.ContentType);
                    if (reply.ETag != null) result.Headers.ETag = EntityTagHeaderValue.Parse(reply.ETag);
                    return result;
                }
                catch (Exception error)
                {
                    _ = host.ReleaseAsync(id);
                    token.ThrowIfCancellationRequested();
                    throw new HttpRequestException("Account request failed", error);
                }
            }
        }

        private sealed class AccountStream(WorkerHost host, string id) : Stream
        {
            private ReadOnlyMemory<byte> _pending;
            private int _closed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
                ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                if (buffer.IsEmpty || _closed != 0) return 0;
                if (_pending.IsEmpty)
                {
                    try { _pending = await host.Send<byte[]>(new("account.read", id)).WaitAsync(token).ConfigureAwait(false); }
                    catch { Dispose(); throw; }
                    if (_pending.IsEmpty) { Interlocked.Exchange(ref _closed, 1); return 0; }
                }
                int n = Math.Min(buffer.Length, _pending.Length);
                _pending[..n].CopyTo(buffer);
                _pending = _pending[n..];
                return n;
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) _ = host.ReleaseAsync(id);
                base.Dispose(disposing);
            }
        }
    }
}
