using System.Text;
using LauncherVI;

int count = 0;
void Check(bool passed, string description)
{
    if (!passed) throw new InvalidOperationException(description);
    count++;
}

var doc = new SkinWebDocument("web/index.html",
    ["web/app.js", "web/page.css", "data/词条.json", "foo.js.bak", "other.html", "images/a b.png", "style.xml"], "home", true);
var root = new Uri(doc.Url).GetLeftPart(UriPartial.Authority);
Check(doc.IsHtml && new Uri(doc.Url).AbsolutePath == "/web/index.html", "relative script base");
Check(root != new Uri(new SkinWebDocument("web/index.html", [], "home", true).Url).GetLeftPart(UriPartial.Authority), "unique origin");
foreach (string asset in new[] { "web/app.js", "web/page.css", "data/词条.json", "images/a b.png" })
    Check(doc.TryResource("GET", new Uri(root + "/" + asset).AbsoluteUri, out var path) && path == asset, "allow " + asset);
foreach (string invalid in new[] { root + "/theme.json", root + "/style.xml", root + "/other.html", root + "/foo.js.bak",
    root + "/web/app.js#fragment", root + "/web/app.js?query", root + "/web/../web/app.js", root + "/web/%2e%2e/web/app.js",
    root + "/web/app.js/", root + "/web%2fapp.js", root + "/web\\app.js", root + ":80/web/app.js", root + ".other/web/app.js",
    "ftp://test.invalid/", "file:///data/image.png", "https://localhost/path", doc.Url, "about:blank", "data:text/plain,hi" })
    Check(!doc.TryResource("GET", invalid, out _), "deny " + invalid);
Check(!doc.TryResource("POST", root + "/web/app.js", out _), "read only");
Check(doc.DocumentHeaders.Contains("sandbox allow-scripts") && !doc.DocumentHeaders.Contains("allow-same-origin"), "opaque origin");
foreach (string directive in new[] { "frame-src", "default-src", "child-src", "worker-src", "base-uri", "object-src", "form-action", "frame-ancestors" })
    Check(doc.DocumentHeaders.Contains(directive + " 'none'"), "deny " + directive);
var html = Encoding.UTF8.GetString(doc.BuildPage(Encoding.UTF8.GetBytes("<body><script>void 0;</script><!--</script>--></body>")));
Check(html.Split("</script>").Length == 2 && !html.Contains("<body>"), "author HTML only inside escaped bootstrap");
Check(html.IndexOf("navigator.onLine", StringComparison.Ordinal) < html.IndexOf("document.write(", StringComparison.Ordinal), "check offline first");
Check(SkinWebDocument.ContextMessage("settings.personalization", false) ==
    """{"type":"launcher-skin-context","page":"settings.personalization","dark":false,"fpsHint":12}""", "minimal page context");
Check(SkinWebDocument.ContextMessage("home", true).EndsWith("\"fpsHint\":30}"), "home frame budget");
Check(SkinWebDocument.ContextMessage("home", true, true).EndsWith("\"fpsHint\":0}"), "paused frame budget");
Check(html.Contains("launchercontextchange") && html.Contains("get page()") && html.Contains("get fpsHint()"), "live context");
foreach (var input in new byte[][] { [], [0xf5, 0x80], new byte[SkinWebDocument.HtmlLimit + 1] })
{
    bool blocked = false;
    try { doc.BuildPage(input); }
    catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { blocked = true; }
    Check(blocked, "reject invalid or oversized page");
}
var stills = new Dictionary<string, string> { ["default"] = "fallback.png", ["settings"] = "options.jpg",
    ["settings.theme"] = "custom.html", ["database"] = "movie.mp4" };
Check(SkinWebDocument.StillImage(stills, "settings.theme") == "options.jpg", "parent fallback");
Check(SkinWebDocument.StillImage(stills, "database") == "fallback.png", "static default");
Check(SkinWebDocument.StillImage(new Dictionary<string, string> { ["home"] = "x.mp4" }, "home") is null, "native fallback");
stills["default.light"] = "day.png";
stills["default.dark"] = "night.jpg";
Check(SkinWebDocument.StillImage(stills, "home", false) == "day.png" &&
    SkinWebDocument.StillImage(stills, "database", true) == "night.jpg", "mode-specific artwork");
Check(SkinWebDocument.StillImage(stills, "settings.theme", true) == "options.jpg", "explicit parent beats poster");
stills["default"] = "motion.gif";
Check(SkinWebDocument.StillImage(stills, "home", true) == "motion.gif", "native GIF plays above its poster");
Check(SkinWebDocument.StillImage(stills, "home", true, playGif: false) == "night.jpg", "motion reduction shows poster");
Check(SkinWebDocument.StillImage(stills, "database.detail", false) == "day.png", "video uses a still poster");
foreach (var suffix in new[] { ".webp", ".gif", ".jpg", ".jpeg", ".png" })
    Check(SkinWebDocument.IsImage("a" + suffix), "image " + suffix);
