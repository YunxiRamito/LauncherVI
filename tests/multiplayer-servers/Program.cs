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
    new(), new(), ["skuza-oss/vodka"], 11, [214], ["community.ursa"], "", "online", 0, 40, "login", false);
MultiplayerNoticeChecks.Run(listing, Check);
static string PresenceLabel(string state) => "#" + state;
var emptyRoom = MultiplayerPresence.From(listing with { Capacity = 24 });
Check(emptyRoom.Text(PresenceLabel, false) == "0/24" && emptyRoom.Accessible(PresenceLabel) == "#online · 0/24",
    "Keep a real zero and reserve the state name for accessibility");
var fullRoom = MultiplayerPresence.From(listing with { Players = 40 });
Check(fullRoom.Text(PresenceLabel, false) == "40/40" && fullRoom.Text(PresenceLabel, true) == "#full · 40/40",
    "Capacity reached is still online, including in high contrast");
Check(MultiplayerPresence.From(listing with { Capacity = null }).Count == "0", "No invented capacity");
foreach (var unavailable in new MultiplayerListing?[] { null, listing with { Players = null }, listing with { State = "unknown" } })
    Check(MultiplayerPresence.From(unavailable).Text(PresenceLabel, false) == "—", "Missing or uncertain telemetry");
foreach (var state in new[] { "maintenance", "scheduled", "paused", "offline" })
{
    var presence = MultiplayerPresence.From(listing with { State = state });
    Check(presence.Busy == (state != "offline") && presence.Count is null && presence.Text(PresenceLabel, false) == "#" + state,
        "Status replaces stale telemetry for " + state);
}
var official = listing.Server("zh-CN");
var ordered = (listing with { Repos = ["recompdev/TEQUILA", "skuza-oss/vodka"] }).Server("en");
Check(ordered.ResolveRepository(_ => true, "skuza-oss/vodka") == "recompdev/tequila" &&
    ordered.ResolveRepository(_ => false, "TrustNo1/Darner") == "recompdev/tequila",
    "Use canonical server order for both installed and missing clients");
var direct = new MultiplayerServer("Local", "sample.invalid:30120", false);
static bool RequiresTicket(MultiplayerServer server) =>
    new MultiplayerLaunch(server, default, "unused", 214, () => true,
        _ => throw new InvalidOperationException("No grants during browsing"), () => Task.CompletedTask).RequiresTicketTransport;
Check(!RequiresTicket(direct) && RequiresTicket(official) && RequiresTicket(official with { Listing = null }) &&
    RequiresTicket((listing with { Access = "whitelist" }).Server("en") with { IsOfficial = false }),
    "Public navigation cannot turn a directory entry or an official server into an address-only connection");
Check(direct.ResolveRepository(_ => true, "TrustNo1/Darner") == "TrustNo1/Darner" &&
    direct.ResolveRepository(repo => repo == "recompdev/tequila", "unknown/fork") == "recompdev/tequila",
    "Only legacy direct addresses may prefer an installed local selection");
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
var mixed = MultiplayerListing.Read(DirectoryData(listing, alt with { Access = "third_party" },
    alt with { Id = "unknown", Access = "future" }, alt with { Id = "legacy", Access = "public" }));
Check(mixed.Length == 4 && mixed[0].SupportsAccess && !mixed[1].SupportsAccess && !mixed[2].SupportsAccess &&
    mixed[3] is { Access: "login", SupportsAccess: true }, "Unsupported modes disable one row, legacy public requires login");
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
const string sampleTicket = "abcdefghijABCDEFGHIJ0123456789abcdefghij_-A";
long ValidExpiry() => DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeMilliseconds();
byte[] Connection(string id, string address, string? ticket = sampleTicket, long? expiresAt = null,
    string? serverId = "ursa", string? fingerprint = "") =>
    Wire(new { id, serverId, address, fingerprint, protocol = 11, builds = new[] { 214 }, ticket, expiresAt = expiresAt ?? ValidExpiry() });
var connected = listing.Resolve(official, Connection("ursa", first), 214);
Check(connected.Address == first && connected.Key == official.Key && official.Address == "" && connected.Ticket is not null &&
    !JsonSerializer.Serialize(connected).Contains(sampleTicket) && !connected.Ticket.ToString()!.Contains(sampleTicket),
    "Ephemeral connection with a non-serializable, redacted grant");
Check(MultiplayerLaunch.Fresh(direct), "Local addresses remain independent of website grants");
Expect<InvalidDataException>(() => listing.Resolve(official, Wire(new { id = "ursa", address = first, protocol = 11, builds = new[] { 214 } }), 214),
    "Reject legacy address-only responses");
