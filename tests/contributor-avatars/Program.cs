using System.Net;
using LauncherVI.Engine;

const string url = "https://avatars.githubusercontent.com/u/123?v=4";
const int limit = 512 * 1024;
int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {++checks} {name}");
}

Check(ContributorAvatar.Pixels(48, 2.5) == 128, "48 DIP at 250%");
Check(ContributorAvatar.Pixels(48, 3) == 256, "48 DIP at 300%");
Check(ContributorAvatar.Pixels(32, 4) == 128 && ContributorAvatar.Pixels(32, 4.1) == 256, "32 DIP boundary");
Check(ContributorAvatar.SizedUri(new Uri(url + "&s=12&size=30"), 256).AbsoluteUri == url + "&s=256",
    "replace size parameters and retain avatar version");
var other = new Uri("https://avatars.githubusercontent.com.example.org/p?a=1");
Check(ContributorAvatar.SizedUri(other, 128) == other, "leave other origins unchanged");

var dir = Directory.CreateTempSubdirectory("contributor-avatars-");
try
{
    var handler = new AvatarHandler();
    using var client = new HttpClient(handler);
    Task<string> Read(string slug, int pixels, CancellationToken ct = default) =>
        ContributorAvatar.LoadAsync(client, url, dir.FullName, slug, pixels, TimeSpan.FromDays(1), ct);

    handler.Body = _ => new ByteArrayContent(new byte[limit]);
    var small = await Read("first", 128);
    Check(handler.Requests.Single() == url + "&s=128" && new FileInfo(small).Length == limit,
        "request thumbnail first and accept exact cap");
    Check(await Read("first", 128) == small && handler.Requests.Count == 1, "reuse fresh cache");
    var large = await Read("first", 256);
    Check(large != small && handler.Requests.Last() == url + "&s=256", "separate resolution caches");
    handler.Body = uri => new ByteArrayContent(new byte[uri.EndsWith("256") ? limit + 1 : 43]);
    var fallback = await Read("second", 256);
    Check(fallback.EndsWith(".128.png") && new FileInfo(fallback).Length == 43 &&
        !File.Exists(Path.Combine(dir.FullName, "second.256.png")), "oversized 256 falls back to 128");
    handler.Body = _ => new UnknownLengthContent(limit + 1);
    Check(await Read("chunked", 128) == "", "cap chunked bodies too");
    handler.Body = _ => new ByteArrayContent([]);
    Check(await Read("empty", 128) == "", "reject empty bodies");
    handler.Body = _ => new StringContent("<html>gateway error</html>");
    Check(await Read("gateway", 128) == "", "reject HTML");
    handler.Body = _ => throw new HttpRequestException("offline");
    File.SetLastWriteTimeUtc(small, DateTime.UtcNow.AddDays(-2));
    Check(await Read("first", 128) == small, "failed refresh retains stale avatar");
    var legacy = Path.Combine(dir.FullName, "old.png");
    File.WriteAllBytes(legacy, [1, 2, 3]);
    Check(await Read("old", 128) == legacy, "offline upgrade retains old cache");
    Check(await Read("missing", 128) == "", "a failed avatar can use initials");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await Read("cancel", 128, cancelled.Token); throw new InvalidOperationException("ignored cancellation"); }
    catch (OperationCanceledException) { Check(!dir.EnumerateFiles("*.tmp").Any(), "cancel leaves no partial files"); }
}
finally { dir.Delete(recursive: true); }

sealed class AvatarHandler : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];
    internal Func<string, HttpContent> Body { get; set; } = null!;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        string target = request.RequestUri!.AbsoluteUri;
        Requests.Add(target);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Body(target) });
    }
}

sealed class UnknownLengthContent(int count) : HttpContent
{
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(new byte[count], 0, count);
}
