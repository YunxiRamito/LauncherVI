using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LauncherVI;

internal static class CatalogTransferChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var settings = new LauncherConnectionSettings(ProxyMode: LauncherProxyMode.Disabled);
        var client = LauncherConnectionHttp.GetWorkshopCatalogClient(settings);
        check(ReferenceEquals(client, LauncherConnectionHttp.GetWorkshopCatalogClient(settings)) &&
            !ReferenceEquals(client, LauncherConnectionHttp.GetSharedClient(settings, LauncherNetworkScope.PublicWebsite)),
            "catalog client is pooled independently of other website traffic");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/launcher/extensions");
        var read = client.GetStringAsync(uri, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var lines = new StreamReader(stream, Encoding.ASCII);
        bool compressed = false;
        while (await lines.ReadLineAsync(token) is { Length: > 0 } line)
            if (line.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase))
                compressed = line.Contains("gzip") && line.Contains("br");
        using var bytes = new MemoryStream();
        using (var gzip = new GZipStream(bytes, CompressionMode.Compress, leaveOpen: true))
            gzip.Write("fixture"u8);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nContent-Encoding: gzip\r\nConnection: close\r\n\r\n"), token);
        await stream.WriteAsync(bytes.ToArray(), token);
        check(compressed && await read == "fixture", "workshop negotiates compression and decodes a gzip response");

        var fixture = new ValidatorFixture();
        using var pooled = new CatalogHttpClient(OnlineOperation.Guard(fixture));
        async Task Read()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://vi.ramirinko.cc/api/launcher/extensions");
            await CatalogHttpClient.ReadAsync(pooled, request, s => s, true, token);
        }
        await Read();
        LauncherOnlineStatus.SetManualOffline(true);
        try
        {
            try { await Read(); check(false, "offline request must be blocked"); }
            catch (HttpRequestException) { check(fixture.Validators.Count == 1, "offline request never reaches transport"); }
        }
        finally { LauncherOnlineStatus.SetManualOffline(false); }
        await Read();
        await Read();
        check(fixture.Validators.SequenceEqual([null, null, "\"test\""]), "reconnect drops the previous session's validator");
    }

    private sealed class ValidatorFixture : HttpMessageHandler
    {
        internal List<string?> Validators { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Validators.Add(request.Headers.IfNoneMatch.FirstOrDefault()?.Tag);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture") };
            response.Headers.ETag = new("\"test\"");
            return Task.FromResult(response);
        }
    }
}
