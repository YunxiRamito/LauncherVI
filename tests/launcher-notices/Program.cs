using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Updates;

int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
}

{
    string path = Path.GetTempFileName();
    try
    {
        File.WriteAllLines(path, Enumerable.Range(0, 129).Select(i => $"id{i}").Append("invalid id"));
        int errors = 0, writes = 0;
        using var gate = new ManualResetEventSlim(false);
        var history = new LauncherVI.Updates.NoticeHistory(path, (file, contents) =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                throw new IOException();
            }
            File.WriteAllText(file, contents);
        }, _ => Interlocked.Increment(ref errors));
        await history.LoadAsync(default);
        Check(history.Loaded && !history.Contains("id0") && history.Contains("id1") && !history.Contains("invalid id"), "bounded history");
        var first = history.AcknowledgeAsync("first", default);
        var second = history.AcknowledgeAsync("second", default);
        Check(history.Contains("first") && !history.Contains("id1") && !second.IsCompleted, "independent UI while writing");
        gate.Set();
        await Task.WhenAll(first, second);
        await history.AcknowledgeAsync("second", default);
        await history.AcknowledgeAsync("invalid id", default);
        Check(errors == 1 && writes == 2 && File.ReadAllLines(path) is { Length: 128 } lines &&
            lines[^2] == "first" && lines[^1] == "second", "later write retains acknowledgments");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await history.AcknowledgeAsync("late", stop.Token);
        Check(!history.Contains("late"), "close rejects new acknowledgments");
        File.WriteAllText(path, "id1\n" + new string('x', 16384));
        var large = new LauncherVI.Updates.NoticeHistory(path, File.WriteAllText, _ => { });
        await large.LoadAsync(default);
        Check(large.Loaded && !large.Contains("id1"), "oversize notice history ignored");
    }
    finally { File.Delete(path); }
}

JsonObject Source() => JsonNode.Parse("""
{
  "schemaVersion":1,
  "announcement":{
    "id":"notice_1","display":"home","title":"维护","text":"第一行\n第二行",
    "minVersion":"","maxVersion":"","startsAt":"","endsAt":"",
    "translations":{"en":{"title":"Maintenance","text":"Details"},"ja":{"title":"通知","text":"本文"},
    "zh-Hant":{"title":"維護","text":"內文"}}
  },
  "requiredUpdate":{
    "id":"patch-A.2","title":"安全更新","text":"更新说明","minVersion":"1.2","maxVersion":"1.9.9.5",
    "targetVersion":"1.10.0","startsAt":"2026-09-03T00:00:00Z","endsAt":"2026-09-04T14:05:06.001Z"
  }
}
""")!.AsObject();

LauncherNotices Parse(JsonNode obj) => LauncherNotices.Parse(JsonSerializer.SerializeToUtf8Bytes(obj));

void Reject(JsonObject obj, string reason)
{
    try { Parse(obj); }
    catch (InvalidDataException) { checks++; return; }
    throw new InvalidOperationException(reason);
}

var time = DateTimeOffset.Parse("2026-09-03T00:00:00Z");
var feed = Parse(Source());
var message = feed.Announcement!;
var update = feed.RequiredUpdate!;
Check(message.AppliesTo("0.0.0.0", time), "unrestricted notice");
Check(message.Kind == LauncherNoticeKind.Home && message.Id == "notice_1", "home banner and identity");
Check(message.Localize("zh-CN").Text == "第一行\n第二行", "plain multiline fallback");
Check(message.Localize("zh-Hant").Title == "維護", "traditional Chinese");
Check(message.Localize("en").Title == "Maintenance", "English");
Check(message.Localize("ja").Title == "通知", "Japanese");
Check(message.Localize("fr") == message.Default, "unknown language uses source");
Check(!message.AcceptsRelease("9.0"), "an announcement is never an update");
Check(update.Kind == LauncherNoticeKind.RequiredUpdate && update.AppliesTo("1.2.0.0", time), "minimum and start inclusive");
Check(update.AppliesTo("1.9.9.5", time), "maximum inclusive");
Check(!update.AppliesTo("1.9.9.6", time) && !update.AppliesTo("1.1.99", time), "outside range");
Check(!update.AppliesTo("1.2", time.AddTicks(-1)), "not started");
Check(update.AppliesTo("1.2.0", update.End!.Value.AddTicks(-1)), "before end");
Check(!update.AppliesTo("1.2", update.End!.Value), "end exclusive");
Check(!update.AppliesTo("broken", time), "unknown launcher version");
Check(update.AcceptsRelease("1.10") && update.AcceptsRelease("2.0.0.0"), "fixed version or later");
Check(!update.AcceptsRelease("1.9.999.0") && !update.AcceptsRelease("1.10.1-alpha.1"), "older or prerelease ignored");
Check(feed.RequiresUpdate("1.2", "1.10", false, time), "verified available fix gates affected builds");
Check(!feed.RequiresUpdate("1.2", null, false, time), "no block from notice or staged cache alone");
Check(!feed.RequiresUpdate("1.2", "1.9.9", false, time), "no block from release below fixed version");
Check(!feed.RequiresUpdate("1.2", "2.0", true, time), "rollback safety has priority");
Check(!feed.RequiresUpdate("1.10", "2.0", false, time), "updated launcher outside range");
Check(!feed.RequiresUpdate("1.2", "2.0", false, update.End.Value), "expiry releases a live gate");
Check(LauncherNotice.TryVersion("65535.65535.65535.65535", out _), "maximum component");
foreach (string invalid in new[] { "1", "01.2", "1.65536", "1.2.3.4.5", "v1.2", "1.2\n", "1.-1", "1..2", "１.2", "1.2.*", " 2.0" })
    Check(!LauncherNotice.TryVersion(invalid, out _), $"invalid {invalid}");

