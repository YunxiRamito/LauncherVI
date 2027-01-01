using System.Text.Json;
using LauncherVI;

int checks = 0;
void Check(bool success, string name)
{
    if (!success) throw new InvalidOperationException(name);
    checks++;
}

void Expect<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException(name);
}

string longLabel = new('a', 63);
string maxDomain = string.Join(".", longLabel, longLabel, longLabel, new string('b', 61));
foreach (string address in new[] { "x:1", "localhost:65535", "127.0.0.1:30120", "play-2.Example.org:80",
    $"{maxDomain}:65535", "play.example.net:3000" })
    Check(MultiplayerServer.IsValidAddress(address), $"Rejected valid address {address}");

foreach (string? address in new string?[] { null, "", ":1", "x", "x:", "x:0", "x:65536", "x:-3", "x:+1",
    "x:080", "x:1:2", "a..b:1", ".a:2", "b.:3", "a-:1", "-a:1", "127.1:1234", "127.0.0.256:1", "0x7f000001:2",
    "join.example:3000/path", "sixm://join/example.org:30120", "user@host:1", "host:1?token=value",
    "example:1 ", " example:1", "ex ample:1", "a:1\n", "a:1\0", "a:1;test", "a:１", "a_b:1",
    $"{longLabel}a.org:1", $"{maxDomain}b:1" })
    Check(!MultiplayerServer.IsValidAddress(address), $"Unexpectedly accepted {address}");

Check(MultiplayerServer.ValidName("和朋友一起玩"), "Localized server name");
Check(MultiplayerServer.ValidName(new string('x', 48)), "Maximum name length");
foreach (var name in new string?[] { null, "", "  ", "name\n", "room\u202e", "room\u200d", new string('x', 49),
    "192.0.2.7", "我的192.0.2.7号房", "192.0.2.7:30120", "１９２．０．２．７", "play.example.org:30120", "::1" })
    Check(!MultiplayerServer.ValidName(name), "Invalid or misleading name");
Check(MultiplayerServer.SupportsRepository("SKUZA-OSS/VODKA") &&
    MultiplayerServer.SupportsRepository("recompdev/tequila") &&
    MultiplayerServer.SupportsRepository("TrustNo1/Darner"), "Supported repository identities");
Check(!MultiplayerServer.SupportsRepository("fork/vodka") && !MultiplayerServer.SupportsRepository(null),
    "Unrecognized repositories");

var listing = new MultiplayerListing("ursa", new() { ["zh-CN"] = "Ursa", ["en"] = "Ursa official" },
    new(), new(), ["skuza-oss/vodka"], 11, [214], ["community.ursa"], "", "online", 0, 40, "public", false);
var official = listing.Server("zh-CN");
var initial = MultiplayerCatalog.Default.WithDirectory([listing], "zh-CN");
var rebuilt = initial.WithDirectory([listing], "zh-CN");
Check(!ReferenceEquals(initial.Current, rebuilt.Current) &&
    ReferenceEquals(MultiplayerMedia.RebindPreview(initial.Current, rebuilt.Servers), rebuilt.Current),
    "Saving a choice rebinds a preview to the new row from the same listing");
Check(MultiplayerMedia.RebindPreview(initial.Current, initial.WithDirectory([listing with { }], "zh-CN").Servers) is null &&
    MultiplayerMedia.RebindPreview(initial.Current, []) is null,
    "Reloaded or removed listings invalidate the old preview even when all fields match");
Check(MultiplayerMedia.RebindPreview(initial.Current, initial.WithDirectory([listing], "en").Servers) is null,
    "Changing the displayed name invalidates the old preview");
const string first = "play.example.org:30120", second = "second.example.org:30121";
Check(initial.Current == official && initial.LastLaunch is null, "Official default");
Check(official.Address == "" && official.Key == "@ursa" && official.Compatible("SKUZA-OSS/VODKA") &&
    !official.Compatible("TrustNo1/Darner"), "Opaque selection and server-specific repositories");