foreach (string? badTicket in new[] { null, "", sampleTicket[1..], sampleTicket + "0", sampleTicket[..42] + "+" })
    Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first, badTicket), 214),
        "Login mode requires a valid receipt");
foreach (string? mismatch in new[] { null, "other" })
    Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first, serverId: mismatch), 214),
        "The serverId must identify this listing");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first, fingerprint: "bad"), 214), "Invalid fingerprint");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first,
    expiresAt: DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds()), 214), "Excessive grant lifetime");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("wrong", first), 214), "Wrong server");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", first), 215), "Build changed");
Expect<InvalidDataException>(() => listing.Resolve(official, Connection("ursa", "invalid"), 214), "Invalid connection");
var restricted = listing with { Access = "whitelist", Questions = ["Why?"], AcceptApplications = true };
Expect<InvalidDataException>(() => restricted.Resolve(restricted.Server("en"), Connection("ursa", first, null), 214), "No ticket");
Expect<InvalidDataException>(() => restricted.Resolve(restricted.Server("en"), Connection("ursa", first, sampleTicket, 1), 214), "Expired ticket");
Check(restricted.Resolve(restricted.Server("en"), Connection("ursa", first), 214).Address == first, "Current ticket");
var grant = restricted.Server("en") with { Address = first };
Check(!MultiplayerLaunch.Fresh(grant) && !MultiplayerLaunch.Fresh(grant with { Ticket = new(sampleTicket, 1) }) &&
    MultiplayerLaunch.Fresh(grant with { Ticket = new(sampleTicket, ValidExpiry()) }),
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
Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync(official, 214, default, login).GetAwaiter().GetResult(),
    "No fallback on 404");
Check(requests == 1, "Respect delisting");
foreach (var mode in new[] { "login", "whitelist", "public" })
    Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync((listing with { Access = mode }).Server("en"), 214, default)
        .GetAwaiter().GetResult(), "No directory mode can request an anonymous grant");
foreach (var blocked in mixed[1..3])
    Expect<InvalidDataException>(() => MultiplayerClient.ConnectAsync(blocked.Server("en"), 214, default, login)
        .GetAwaiter().GetResult(), "No credential request for unsupported modes");
Expect<InvalidDataException>(() => MultiplayerClient.ApplicationAsync(listing, null, login, default)
    .GetAwaiter().GetResult(), "Only whitelist servers have applications");
Check(await MultiplayerClient.ConnectAsync(direct, 214, default) == direct && requests == 1, "Direct addresses stay local");
LauncherData.Respond = req =>
{
    Check(req.RequestUri?.Host == "vi.ramirinko.top" && req.Headers.Authorization?.ToString() == "Bearer fixture",
        "Primary-only authorization");
    string action = req.RequestUri!.Segments.Last();
    if (action == "connect") return Connection("ursa", first);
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
Check((await MultiplayerClient.ConnectAsync(official, 214, default, login)).Ticket is not null, "Login-mode connect uses the same primary host");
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
    return Connection("ursa", first);
};
Expect<OperationCanceledException>(() => MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)
    .GetAwaiter().GetResult(), "Ignore connection after revocation");
Check(requests == 2, "No credentials sent to a mirror");
Expect<HttpRequestException>(() => MultiplayerClient.ConnectAsync(restricted.Server("en"), 214, default, login)
    .GetAwaiter().GetResult(), "Signed out");
JsonElement MediaField(object value) => JsonSerializer.SerializeToElement(value);
MultiplayerListing Styled(object presentation) => MultiplayerListing.Read(DirectoryData(listing with
    { PresentationData = MediaField(presentation) }))[0];
Check(listing.Presentation == new MultiplayerPresentation("text", "", "russo", 100, 50, 50) &&
    listing.IconUri is null && listing.CoverUri is null, "Legacy listings have usable appearance defaults");
var rawBrand = JsonSerializer.Deserialize<MultiplayerListing>("""
    {"presentation":{"title":"Grand Prix","mode":"icon","scale":120},"icon":"/file.webp","cover":"/bg.jpg"}
    """, MultiplayerListing.Json)!;
Check(rawBrand.Presentation is { Title: "Grand Prix", Mode: "icon", Scale: 120 } &&
    rawBrand.IconUri?.AbsolutePath == "/file.webp" && rawBrand.CoverUri?.AbsolutePath == "/bg.jpg",
    "Actual public JSON field names match launcher properties");
var badUnicode = JsonSerializer.Deserialize<MultiplayerListing>("""
    {"presentation":{"title":"\ud800"},"icon":"\ud800"}
    """, MultiplayerListing.Json)!;
