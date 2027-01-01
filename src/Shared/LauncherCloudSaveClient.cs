using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

internal sealed record CloudSaveItem(string Id, DateTimeOffset CreatedAt, long Bytes, string Sha256, string SlotId,
    string? Format = null);

// Capture before asking for consent. Keep the list, confirmation and transfer on the
// same login and route, including when signing back in with the same account.
internal sealed class LauncherCloudSaveClient
{
    private const string Path = "/api/launcher/cloud-saves";
    private const int MaxPackage = 32 * 1024 * 1024;
    private const int MaxMetadata = 32 * 1024;
    private readonly PreferenceSession _session;
    private readonly Func<Snapshot, CancellationToken, Task<bool>> _renew;
    private readonly string? _format;

    private LauncherCloudSaveClient(PreferenceSession session, Func<Snapshot, CancellationToken, Task<bool>> renew,
        string? format = null)
    {
        _session = session;
        _renew = renew;
        _format = format;
    }

    // Pin the archive namespace for the entire operation, including token renewal and retries.
    internal LauncherCloudSaveClient ForRepository(string? repo)
    {
        string? format = string.Equals(repo, "recklessfish/cnf-v2", StringComparison.OrdinalIgnoreCase) ? "cnf-v1" : null;
        return format == _format ? this : new(_session, _renew, format);
    }

    internal static LauncherCloudSaveClient? Capture(PreferenceAccess access, Func<Snapshot, CancellationToken, Task<bool>> renew)
    {
        var login = access.Session();
        var scope = access.Capture(login, access.Routing());
        var session = new PreferenceSession(login, scope, access);
        return login.Uid > 0 && session.Current ? new(session, renew) : null;
    }

    internal long Uid => _session.Account.Uid;
    internal bool Online => _session.Access.Status().Mode != OnlineMode.Offline;
    internal bool IsCurrent => _session.Current;