Check(initial.WithDirectory([], "zh-CN").Current == MultiplayerServer.Empty, "Respect empty directory");
Check(initial.WithDirectory([listing], "en").Current.Name == "Ursa official", "Localized directory");
var incompleteLanguages = listing with { Name = new() { ["zh-CN"] = "Ursa", ["en"] = " ", ["ja"] = "" } };
foreach (var language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
    Check(incompleteLanguages.Server(language).Name == "Ursa", "Fallback for missing or blank " + language + " names");
Check(!(listing with { Repos = ["fork/vodka"] }).Supported &&
    (listing with { Repos = ["fork/vodka", "TrustNo1/Darner"] }).Supported, "Require a supported port before offering to switch");
var alt = listing with { Id = "another" };
Check(initial.WithDirectory([listing, alt], "en").Servers.Select(s => s.Name).Distinct().Count() == 2,
    "Disambiguate server names");
foreach (string state in new[] { "offline", "maintenance", "scheduled", "paused", "full" })
    Check(!(listing with { State = state }).Joinable, "Blocked server " + state);
Check(!(listing with { Maintenance = true }).Joinable && !(listing with { Protocol = 12 }).Supported &&
    !(listing with { RequiredPacks = ["unknown"] }).Supported, "Unsupported or maintenance");
Check(MultiplayerListing.SafeText("Room 192.0.2.7:3000") == "Room •••", "Redact address in public metadata");
byte[] Wire(object value) => JsonSerializer.SerializeToUtf8Bytes(value, MultiplayerListing.Json);
byte[] DirectoryData(params MultiplayerListing[] servers) => Wire(new { schemaVersion = 1, servers });
Check(MultiplayerListing.Read(DirectoryData()).Length == 0 && MultiplayerListing.Read(DirectoryData(listing))[0].IsUrsa,
    "Decode schema v1");
var row = JsonSerializer.SerializeToNode(listing, MultiplayerListing.Json)!.AsObject();
MultiplayerListing ReadRow() => MultiplayerListing.Read(Wire(new { schemaVersion = 1, servers = new[] { row } }))[0];
row.Remove("ursaFairPlay");
Check(!ReadRow().RequiresFairPlay, "Legacy Ursa listings do not request a mod check");
foreach (var value in new object?[] { null, false, "true", 1, new { enabled = true } })
{
    row["ursaFairPlay"] = JsonSerializer.SerializeToNode(value);
    Check(!ReadRow().RequiresFairPlay, "Only a JSON boolean true requests a mod check");
}
row["ursaFairPlay"] = true;
var optIn = ReadRow();
Check((optIn with { RequiredPacks = [] }).RequiresFairPlay && (optIn with { Id = "community" }).RequiresFairPlay,
    "Official Ursa and community listings requiring Ursa may opt in");
Check(!(optIn with { Id = "community", RequiredPacks = [] }).RequiresFairPlay,
    "A listing without Ursa cannot request a mod check");
Expect<InvalidDataException>(() => MultiplayerListing.Read(DirectoryData(listing, listing)), "Duplicate ids");
Expect<InvalidDataException>(() => MultiplayerListing.Read(DirectoryData(listing with { Id = "../x" })), "Invalid id");
byte[] Connection(string id, string address, string? ticket = null, long? expiresAt = null) =>
    Wire(new { id, address, protocol = 11, builds = new[] { 214 }, ticket, expiresAt });
var connected = listing.Resolve(official, Connection("ursa", first), 214);
Check(connected.Address == first && connected.Key == official.Key && official.Address == "", "Ephemeral connection");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("wrong", first), 214), "Wrong server");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first), 215), "Build changed");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", "invalid"), 214), "Invalid connection");
var restricted = listing with { Access = "whitelist", Questions = ["Why?"], AcceptApplications = true };
Expect<InvalidDataException>(() => restricted.Resolve(restricted.Server("en"), Connection("ursa", first), 214), "No ticket");
Expect<InvalidDataException>(() => restricted.Resolve(restricted.Server("en"), Connection("ursa", first, "ticket", 1), 214), "Expired ticket");
Check(restricted.Resolve(restricted.Server("en"), Connection("ursa", first, "ticket",
    DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()), 214).Address == first, "Current ticket");
