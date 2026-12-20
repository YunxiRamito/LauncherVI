using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace LauncherVI;

// The catalogue authorizes a specific immutable URL and digest. No launcher
// account, origin credentials or CC headers are part of the upstream request.
internal static partial class HostedDownloads
{
    private const string GitHub = "github.com";

    internal static bool Digest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static bool Domain(string host, string suffix) =>
        host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);

    internal static bool ValidUrl(string? raw, string hosting, out Uri? uri)
    {
        uri = null;
        if (raw is not { Length: > 8 and <= 512 } || !raw.StartsWith("https://", StringComparison.Ordinal) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var candidate) || candidate.HostNameType != UriHostNameType.Dns)
            return false;
        int slash = raw.IndexOf('/', 8);
        if (slash < 0) return false;
        string host = raw[8..slash];
        string tld = host[(host.LastIndexOf('.') + 1)..];
        if (host != candidate.Host || host.Length > 253 ||
            !host.Contains('.') || host.Split('.').Any(label => label.Length is 0 or > 63 ||
                label[0] == '-' || label[^1] == '-' || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) ||
            tld.Length < 2 || !tld.All(char.IsAsciiLetter) ||
            tld is "localhost" or "local" or "internal" or "invalid" or "example" or "test" or "onion" or "arpa" or "home" or "lan" ||
            Domain(host, "ramirinko.top")) return false;
        var parts = raw[(slash + 1)..].Split('/');
        if (parts.Any(p => !SafeSegment(p))) return false;
        if (hosting == "github")
        {
            if (host != GitHub || parts is not [_, _, "releases", "download", _, _] ||
                parts.Take(2).Any(p => p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))))
                return false;
        }
        else if (hosting != "author" || Domain(host, GitHub) || Domain(host, "githubusercontent.com"))
            return false;
        uri = candidate;
        return true;
    }

    private static bool SafeSegment(string segment)
    {
        if (segment is "" or "." or "..") return false;
        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '~' or '+' or '@' or '-') continue;
            if (c != '%' || i + 2 >= segment.Length || !Uri.IsHexDigit(segment[i + 1]) ||
                !Uri.IsHexDigit(segment[i + 2])) return false;
            int value = Uri.FromHex(segment[i + 1]) * 16 + Uri.FromHex(segment[i + 2]);
            if (value < 128 && value != 32) return false;
            i += 2;
        }
        // Unescape leaves invalid UTF-8 escapes intact.
        string decoded = Uri.UnescapeDataString(segment);
        return !decoded.Contains('%') && !decoded.Any(char.IsControl);
    }

    internal static bool Release(Uri uri, string? digest) =>
        Digest(digest) && ValidUrl(uri.OriginalString, "github", out _);

    internal static bool PublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return false;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] is not (0 or 10 or 127 or >= 224) &&
                !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
                !(b[0] == 169 && b[1] == 254) &&
                !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || (b[1], b[2]) is (0, 0 or 2) or (31, 196) or
                    (52, 193) or (88, 99) or (175, 48))) &&
                !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        // Global unicast only. Exclude protocol assignments, documentation,
        // 6to4 and scoped addresses, even on machines with transition adapters.
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId == 0 &&
            (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && (b[1] == 2 ||
                b[1] == 1 && (b[2] <= 1 || b[2] == 0x0d && b[3] == 0xb8))) &&
            !(b[0] == 0x3f && b[1] == 0xff && b[2] < 16) &&
            !(b[0] == 0x26 && b[1] == 0x20 && b[2] == 0 && b[3] == 0x4f && b[4] == 0x80 && b[5] == 0);
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(endpoint.Host + ".", token).ConfigureAwait(false);
        if (endpoint.Port != 443 || addresses.Length == 0 || !addresses.All(PublicAddress))
            throw new HttpRequestException("Author host must resolve only to public addresses.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Pass addresses, never a hostname, to the socket. TLS still authenticates
            // the original host. A fresh connection repeats the full check.
            await socket.ConnectAsync(addresses, endpoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    static partial void ConfigureClient(bool github, ref HttpClient? client);

    internal static HttpClient CreateClient(bool github)
    {
        HttpClient? client = null;
        ConfigureClient(github, ref client);
        return client ?? new HttpClient(CreateHandler(github)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static SocketsHttpHandler CreateHandler(bool github) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ConnectCallback = github ? null : ConnectPublicAsync,
    };

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri uri, bool github,
        long offset, CancellationToken cancellation)
    {
        if (!ValidUrl(uri.OriginalString, github ? "github" : "author", out _))
            throw new InvalidDataException("Invalid external package URL.");
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (offset > 0) request.Headers.Range = new(offset, null);
            request.Headers.UserAgent.ParseAdd("LauncherVI");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400)
            {
                if (response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                    return response;
                response.Dispose();
                throw new InvalidDataException("Unexpected external package encoding.");
            }
            using (response)
            {
                if (!github || hop != 0 || response.StatusCode is not (HttpStatusCode.MovedPermanently or
                    HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } next ||
                    next.Scheme != "https" || !next.IsDefaultPort || next.UserInfo.Length != 0 || next.Fragment.Length != 0 ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or
                        "github-releases.githubusercontent.com") ||
                    !next.OriginalString.StartsWith("https://" + next.Host + "/", StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("External package redirect blocked.");
                uri = next;
            }
        }
    }
}