Check(badUnicode.Presentation.Title == "" && badUnicode.IconUri is null,
    "Invalid Unicode in optional media cannot prevent selection");
foreach (var font in new[] { "russo", "racing", "wide", "condensed", "serif" })
{
    var styled = Styled(new { mode = "icon", title = " Race ", font, scale = 140, focusX = 0, focusY = 100 });
    Check(styled.Presentation == new MultiplayerPresentation("icon", "Race", font, 140, 0, 100),
        "Supported presentation survives the schema v1 round trip");
}
Check(Styled(false).Presentation == new MultiplayerPresentation() &&
    Styled(new { mode = "url", title = "X\nY", font = "external", scale = 0, focusX = -1, focusY = 101 })
        .Presentation == new MultiplayerPresentation(), "Malformed optional branding falls back independently");
Check(Styled(new { scale = 60, title = "Race 192.0.2.7:30120", focusX = 0.5, focusY = "0" })
    .Presentation == new MultiplayerPresentation(Title: "Race •••", Scale: 60), "Title privacy and exact numeric fields");
foreach (string badTitle in new[] { "bad\u202Ename", "<b>", new string('A', 81) })
    Check(Styled(new { title = badTitle }).Presentation.Title == "", "Reject unsafe display titles");
var art = MultiplayerListing.Read(DirectoryData(listing with
{
    Icon = MediaField("https://dl.ramirinko.top/icons/ursa.AVIF"),
    Cover = MediaField(new { url = "https://api.ramirinko.top/public/cover.webp" })
}))[0];
Check(art.IconUri?.Host == "dl.ramirinko.top" && art.CoverUri?.Host == "api.ramirinko.top" &&
    MultiplayerMedia.Source(art.Icon) is null, "Static artwork does not authorize additional video origins");
foreach (string badArt in new[] { "https://vi.ramirinko.top/api/launcher/multiplayer/servers/ursa/connect",
    "https://dl.ramirinko.top/x.svg", "https://vi.ramirinko.top/x.png?key=1", "http://vi.ramirinko.top/x.png",
    "https://cdn.ramirinko.top/x.jpeg", "https://user@vi.ramirinko.top/x.png", "https://vi.ramirinko.top:1234/x.png" })
    Check(MultiplayerMedia.ArtworkSource(MediaField(badArt)) is null, "Reject untrusted static image sources");
Check(MultiplayerMedia.ArtworkSource(MediaField("/media/car.jpeg"))?.Host == "vi.ramirinko.top",
    "Relative artwork is rooted at the primary site");
var mediaRow = MultiplayerListing.Read(DirectoryData(art with
{
    Cover = MediaField("https://picui.ogmua.cn/s1/2027/01/02/6b37efde1dd5d.webp"),
    CoverSha256 = MediaField("A6FECA1C11B25597E0BF7C615B57575192B15CB1A9991E2BC32D1B20B6951F08"),
    Video = MediaField("https://dl.ramirinko.top/media/movie.MP4")
}))[0];
Check(mediaRow.CoverUri?.Host == "picui.ogmua.cn" && mediaRow.CoverHash == "a6feca1c11b25597e0bf7c615b57575192b15cb1a9991e2bc32d1b20b6951f08" &&
    mediaRow.VideoUri?.Host == "dl.ramirinko.top", "Parse API artwork, hash and optional MP4");
Check((mediaRow with { CoverSha256 = MediaField(true) }).CoverUri is null &&
    (mediaRow with { VideoSha256 = MediaField("abc") }).VideoUri is null, "Malformed hashes disable only their own media");
foreach (var bad in new[] { "https://picui.ogmua.cn/a.mp4", "https://dl.ramirinko.top/test.mov",
    "https://vi.ramirinko.top/a.mp4?q=1", "https://user@vi.ramirinko.top/a.mp4", "http://api.ramirinko.top/a.mp4" })
    Check((mediaRow with { Video = MediaField(bad) }).VideoUri == null, "Reject untrusted MP4");