var grant = restricted.Server("en") with { Address = first };
Check(!MultiplayerLaunch.Fresh(grant) && !MultiplayerLaunch.Fresh(grant with { ExpiresAt = 1 }) &&
    MultiplayerLaunch.Fresh(grant with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds() }),
    "A restricted handoff must still have a live expiry at process start");
var application = new MultiplayerApplication("ursa", "rejected", "reason", null, 10, null);
Check(!application.CanApply(9) && application.CanApply(10) && !(application with { Status = "banned" }).CanApply(10),
    "Reapply time and bans");
Check(initial.RemoveCurrent() == initial, "Official server cannot be removed");
Expect<ArgumentException>(() => initial.Add("Bad", "host:99999"), "Rejected invalid favorite endpoint");
Expect<ArgumentException>(() => initial.Add("bad\tname", first), "Rejected invalid favorite name");

var favorites = initial.Add("好友服", first).Add("Second", second) with { LastLaunch = second };
var collision = alt with { Name = new() { ["zh-CN"] = "ＳＥＣＯＮＤ" } };
var withCollision = favorites.WithDirectory([listing, collision], "zh-CN");
Check(withCollision.Servers[1].Name.EndsWith(" · another", StringComparison.Ordinal) &&
    withCollision.Current.Name == "Second", "Listed name cannot obscure a local server");
Check(withCollision.WithDirectory([], "zh-CN").Current == favorites.Current, "Delisting preserves custom servers");
Expect<ArgumentException>(() => initial.Add("UrSa", first), "Official label reserved");
Expect<ArgumentException>(() => favorites.Add("second", "extra.example.org:80"), "Names must be distinct");
Expect<ArgumentException>(() => favorites.Add("ＳＥＣＯＮＤ", "extra.example.org:80"), "Full-width duplicate rejected");
Expect<ArgumentException>(() => initial.Add("play.example.org", first), "Endpoint cannot be the label");
Check(favorites.Current.Address == second && !favorites.Current.IsOfficial && initial.Servers.Length == 1,
    "Adding a favorite selects it without changing previous snapshot");
var selected = favorites.Add("Changed", first.ToUpperInvariant());
Check(selected.Servers.Length == 3 && selected.Current.Name == "好友服" && selected.Current.Address == first,
    "Case-insensitive reselection without duplicate or rename");
var removed = selected.RemoveCurrent();
Check(removed.Servers.Length == 2 && removed.Current.IsOfficial && removed.LastLaunch == second,
    "Remove active favorite and preserve unrelated history");
Check(favorites.RemoveCurrent().LastLaunch is null, "Remove history of deleted favorite");
Check((favorites with { Selected = "deleted.example:30120" }).Current == official, "Stale selection");

var full = initial;
for (int i = 0; i < 50; i++)
    full = full.Add($"Server {i}", $"host{i}.example.org:80");
Check(full.Servers.Length == 51 && full.Add("Pick", "host0.example.org:80").Current.Name == "Server 0",
    "Reselection at capacity");
Expect<InvalidOperationException>(() => full.Add("Extra", first), "Favorite limit");

