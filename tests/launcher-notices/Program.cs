using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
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