var cacheRoot = Directory.CreateTempSubdirectory("mp-media-");
LauncherVI.Engine.LauncherPaths.DataDir = cacheRoot.FullName;
try
{
    foreach (bool video in new[] { false, true })
    {
        var uri = video ? mediaRow.VideoUri! : mediaRow.CoverUri!;
        byte[] payload = video ? "0000ftypisom"u8.ToArray() : "RIFF0000WEBP"u8.ToArray();
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
        int mediaRequests = 0;
        LauncherData.Respond = req =>
        {
            Check(req.RequestUri == uri && req.Headers.Authorization == null, "Anonymous media direct link");
            mediaRequests++;
            return payload;
        };
        var stored = Path.Combine(cacheRoot.FullName, "cache", "multiplayer-media", digest + (video ? ".mp4" : ".img"));
        Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(uri, video, default, digest, cacheOnly: true)
            .GetAwaiter().GetResult(), "An isolated snapshot never requests a missing asset");
        Check(mediaRequests == 0, "Cache-only miss without network");
        await MultiplayerMediaClient.FetchAsync(uri, video, default, digest);
        Check(File.ReadAllBytes(stored).SequenceEqual(payload), "Verified bytes saved");
        Check((await MultiplayerMediaClient.FetchAsync(uri, video, default, digest, cacheOnly: true)).SequenceEqual(payload),
            "Isolated snapshot can read a verified local asset");
        Check((await MultiplayerMediaClient.FetchAsync(uri, video, default, digest)).SequenceEqual(payload) && mediaRequests == 1,
            "Matching local hash skips network");
        var damaged = payload.ToArray();
        damaged[video ? 1 : 6] ^= 1;
        File.WriteAllBytes(stored, damaged);
        await MultiplayerMediaClient.FetchAsync(uri, video, default, digest);
        Check(mediaRequests == 2 && File.ReadAllBytes(stored).SequenceEqual(payload), "Corrupt cache repaired");
        Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(uri, video, default, new string('0', 64))
            .GetAwaiter().GetResult(), "Mismatched response rejected");
        Check(!File.Exists(stored.Replace(digest, new string('0', 64))), "Failed digest never stored");
        Expect<OperationCanceledException>(() => MultiplayerMediaClient.FetchAsync(uri, video, new CancellationToken(true), digest)
            .GetAwaiter().GetResult(), "Cancelled cache hit");
        await MultiplayerMediaClient.FetchAsync(uri, video, default);
        Check(mediaRequests == 4, "Missing digest bypasses cache");
    }
}
finally
{
    LauncherVI.Engine.LauncherPaths.DataDir = "";
    cacheRoot.Delete(true);
}
LauncherData.Respond = req =>
{
    Check(req.Headers.Authorization is null && req.RequestUri == art.IconUri, "Static image uses anonymous GET");
    return "0000ftypavif"u8.ToArray();
};
Check((await MultiplayerMediaClient.FetchAsync(art.IconUri!, false, default)).Length == 12,
    "Allow an AVIF signature for subsequent decoder validation");
Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(art.IconUri!, true, default)
    .GetAwaiter().GetResult(), "Image origin cannot be used for video");
LauncherData.Respond = _ =>
{
    var oversizedPng = new byte[6 * 1024 * 1024 + 1];
    new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(oversizedPng, 0);
    return oversizedPng;
};
Expect<InvalidDataException>(() => MultiplayerMediaClient.FetchAsync(art.CoverUri!, false, default)
    .GetAwaiter().GetResult(), "Oversize static artwork rejected");
var promo = (listing with
{
    Cover = MediaField("/posters/sample.png"),
    Trailer = MediaField(new { url = "https://vix.ramirinko.top/promos/ursa.mp4" })
}).Media;
Check(promo.Available && promo.Trailer?.AbsolutePath == "/promos/ursa.mp4" &&
    promo.Poster?.Host == "vi.ramirinko.top", "Poster and trailer are optional public artwork");
Check(!listing.Media.Available, "No preview without a usable directory media source");
Check(listing.OfficialMedia == default, "No official media without a source");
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
    "An explicitly empty background opts out of cover fallback");
Check((officialArt with { Background = MediaField("https://example.org/a.png") }).OfficialMedia.Background is null,
    "Invalid custom background is ignored");
Check(!(listing with { Id = "community" }).Media.Available, "A community server can omit its artwork");
foreach (var value in new object[] { 12, true, new { title = "test" }, "", "//example.org/p.png",
    "http://vi.ramirinko.top/public.png", "https://127.0.0.1/file", "file:///posters/1.png",
    "https://a@vi.ramirinko.top/image", "https://vi.ramirinko.top:8443/a", "https://elsewhere.org/x.mp4",
    "https://vi.ramirinko.top/a#anchor", "/img\\poster", "/file\n.mp4" })
    Check(MultiplayerMedia.Source(MediaField(value)) is null, "Ignore unsupported artwork");
var malformed = listing with { Cover = MediaField(7), Trailer = MediaField(false) };
Check(MultiplayerListing.Read(Wire(new { schemaVersion = 1, servers = new[] { malformed } }))[0] is { IsUrsa: true, Media.Available: false },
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