string root = Directory.CreateTempSubdirectory("server-catalog-").FullName;
try
{
    string path = Path.Combine(root, "servers.json");
    MultiplayerCatalog Load(string json)
    {
        File.WriteAllText(path, json);
        return MultiplayerCatalog.Read(path);
    }

    Check(MultiplayerCatalog.Read(path).Current == MultiplayerServer.Empty && !File.Exists(path),
        "First use does not create a file");
    var restored = Load(JsonSerializer.Serialize(selected.LocalOnly())).WithDirectory([listing], "zh-CN");
    Check(restored.Current == selected.Current && restored.LastLaunch == second &&
        restored.Servers.SequenceEqual(selected.Servers), "Favorite and history round trip");

    var tampered = new MultiplayerCatalog(
        [new("Fake", second, true), new("Ursa", first, false),
         new("Duplicate", first.ToUpperInvariant(), true), null!, new("Invalid", "bad:0", true),
         new("Hidden\u202e", second, true)], first, second);
    var trusted = Load(JsonSerializer.Serialize(tampered)).WithDirectory([listing], "zh-CN");
    Check(trusted.Servers.Length == 2 && trusted.Servers.Single(s => s.IsOfficial) == official,
        "Only directory metadata is official");
    Check(!trusted.Current.IsOfficial && trusted.Current.Address == first && trusted.LastLaunch is null,
        "Forged official flag ignored and invalid history removed");
    Check(!trusted.Current.Name.Equals("Ursa", StringComparison.OrdinalIgnoreCase), "Legacy official impersonation renamed");
    var old = Load(JsonSerializer.Serialize(new MultiplayerCatalog(
        [new("192.0.2.7", first, false), new("192.0.2.7", second, false)],
        second, first)));
    Check(old.Servers.Length == 2 && old.Current.Address == second && old.LastLaunch == first &&
        old.Servers.All(s => !s.Name.Contains("192.0.2.7")) &&
        old.Servers.Select(s => s.Name).Distinct().Count() == 2, "Legacy IP names become distinct aliases");
    var fallback = Load("""{"Servers":[],"Selected":null,"LastLaunch":"unknown:1"}""");
    Check(fallback.Current == MultiplayerServer.Empty && fallback.LastLaunch is null, "Unknown saved selection");

    Expect<JsonException>(() => Load("{"), "Truncated JSON");
    Expect<InvalidDataException>(() => Load("null"), "Null catalog");
    Expect<InvalidDataException>(() => Load("{}"), "Missing servers");
    Expect<InvalidDataException>(() => Load(new string(' ', 65537)), "Oversized file");
    var oversized = full with { Servers = [.. full.Servers, new("Extra", first, false)] };
    Expect<InvalidDataException>(() => Load(JsonSerializer.Serialize(oversized)), "Oversized collection");
    var missingOfficial = oversized with { Servers = oversized.Servers[1..] };
    Expect<InvalidDataException>(() => Load(JsonSerializer.Serialize(missingOfficial)),
        "Too many favorites even when official server omitted");
}
finally
{
    Directory.Delete(root, recursive: true);
}
int requests = 0;
object owner = new(), active = owner;
string? bearer = "fixture";
var login = new MultiplayerLogin(() => owner == active ? bearer : null);
LauncherData.Respond = req =>
{
    Check(req.Headers.Authorization is null && req.RequestUri?.AbsolutePath == "/api/launcher/multiplayer/servers",
        "Public route never sends credentials");
    if (++requests < 3) throw new HttpRequestException("Temporary failure", null, System.Net.HttpStatusCode.ServiceUnavailable);
    return DirectoryData();
};
Check((await MultiplayerClient.DirectoryAsync(default)).Length == 0 && requests == 3, "Public catalog fallback");
requests = 0;
LauncherData.Respond = req =>
{
    requests++;
    throw new HttpRequestException("Delisted", null, System.Net.HttpStatusCode.NotFound);
};
Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync(official, 214, default).GetAwaiter().GetResult(),
    "No fallback on 404");