foreach (var (key, value) in new[] {
    ("minVersion", ""), ("maxVersion", ""), ("minVersion", "1.9.9.6"), ("maxVersion", "1.9.9.65536"),
    ("targetVersion", "1.9.9.5"), ("targetVersion", "0.9"), ("targetVersion", "https://invalid.example/"),
    ("title", ""), ("text", " "), ("id", "a/b"), ("id", new string('a', 97)),
    ("title", new string('t', 121)), ("text", new string('b', 2001)), ("title", "two\nlines"),
    ("title", "hidden\u202eexe"), ("title", "two\u2029lines"), ("text", "a\u2066b"), ("text", "x\u009fy"),
    ("endsAt", ""), ("endsAt", "2026-09-03T00:00:00Z"), ("endsAt", "2026-09-03"),
    ("endsAt", "2026-09-04T14:05:06+08:00"), ("startsAt", "invalid") })
{
    var obj = Source();
    obj["requiredUpdate"]![key] = value;
    Reject(obj, $"untrusted update {key} accepted");
}
var activeNow = Source();
activeNow["requiredUpdate"]!["startsAt"] = "";
Check(Parse(activeNow).RequiredUpdate!.AppliesTo("1.2", time.AddDays(-1)), "immediate update");
activeNow["requiredUpdate"]!["downloadUrl"] = "file:///not-an-update";
activeNow["requiredUpdate"]!["command"] = "ignored";
Check(Parse(activeNow).RequiredUpdate!.Target == new Version(1, 10, 0, 0), "only signed feed will supply install data");
var withdrawn = Source();
withdrawn["requiredUpdate"] = null;
withdrawn["announcement"] = null;
Check(Parse(withdrawn) == new LauncherNotices(null, null), "explicit withdrawal");
Check(!Parse(withdrawn).RequiresUpdate("1.2", "1.10", false, time), "withdrawal releases a live gate");
withdrawn.Remove("requiredUpdate");
Reject(withdrawn, "incomplete response may not withdraw a gate");
var unknown = Source();
unknown["schemaVersion"] = 2;
Reject(unknown, "unknown schema accepted");
var popup = Source();
popup["announcement"]!["display"] = "popup";
popup["announcement"]!["minVersion"] = "2.1";
popup["announcement"]!["translations"]!["en"]!["text"] = "";
var localized = Parse(popup).Announcement!;
Check(localized.Kind == LauncherNoticeKind.Popup && !localized.AppliesTo("2.0.9", time), "targeted popup");
Check(localized.Localize("en") == localized.Default, "invalid translation falls back");
popup["announcement"]!["display"] = "required";
Check(Parse(popup) is { Announcement: null, RequiredUpdate: not null }, "broken banner does not suppress valid security update");
try
{
    LauncherNotices.Parse(Encoding.UTF8.GetBytes("""{"schemaVersion":1,"announcement":null,"requiredUpdate":null,"requiredUpdate":null}"""));
    throw new InvalidOperationException("duplicate policy accepted");
}
catch (InvalidDataException) { checks++; }