foreach (var suffix in new[] { ".mp4", ".webm" })
{
    var video = new SkinWebDocument("media/a" + suffix, ["unrelated.js"], "home", false);
    Check(!video.IsHtml && SkinWebDocument.IsMovie("media/a" + suffix), "movie " + suffix);
    var videoHost = new Uri(video.Url).GetLeftPart(UriPartial.Authority);
    Check(!video.TryResource("GET", videoHost + "/unrelated.js", out _), "movie has no script assets");
    Check(video.TryResource("GET", videoHost + "/media/a" + suffix, out _), "movie data available");
}
Check(SkinWebDocument.TryRange("bytes=20-", 100, out long start, out int length) && start == 20 && length == 80, "open range");
Check(SkinWebDocument.TryRange("bytes=-7", 100, out start, out length) && start == 93 && length == 7, "suffix range");
Check(SkinWebDocument.TryRange("bytes=5-8", 100, out start, out length) && start == 5 && length == 4, "inclusive range");
Check(SkinWebDocument.TryRange("bytes=0-", 64L << 20, out start, out length) && length == 2 << 20, "bounded movie buffer");
foreach (string bad in new[] { "bytes=-", "bytes=95-13", "bytes=0-3,4-6", "bytes=+9-10", "bytes=100-", "bytes=0-9223372036854775808" })
    Check(!SkinWebDocument.TryRange(bad, 100, out _, out _), "reject " + bad);
var bridge = new SkinWebBridge();
string? Send(string msg, bool ready = true, long tick = 12000) => bridge.Accept(doc.Url, doc.Url, msg, tick, ready);
Check(bridge.Accept(doc.Url, "https://other.invalid", "\"ready\"", 0, false) is null, "reject unrelated origin");
Check(Send("\"ready\"", false) == "ready" && Send("\"ready\"") is null, "single readiness");
Check(Send("\"navigate:home\"", false) is null, "blocked before readiness");
foreach (string invalid in new[] { "{}", "null", "\"navigate:account\"", "\"navigate:settings.admin\"", "\"launch\"", "\"install\"", new string('x', 256) })
    Check(Send(invalid) is null, "reject unsafe message");
long time = 0;
foreach (var id in new[] { "home", "database", "workshop", "settings" })
{
    time += 3000;
    Check(Send("\"navigate:" + id + "\"", tick: time) == id, "allowed destination");
    Check(Send("\"navigate:settings\"", tick: time + 2999) is null, "native rate limit");
}
var profiles = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath(), "vi-web-" + Guid.NewGuid().ToString("N"));
try
{
    using var first = new SkinBrowserProfile(profiles);
    using var second = new SkinBrowserProfile(profiles);
    File.WriteAllText(Path.Combine(first.Folder, "data"), "1");
    var other = Directory.CreateDirectory(Path.Combine(profiles, Guid.NewGuid().ToString("N"))).FullName;
    File.WriteAllText(other + ".vi-skin-lease", "other");
    SkinBrowserProfile.Collect(profiles);
    Check(first.Folder != second.Folder && Directory.Exists(first.Folder) && Directory.Exists(second.Folder), "live sessions are exclusive");
    first.Dispose();
    SkinBrowserProfile.Collect(profiles);
    Check(!Directory.Exists(first.Folder) && Directory.Exists(second.Folder), "recover orphaned profile only");
    Check(Directory.Exists(other) && File.Exists(other + ".vi-skin-lease"), "preserve unrelated folder and marker");
    second.Dispose();
    SkinBrowserProfile.Collect(profiles);
    Check(!Directory.Exists(second.Folder), "collect last session after exit");
}
finally { if (Directory.Exists(profiles)) Directory.Delete(profiles, true); }
Console.WriteLine($"{count} offline skin document, profile, asset, range, bridge and fallback checks passed.");

// Optional headless test only. The default test never writes a fixture or needs a browser.
if (args is ["--browser-fixture"])
{
    var dir = Environment.GetEnvironmentVariable("GTAVI_TMP");
    if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(dir))
        throw new InvalidOperationException("Run the browser fixture in the workspace runner.");
    const string markup = """
        <!doctype html><html>
        <head><meta charset="utf-8"><link rel="stylesheet" href="page.css"></head>
        <body><div id="label">调色</div><canvas width="2" height="2" id="canvas"></canvas>
          <img alt="" id="pixel" src="../images/a%20b.png">
          <script>document.querySelector('#canvas').getContext('2d').fillRect(0,0,1,1);</script>
          <script src="app.js"></script>
        </body></html>
        """;
    var coast = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coast.html"));
    var payload = new { url = doc.Url, headers = doc.DocumentHeaders,
        coast = Encoding.UTF8.GetString(doc.BuildPage(coast)),
        html = Encoding.UTF8.GetString(doc.BuildPage(Encoding.UTF8.GetBytes(markup))) };
    using var output = File.Open(Path.Combine(dir, "skin-web-fixture.json"), FileMode.CreateNew, FileAccess.Write);
    System.Text.Json.JsonSerializer.Serialize(output, payload);
}