Check(requests == 1, "Respect delisting");
LauncherData.Respond = req =>
{
    Check(req.RequestUri?.Host == "vi.ramirinko.top" && req.Headers.Authorization?.ToString() == "Bearer fixture",
        "Primary-only authorization");
    string action = req.RequestUri!.Segments.Last();
    if (action == "connect") return Connection("ursa", first, "ticket", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
    if (action == "apply")
    {
        using var json = JsonDocument.Parse(req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult());
        Check(req.Method == HttpMethod.Post && json.RootElement.GetProperty("acceptRules").GetBoolean() &&
            json.RootElement.GetProperty("answers")[0].GetString() == "answer", "Application payload");
    }
    else Check(action == "access" && req.Method == HttpMethod.Get, "Application lookup");
    return Wire(new { serverId = "ursa", status = action == "access" ? "none" : "pending" });
};
Check((await MultiplayerClient.ApplicationAsync(restricted, null, login, default)).Status == "none", "No application");
Check((await MultiplayerClient.ApplicationAsync(restricted, ["answer"], login, default)).Status == "pending", "Application submitted");
Check((await MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)).Key == "@ursa", "Authenticated connect");
Check(!(listing with { Players = 40 }).Joinable, "Block full room even before the state catches up");
Check(!(listing with { Builds = [215] }).Supported &&
    (listing with { Builds = [214, 215] }).AllowedBuilds.SequenceEqual([214]), "Official Ursa is pinned to build 214");
Check((alt with { Builds = [215] }).Supported, "Community listing may opt into 215");
Check(!connected.ToString().Contains(first) && MultiplayerListing.SafeText("localhost:30120") == "•••",
    "An endpoint must not appear in diagnostics or public descriptions");
Check(!(application with { Status = "approved", ExpiresAt = 10 }).Approved(10) &&
    (application with { Status = "approved", ExpiresAt = 11 }).Approved(10), "Strict access expiry");
Expect<InvalidDataException>(() => MultiplayerClient.ApplicationAsync(restricted, [], login, default).GetAwaiter().GetResult(),
    "Cannot submit missing answers");
Expect<InvalidDataException>(() => MultiplayerClient.ApplicationAsync(restricted with { AcceptApplications = false },
    ["answer"], login, default).GetAwaiter().GetResult(), "Cannot submit after closing");
requests = 0;
LauncherData.Respond = _ =>
{
    requests++;
    active = new(); // Same UID and bearer, a different login generation.
    return Wire(new { serverId = "ursa", status = "approved" });
};
Expect<OperationCanceledException>(() => MultiplayerClient.ApplicationAsync(restricted, null, login, default)
    .GetAwaiter().GetResult(), "Ignore approvals after a new login");
Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)
    .GetAwaiter().GetResult(), "Cannot borrow credentials after login changes");
Check(requests == 1, "Only the original authenticated request may be sent");
active = owner;
LauncherData.Respond = _ =>
{
    requests++;
    bearer = null;
    return Connection("ursa", first, "ticket", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
};
Expect<OperationCanceledException>(() => MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)
    .GetAwaiter().GetResult(), "Ignore connection after revocation");
Check(requests == 2, "No credentials sent to a mirror");
Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)
    .GetAwaiter().GetResult(), "Signed out");
JsonElement MediaField(object value) => JsonSerializer.SerializeToElement(value);
var promo = (listing with
{
    Cover = MediaField("/posters/ursa.png"),
    Trailer = MediaField(new { url = "https://vix.ramirinko.top/promos/ursa.mp4" })
}).Media;
Check(promo.Available && promo.Ursa && promo.Trailer?.AbsolutePath == "/promos/ursa.mp4" &&
    promo.Poster?.Host == "vi.ramirinko.top", "Poster and trailer are optional public artwork");
Check(listing.Media is { Available: true, Ursa: true, Trailer: null, Poster: null }, "Bundled Ursa poster");
Check(listing.OfficialMedia == default, "The official page never inherits the bundled exploration poster");
var officialArt = listing with
{
    Background = MediaField(new { url = "/backdrops/dusk.webp" }), Cover = MediaField("/cover.jpg"),
    Trailer = MediaField("/promos/ursa.mp4")
};
var roundTrip = MultiplayerListing.Read(Wire(new { schemaVersion = 1, servers = new[] { officialArt } }))[0];
Check(roundTrip.OfficialMedia.Background?.AbsolutePath == "/backdrops/dusk.webp" &&
    roundTrip.OfficialMedia.Trailer?.AbsolutePath == "/promos/ursa.mp4" &&
    roundTrip.Media.Poster?.AbsolutePath == "/cover.jpg", "Independent official and explorer artwork");
