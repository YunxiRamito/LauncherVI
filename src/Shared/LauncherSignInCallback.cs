using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed class LauncherAuthorizationDeniedException : Exception { }
internal sealed class LauncherAuthorizationFailedException : Exception { }

/// <summary>One browser authorization attempt. The desktop alone exchanges the code and activates its own window.</summary>
internal sealed record LauncherSignInCallback(string Language, string Received, string Denied, string Failed)
{
    internal const string CallbackPath = "/launcher/callback";
    private const int MaxRequestBytes = 8192;
    internal static readonly Regex AuthorizationValue = new(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);

    internal async Task<string> WaitForBrowserAsync(TcpListener listener, string authority, string state,
        CancellationToken cancellation)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            using NetworkStream stream = client.GetStream();

            (bool Valid, string? Code, bool Denied) callback;
            try
            {
                var headers = await ReadHeadersAsync(stream, attempt.Token).ConfigureAwait(false);
                callback = ParseCallback(headers, authority, state);
            }
            catch (IOException) { continue; }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { continue; }

            try
            {
                await stream.WriteAsync(Response(callback.Valid, callback.Code is not null, callback.Denied), attempt.Token)
                    .ConfigureAwait(false);
            }
            catch (IOException) { /* The browser may close the tab after delivering the callback. */ }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }

            if (!callback.Valid)
                continue;
            if (callback.Denied)
                throw new LauncherAuthorizationDeniedException();
            if (callback.Code is not null)
                return callback.Code;
            throw new LauncherAuthorizationFailedException();
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellation)
    {
        byte[] buffer = new byte[MaxRequestBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(total), cancellation).ConfigureAwait(false);
            if (count == 0)
                break;
            int end = buffer.AsSpan(0, total += count).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return "";
    }

    private static (bool Valid, string? Code, bool Denied) ParseCallback(string headers, string authority, string state)
    {
        var lines = headers.Split("\r\n", StringSplitOptions.None);
        const string requestStart = "GET " + CallbackPath + "?";
        const string requestEnd = " HTTP/1.1";
        if (!lines[0].StartsWith(requestStart, StringComparison.Ordinal) ||
            !lines[0].EndsWith(requestEnd, StringComparison.Ordinal))
            return default;

        var host = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (host.Length != 1 || !host[0][5..].Trim().Equals(authority, StringComparison.Ordinal))
            return default;

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in lines[0][requestStart.Length..^requestEnd.Length].Split('&'))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || !parameters.TryAdd(pair[..separator], pair[(separator + 1)..]))
                return default;
        }
        if (parameters.Count != 2 || !parameters.TryGetValue("state", out string? receivedState) ||
            !AuthorizationValue.IsMatch(receivedState) || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(state), Encoding.ASCII.GetBytes(receivedState)))
            return default;

        if (parameters.TryGetValue("code", out string? code) && AuthorizationValue.IsMatch(code))
            return (true, code, false);
        if (parameters.TryGetValue("error", out string? error) && error is
            "access_denied" or "invalid_request" or "unauthorized_client" or "unsupported_response_type" or
            "invalid_scope" or "server_error" or "temporarily_unavailable")
            return (true, null, error == "access_denied");
        return default;
    }

    private byte[] Response(bool valid, bool approved, bool denied)
    {
        string status = valid ? "200 OK" : "400 Bad Request";
        string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        string message = approved ? Received : denied ? Denied : Failed;
        // replaceState only scrubs the current history entry. A second navigation would hit
        // the port after the listener has stopped. Some browsers disallow closing this tab.
        string close = approved ? "window.close();" : string.Empty;
        string body = $$$"""
            <!doctype html><html lang="{{{WebUtility.HtmlEncode(Language)}}}"><head>
            <meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Launcher VI</title><link rel="icon" href="data:,">
            <script nonce="{{{nonce}}}">try{history.replaceState(null,"",location.pathname)}catch{}{{{close}}}</script>
            <style nonce="{{{nonce}}}">
            :root{color-scheme:light dark;font:16px/1.6 system-ui,sans-serif}
            body{display:grid;place-items:center;min-height:100vh;margin:0}
            main{padding:1.5rem;text-align:center}
            @media(prefers-reduced-motion:no-preference){main{animation:reveal .18s cubic-bezier(.2,.8,.2,1) both}}
            @keyframes reveal{from{opacity:0;transform:translateY(4px)}}
            </style></head><body><main role="status">{{{WebUtility.HtmlEncode(message)}}}</main></body></html>
            """;
        string csp = $"default-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; " +
            $"img-src data:; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'";
        return Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
            $"Content-Security-Policy: {csp}\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n{body}");
    }
}
