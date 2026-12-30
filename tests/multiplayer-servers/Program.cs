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
    $"{maxDomain}:65535", MultiplayerServer.Ursa.Address })
    Check(MultiplayerServer.IsValidAddress(address), $"Rejected valid address {address}");

foreach (string? address in new string?[] { null, "", ":1", "x", "x:", "x:0", "x:65536", "x:-3", "x:+1",
    "x:080", "x:1:2", "a..b:1", ".a:2", "b.:3", "a-:1", "-a:1", "127.1:1234", "127.0.0.256:1", "0x7f000001:2",
    "join.example:3000/path", "sixm://join/example.org:30120", "user@host:1", "host:1?token=value",
    "example:1 ", " example:1", "ex ample:1", "a:1\n", "a:1\0", "a:1;test", "a:１", "a_b:1",
    $"{longLabel}a.org:1", $"{maxDomain}b:1" })
    Check(!MultiplayerServer.IsValidAddress(address), $"Unexpectedly accepted {address}");

Check(MultiplayerServer.ValidName("和朋友一起玩"), "Localized server name");
Check(MultiplayerServer.ValidName(new string('x', 48)), "Maximum name length");
foreach (var name in new string?[] { null, "", "  ", "name\n", "room\u202e", "room\u200d", new string('x', 49) })
    Check(!MultiplayerServer.ValidName(name), "Invalid or misleading name");
Check(MultiplayerServer.SupportsRepository("SKUZA-OSS/VODKA") &&
    MultiplayerServer.SupportsRepository("recompdev/tequila") &&
    MultiplayerServer.SupportsRepository("TrustNo1/Darner"), "Supported repository identities");
Check(!MultiplayerServer.SupportsRepository("fork/vodka") && !MultiplayerServer.SupportsRepository(null),
    "Unrecognized repositories");

var initial = MultiplayerCatalog.Default;
const string first = "play.example.org:30120", second = "second.example.org:30121";
Check(initial.Current == MultiplayerServer.Ursa && initial.LastLaunch is null, "Official default");
Check(initial.RemoveCurrent() == initial, "Official server cannot be removed");
Expect<ArgumentException>(() => initial.Add("Bad", "host:99999"), "Rejected invalid favorite endpoint");
Expect<ArgumentException>(() => initial.Add("bad\tname", first), "Rejected invalid favorite name");

var favorites = initial.Add("好友服", first).Add("Second", second) with { LastLaunch = second };
Check(favorites.Current.Address == second && !favorites.Current.IsOfficial && initial.Servers.Length == 1,
    "Adding a favorite selects it without changing previous snapshot");
var selected = favorites.Add("Changed", first.ToUpperInvariant());
Check(selected.Servers.Length == 3 && selected.Current.Name == "好友服" && selected.Current.Address == first,
    "Case-insensitive reselection without duplicate or rename");
var removed = selected.RemoveCurrent();
Check(removed.Servers.Length == 2 && removed.Current.IsOfficial && removed.LastLaunch == second,
    "Remove active favorite and preserve unrelated history");
Check(favorites.RemoveCurrent().LastLaunch is null, "Remove history of deleted favorite");
Check((favorites with { Selected = "deleted.example:30120" }).Current == MultiplayerServer.Ursa, "Stale selection");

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

    Check(MultiplayerCatalog.Read(path).Current == MultiplayerServer.Ursa && !File.Exists(path),
        "First use does not create a file");
    var restored = Load(JsonSerializer.Serialize(selected));
    Check(restored.Current == selected.Current && restored.LastLaunch == second &&
        restored.Servers.SequenceEqual(selected.Servers), "Favorite and history round trip");

    var tampered = new MultiplayerCatalog(
        [new("Fake", MultiplayerServer.Ursa.Address, false), new("Ursa", first, true),
         new("Duplicate", first.ToUpperInvariant(), true), null!, new("Invalid", "bad:0", true),
         new("Hidden\u202e", second, true)], first, second);
    var trusted = Load(JsonSerializer.Serialize(tampered));
    Check(trusted.Servers.Length == 2 && trusted.Servers.Single(s => s.IsOfficial) == MultiplayerServer.Ursa,
        "Only the built-in endpoint is official");
    Check(!trusted.Current.IsOfficial && trusted.Current.Address == first && trusted.LastLaunch is null,
        "Forged official flag ignored and invalid history removed");
    var fallback = Load("""{"Servers":[],"Selected":null,"LastLaunch":"unknown:1"}""");
    Check(fallback.Current == MultiplayerServer.Ursa && fallback.LastLaunch is null, "Unknown saved selection");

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
Console.WriteLine($"Multiplayer server checks passed: {checks}");