Check((officialArt with { Id = "community" }).OfficialMedia == default, "Community art cannot replace the official page");
Check((officialArt with { Trailer = null }).OfficialMedia.Trailer is null, "No trailer means no player");
Check((officialArt with { Background = null }).OfficialMedia.Background?.AbsolutePath == "/cover.jpg",
    "Remote cover is a fallback when no background is specified");
Check((officialArt with { Background = MediaField("") }).OfficialMedia.Background is null,
    "Explicitly empty background keeps the default artwork");
Check((officialArt with { Background = MediaField("https://example.org/a.png") }).OfficialMedia.Background is null,
    "Invalid custom background leaves the default artwork in place");
Check(!(listing with { Id = "community" }).Media.Available, "Absent artwork leaves the bay intact");
foreach (var value in new object[] { 12, true, new { title = "test" }, "", "//example.org/p.png",
    "http://vi.ramirinko.top/public.png", "https://127.0.0.1/file", "file:///posters/1.png",
    "https://a@vi.ramirinko.top/image", "https://vi.ramirinko.top:8443/a", "https://elsewhere.org/x.mp4",
    "https://vi.ramirinko.top/a#anchor", "/img\\poster", "/file\n.mp4" })
    Check(MultiplayerMedia.Source(MediaField(value)) is null, "Ignore unsupported artwork");
var malformed = listing with { Cover = MediaField(7), Trailer = MediaField(false) };
Check(MultiplayerListing.Read(Wire(new { schemaVersion = 1, servers = new[] { malformed } }))[0].Media.Ursa,
    "Malformed promotional metadata does not hide a valid directory entry");
bearer = "fixture";
LauncherData.Respond = req =>
{
    Check(req.Method == HttpMethod.Get && req.Headers.Authorization is null && req.Content is null,
        "Public artwork never carries an account token");
    return req.RequestUri == promo.Trailer ? new byte[] { 0,0,0,24,102,116,121,112,105,115,111,109 }
        : new byte[] { 137,80,78,71,13,10,26,10,0,0,0,0 };
};
Check((await MultiplayerMediaClient.FetchAsync(promo.Trailer!, true, default)).Length == 12, "Preview video");
Check((await MultiplayerMediaClient.FetchAsync(promo.Poster!, false, default)).Length == 12, "Preview poster");
Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(promo.Poster!, true, default)
    .GetAwaiter().GetResult(), "Non-video cannot become a trailer");
Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(promo.Trailer!, false, default)
    .GetAwaiter().GetResult(), "Non-image cannot become a poster");
LauncherData.Respond = _ => throw new InvalidOperationException("Unexpected artwork request");
Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(new Uri("https://example.org/image.jpg"), false, default)
    .GetAwaiter().GetResult(), "Check the origin again before dispatch");
Expect<OperationCanceledException>(() => MultiplayerMediaClient.FetchAsync(promo.Poster!, false, new CancellationToken(true))
    .GetAwaiter().GetResult(), "Cancelling preview does not cancel directory");
using (var stale = new CancellationTokenSource())
{
    LauncherData.Respond = _ =>
    {
        stale.Cancel();
        return [137,80,78,71,13,10,26,10,0,0,0,0];
    };
    Expect<OperationCanceledException>(() => MultiplayerMediaClient.FetchAsync(promo.Poster!, false, stale.Token)
        .GetAwaiter().GetResult(), "A late successful response cannot revive a cancelled preview");
    LauncherData.Respond = _ => "RIFF0000WEBP"u8.ToArray();
    Check((await MultiplayerMediaClient.FetchAsync(promo.Poster!, false, default)).Length == 12,
        "A new request is independent of the cancelled preview");
}
bearer = null;
await SessionChecks.RunAsync(restricted, Check);
Console.WriteLine($"Multiplayer server checks passed: {checks}");
