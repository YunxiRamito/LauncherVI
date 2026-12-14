using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI;

internal static class SignInCallbackChecks
{
    private static readonly string State = new('s', 43);
    private static readonly string Code = new('c', 43);

    internal static async Task RunAsync()
    {
        using var strings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "launcher-strings.json")));
        foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            string Text(string key) => strings.RootElement.GetProperty(language).GetProperty(key).GetString()!;
            var page = new LauncherSignInCallback(language, Text("accountReturn"), Text("accountDenied"), Text("accountUnavailable"));
            await CheckAsync(page, null);
            await CheckAsync(page, "access_denied");
            await CheckAsync(page, "server_error");
        }
    }

    private static async Task CheckAsync(LauncherSignInCallback page, string? error)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string authority = $"127.0.0.1:{port}";
        var waiting = page.WaitForBrowserAsync(listener, authority, State, timeout.Token);

        async Task RequestAsync(string host, string query, bool valid, string message)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /launcher/callback?{query} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"), timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string response = await reader.ReadToEndAsync(timeout.Token);
            bool approved = valid && error is null;
            string nonce = Regex.Match(response, "script-src 'nonce-([^']+)'").Groups[1].Value;
            if (!response.StartsWith(valid ? "HTTP/1.1 200 " : "HTTP/1.1 400 ") ||
                !response.Contains($"lang=\"{page.Language}\"") || !WebUtility.HtmlDecode(response).Contains(message) ||
                !response.Contains("Cache-Control: no-store") || !response.Contains("Referrer-Policy: no-referrer") ||
                nonce.Length == 0 || !response.Contains($"<script nonce=\"{nonce}\">") ||
                !response.Contains("history.replaceState(null,\"\",location.pathname)") ||
                response.Contains("window.close();") != approved || response.Contains("location.replace") ||
                response.Contains("ramirinkovi:") || response.Contains("<a ") || response.Contains(State) || response.Contains(Code))
                throw new InvalidOperationException($"Unexpected login response for {page.Language}, valid={valid}, approved={approved}");
        }

        if (error is null)
        {
            await RequestAsync("localhost", $"state={State}&code={Code}", false, page.Failed);
            await RequestAsync(authority, $"state={Code}&code={Code}", false, page.Failed);
            await RequestAsync(authority, $"state={State}&code={Code}&code={Code}", false, page.Failed);
            await RequestAsync(authority, $"state={State}&code={Code}", true, page.Received);
            if (await waiting != Code)
                throw new InvalidOperationException("Valid authorization code was not delivered");
            return;
        }

        await RequestAsync(authority, $"state={State}&error={error}", true, error == "access_denied" ? page.Denied : page.Failed);
        try { await waiting; }
        catch (LauncherAuthorizationDeniedException) when (error == "access_denied") { return; }
        catch (LauncherAuthorizationFailedException) when (error == "server_error") { return; }
        throw new InvalidOperationException("Authorization error should not complete sign-in");
    }
}
