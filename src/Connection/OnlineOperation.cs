using System.Net;
using System.Net.Http;

namespace LauncherVI;

internal enum OnlineFeature
{
    Account, Presence, Danmaku, Ai, Repository, Dependencies, Workshop, Updates, Profiles, Themes, Website, Downloads
}

// One logical call may try several mirrors. Keep the result local to that async call
// and publish it only after its fallback loop has finished. Standalone engine consumers
// have no launcher session and use the same transport without the desktop hooks.
internal sealed partial class OnlineOperation : IDisposable
{
    static partial void CaptureSession(ref CancellationToken token);
    static partial void Publish(OnlineFeature feature, bool success, CancellationToken token);
    private static readonly AsyncLocal<OnlineOperation?> Active = new();
    private readonly OnlineOperation? _parent = Active.Value;
    private readonly OnlineFeature _feature;
    private readonly CancellationToken _caller;
    private readonly CancellationToken _session = SessionToken;
    private int _result;
    private bool _disposed;

    internal static CancellationToken SessionToken
    {
        get
        {
            CancellationToken token = default;
            CaptureSession(ref token);
            return token;
        }
    }

    internal OnlineOperation(OnlineFeature feature, CancellationToken caller)
    {
        _feature = feature;
        _caller = caller;
        Active.Value = this;
    }

    internal void Complete(bool success) => Volatile.Write(ref _result, success ? 1 : -1);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Active.Value = _parent;
        int result = Volatile.Read(ref _result);
        if (result != 0 && !_caller.IsCancellationRequested && !_session.IsCancellationRequested)
            Publish(_feature, result > 0, _session);
    }

    internal static HttpMessageHandler Guard(HttpMessageHandler inner) => new SessionHandler(inner);

    private sealed class SessionHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var operation = Active.Value is { _disposed: false } active ? active : null;
            var session = operation?._session ?? SessionToken;
            if (session.IsCancellationRequested)
                throw new HttpRequestException("Launcher VI is in offline mode.");

            void Observe(bool? success)
            {
                if (session.IsCancellationRequested) return;
                if (operation is not null)
                    Volatile.Write(ref operation._result, success is null ? 0 : success.Value ? 1 : -1);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, cancellationToken);
            try
            {
                var response = await base.SendAsync(request, linked.Token).ConfigureAwait(false);
                // 401/403, quota limits, bad user input and other business responses
                // are not an outage. 304 is a successful conditional refresh.
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified)
                    // Self-update reports success only after signature or package validation.
                    Observe(operation?._feature != OnlineFeature.Updates);
                else if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
                    Observe(false);
                else Observe(null);
                if (session.CanBeCanceled && request.Method != HttpMethod.Head && response.Content.Headers.ContentLength != 0)
                    response.Content = new SessionContent(response.Content, session, operation);
                return response;
            }
            catch (OperationCanceledException error) when (session.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("Launcher VI is in offline mode.", error);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
            {
                Observe(false);
                throw;
            }
        }
    }

    // ResponseHeadersRead ends SendAsync before the body has arrived. Keep large
    // downloads and live event streams cancellable until their owner releases them.
    private sealed class SessionContent : HttpContent
    {
        private readonly HttpContent _body;
        private readonly CancellationToken _session;
        private readonly OnlineOperation? _operation;

        internal SessionContent(HttpContent body, CancellationToken session, OnlineOperation? operation)
        {
            _body = body;
            _session = session;
            _operation = operation;
            foreach (var header in body.Headers.NonValidated)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_session, token);
            try { await _body.CopyToAsync(stream, context, linked.Token).ConfigureAwait(false); }
            catch (Exception error) when (_session.IsCancellationRequested)
            {
                throw new HttpRequestException("Launcher VI is in offline mode.", error);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                _operation?.Complete(false);
                throw;
            }
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token)
        {
            if (_session.IsCancellationRequested) throw new HttpRequestException("Launcher VI is in offline mode.");
            var body = await _body.ReadAsStreamAsync(token).ConfigureAwait(false);
            return new SessionStream(body, _session, _operation);
        }
        protected override bool TryComputeLength(out long length)
        {
            length = _body.Headers.ContentLength ?? -1;
            return length >= 0;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _body.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SessionStream(Stream body, CancellationToken session, OnlineOperation? operation) : Stream
    {
        private readonly CancellationTokenRegistration _close =
            session.UnsafeRegister(static state => ((Stream)state!).Dispose(), body);
        public override bool CanRead => body.CanRead;
        public override bool CanSeek => body.CanSeek;
        public override bool CanWrite => false;
        public override long Length => body.Length;
        public override long Position { get => body.Position; set => body.Position = value; }
        public override void Flush() => body.Flush();
        public override long Seek(long offset, SeekOrigin origin) => body.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return body.Read(buffer, offset, count); }
            catch (Exception error) when (session.IsCancellationRequested)
            { throw new IOException("Launcher VI is in offline mode.", error); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            try
            {
                int read = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                if (session.IsCancellationRequested) throw new IOException("Launcher VI is in offline mode.");
                return read;
            }
            catch (Exception error) when (session.IsCancellationRequested)
            { throw new IOException("Launcher VI is in offline mode.", error); }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                operation?.Complete(false);
                throw;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _close.Dispose(); body.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