var handler = new Fixture(HttpStatusCode.OK, Source().ToJsonString());
var fetched = await LauncherNotices.FetchAsync(handler, default);
Check(handler.Calls == 1 && fetched.RequiredUpdate!.Id == update.Id, "anonymous GET on the fixed main site");
foreach (var fixture in new[] { new Fixture(HttpStatusCode.Found, "{}"), new Fixture(HttpStatusCode.NoContent, ""),
    new Fixture(HttpStatusCode.OK, Source().ToJsonString(), "text/plain"), new Fixture(HttpStatusCode.OK, new string('x', LauncherNotices.MaxBytes + 1)) })
{
    try { await LauncherNotices.FetchAsync(fixture, default); throw new InvalidOperationException("bad HTTP response accepted"); }
    catch (Exception error) when (error is InvalidDataException or HttpRequestException)
    { Check(fixture.Calls == 1, "invalid response never redirects or retries"); }
}
{
    var session = new NoticeSession("1.2", new NoticeClock(time));
    bool online = true;
    int changes = 0, failures = 0, checksRun = 0;
    Task<bool> Read(Func<CancellationToken, Task<LauncherNotices>> fetch) =>
        session.ReadAsync(fetch, () => online, (required, _) => { if (required) changes++; }, _ => failures++, default);
    Task<bool>? nestedRead = null;
    var outerRead = Read(_ =>
    {
        nestedRead = Read(_ => Task.FromResult(feed));
        return Task.FromResult(new LauncherNotices(null, null));
    });
    Check(ReferenceEquals(outerRead, nestedRead) && await outerRead && changes == 0, "synchronous fetch joins owner");
    Task? nestedCheck = null;
    var outerCheck = session.CheckAsync(true, () =>
    {
        nestedCheck = Policy(false);
        return Task.FromResult(false);
    }, () => default, () => { }, Verify, default);
    await outerCheck;
    Check(ReferenceEquals(outerCheck, nestedCheck), "synchronous policy joins owner");
    var source = new TaskCompletionSource<LauncherNotices>();
    var first = Read(_ => source.Task);
    Check(ReferenceEquals(first, Read(_ => throw new Exception())), "shared fetch");
    source.SetResult(feed);
    Check(await first && changes == 1 && !session.RefreshDue(false) && session.Blocking("1.10", false), "gate admitted");
    Check(!await Read(_ => throw new IOException()) && failures == 1 && session.Blocking("1.10", false),
        "failed refresh keeps gate");
    Check(!await Read(_ => { online = false; return Task.FromResult(new LauncherNotices(null, null)); })
        && changes == 1 && session.Blocking("1.10", false), "offline ignores late result");
    online = true;
    Task Verify() { checksRun++; return Task.CompletedTask; }
    Task Policy(bool automatic, CancellationToken token = default) => session.CheckAsync(false,
        () => throw new Exception(), () => new(online, false, automatic, false), () => throw new Exception(), Verify, token);
    var waiting = Policy(true);
    Check(ReferenceEquals(waiting, Policy(false)), "launch joins automatic check");
    online = false;
    await waiting;
    Check(checksRun == 0, "offline during coordinator wait");
    online = true;
    using var stop = new CancellationTokenSource();
    var canceled = Policy(true, stop.Token);
    stop.Cancel();
    try { await canceled; } catch (OperationCanceledException) { }
    Check(canceled.IsCanceled && checksRun == 0, "shutdown interrupts wait");
    await Policy(false);
    await Policy(false);
    Check(checksRun == 1, "verification throttled");
    await Read(_ => Task.FromResult(feed with { RequiredUpdate = update with { Id = "replacement" } }));
    await Policy(false);
    Check(changes == 2 && checksRun == 2, "replacement requires verification");

    int presented = 0;
    Task Tick(bool playing, bool hidden, Func<bool, Task> check, CancellationToken token = default) =>
        session.TickAsync(false, playing, hidden, false, _ => false, check, () => presented++, token);
    await Tick(false, true, _ => throw new Exception());
    session.RefreshDue(true);
    await Tick(true, false, _ => throw new Exception());
    Check(presented == 0, "hidden idle and active game skip policy");
    using var closing = new CancellationTokenSource();
    await Tick(false, true, async refresh =>
    {
        Check(refresh, "hidden refresh when due");
        await Tick(false, false, _ => throw new Exception());
        closing.Cancel();
    }, closing.Token);
    Check(presented == 0, "shutdown suppresses late presentation and nested tick");
    try { await Tick(false, false, _ => throw new IOException()); }
    catch (IOException) { }
    await Tick(false, false, _ => Task.CompletedTask);
    Check(presented == 1, "retry after policy failure");
}
Console.WriteLine($"Launcher notice checks passed: {checks}.");

sealed class Fixture(HttpStatusCode status, string content, string type = "application/json") : HttpMessageHandler
{
    internal int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != "https://vi.ramirinko.top/api/launcher/notices"
            || request.Content is not null || request.Headers.Authorization is not null || request.Headers.Contains("Cookie")
            || request.Headers.CacheControl is not { NoStore: true, NoCache: true })
            throw new InvalidOperationException("unexpected request");
        Calls++;
        var response = new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, type) };
        if (status == HttpStatusCode.Found) response.Headers.Location = new Uri("https://other.invalid/");
        return Task.FromResult(response);
    }
}

sealed class NoticeClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