    internal async Task<IReadOnlyList<CloudSaveItem>> ListAsync(CancellationToken cancellation)
    {
        byte[] response = await SendAsync(HttpMethod.Get, Path, MaxMetadata, cancellation).ConfigureAwait(false);
        var items = Metadata(response).Items;
        if (items is not { Length: <= 20 }) throw new InvalidDataException();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            Validate(item);
            if (!ids.Add(item.Id)) throw new InvalidDataException();
        }
        Check(cancellation);
        return items;
    }

    internal async Task<CloudSaveItem> UploadAsync(string slotId, byte[] bytes, CancellationToken cancellation,
        Action<long, long>? report = null)
    {
        Check(cancellation);
        if (!ValidSlot(slotId) || bytes.Length == 0) throw new InvalidDataException();
        if (bytes.Length > MaxPackage) throw new HttpRequestException(null, null, HttpStatusCode.RequestEntityTooLarge);
        byte[] response = await SendAsync(HttpMethod.Post, Path, MaxMetadata, cancellation, slotId, bytes, report).ConfigureAwait(false);
        var item = Metadata(response).Item ?? throw new InvalidDataException();
        Validate(item);
        if (item.SlotId != slotId || !Matches(item, bytes)) throw new InvalidDataException();
        Check(cancellation);
        return item;
    }

    internal async Task<byte[]> DownloadAsync(CloudSaveItem item, CancellationToken cancellation)
    {
        Validate(item);
        byte[] bytes = await SendAsync(HttpMethod.Get, $"{Path}/{item.Id}", (int)item.Bytes, cancellation).ConfigureAwait(false);
        if (!Matches(item, bytes)) throw new InvalidDataException();
        Check(cancellation);
        return bytes;
    }

    internal async Task DeleteAsync(CloudSaveItem item, CancellationToken cancellation)
    {
        Validate(item);
        byte[] response = await SendAsync(HttpMethod.Delete, $"{Path}/{item.Id}", MaxMetadata, cancellation).ConfigureAwait(false);
        Metadata(response);
        Check(cancellation);
    }

    private sealed record Reply(bool Ok, CloudSaveItem[]? Items, CloudSaveItem? Item, string? Format);

    private Reply Metadata(byte[] response)
    {
        try
        {
            // Even an empty list must identify its format. An old gateway may have stripped the header.
            return JsonSerializer.Deserialize<Reply>(response, LauncherData.Json) is { Ok: true } reply && reply.Format == _format
                ? reply : throw new InvalidDataException();
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid cloud save metadata.", error); }
    }

    private static bool ValidSlot(string? id) => id is { Length: 25 } &&
        Regex.IsMatch(id, @"\ASARC00(?:0[0-9]|1[0-5])~[0-9a-f]{16}\z");

    private void Validate(CloudSaveItem item)
    {
        if (item is not { Bytes: > 0 and <= MaxPackage, Id.Length: 32, Sha256.Length: 64 } ||
            item.Format != _format || item.CreatedAt == default || !ValidSlot(item.SlotId) || !item.Id.All(char.IsAsciiHexDigitLower) ||
            !item.Sha256.All(char.IsAsciiHexDigitLower)) throw new InvalidDataException();
    }

    private static bool Matches(CloudSaveItem item, byte[] bytes) => item.Bytes == bytes.Length &&
        item.Sha256.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase);

    private void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrent) throw new LauncherAuthorizationUnavailableException();
    }

    private async Task<byte[]> SendAsync(HttpMethod method, string path, int maxBytes, CancellationToken cancellation,
        string? slotId = null, byte[]? upload = null, Action<long, long>? report = null)
    {
        Check(cancellation);
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _session.Scope.Network);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await TransferAsync(method, path, maxBytes, timeout.Token, slotId, upload, report).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && IsCurrent)
        {
            // A timeout can follow a successful server commit. Let the UI request a list refresh.
            throw new HttpRequestException("Cloud save request timed out.", error);
        }
    }

    // Downloads have no JSON envelope. Verify the namespace before reading any response body.
    private void ValidateFormat(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("X-Save-Format", out var values)
            ? _format is null || !values.SequenceEqual([_format], StringComparer.Ordinal)
            : _format is not null)
            throw new InvalidDataException("Unexpected cloud save format.");
    }

    private async Task<byte[]> TransferAsync(HttpMethod method, string path, int maxBytes, CancellationToken token,
        string? slotId, byte[]? upload, Action<long, long>? report)
    {
        var origins = LauncherAccountClient.ResolveAuthOrigins();
        bool retried = false;
        // A lost write response may already have committed. Never replay it on another gateway.
        var result = await _session.SendAsync(method == HttpMethod.Get ? origins : origins.Take(1), async origin =>
        {
            while (true)
            {
                Check(token);
                var login = _session.Access.Session();
                string credential = LauncherAccountClient.AccessTokenFor(_session.Account)
                    ?? throw new LauncherAuthorizationUnavailableException();
                using var request = new HttpRequestMessage(method, new Uri(origin, path));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                if (_format is not null) request.Headers.Add("X-Save-Format", _format);
                if (upload is not null)
                {
                    request.Headers.Add("X-Save-Slot", slotId);
                    report?.Invoke(0, upload.Length);
                    request.Content = report is null ? new ByteArrayContent(upload) : new UploadContent(upload, report);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                }
                try { return await LauncherData.RequestCheckedAsync(request, maxBytes, token, ValidateFormat).ConfigureAwait(false); }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Check(token);
                    if (retried || !await _renew(login, token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        throw new LauncherAuthorizationUnavailableException();
                    }
                    retried = true;
                }
            }
        }, token).ConfigureAwait(false);
        return result.Value;
    }

    // Count bytes accepted by the HTTP stream. Only the verified server receipt completes the backup.
    private sealed class UploadContent(byte[] bytes, Action<long, long> report) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            int sent = 0;
            while (sent < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(64 * 1024, bytes.Length - sent);
                await stream.WriteAsync(bytes.AsMemory(sent, count), token).ConfigureAwait(false);
                sent += count;
                report(sent, bytes.Length);
            }
        }
    }
}
