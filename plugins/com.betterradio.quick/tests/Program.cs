using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterRadio.Quick;
using LauncherVI.Plugins;

int checks = 0;
void Check(bool success, string description)
{
    if (!success) throw new InvalidOperationException(description);
    checks++;
}

var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "plugin.json")),
    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
Check(manifest is { Id: "com.betterradio.quick", ContractVersion: 10 } && manifest.IsLoadable(out _), "valid v10 manifest");
Check(manifest!.Capabilities.SequenceEqual(["window.notify"]), "no file, network or account privileges");
var widget = new Widget();
CardChecks.Run(Check);
await HotkeyChecks.RunAsync(Check);
var idle = new ModBridgeSnapshot { InstalledInSelectedRepo = true, EnabledInSelectedRepo = true,
    InstallId = "id", SelectedRepository = "skuza-oss/vodka", SelectedVersion = "1", BuildId = "test", HealthStatus = "ready" };
Check(Widget.ModeFor(idle, false, false) == "offline", "verified idle permits first login");
Check(Widget.ModeFor(idle, false, true) == "observe", "external process blocks offline mode");
Check(Widget.ModeFor(idle, true, false) == "observe", "game callback outranks a cached idle snapshot");
Check(Widget.ModeFor(new() { IsGameRunning = true }, false, false) == "observe", "ambiguous game is read-only");
Check(BridgeProcess.Connect("relative", "offline") == null, "relative bridge root rejected");
Check(BridgeProcess.Connect(AppContext.BaseDirectory, "offline --other") == null, "no argument injection");
Check(widget.GetWidgets().Single().BuiltInSurfaceOnly && widget is ILaunchHandoffObserver, "private surface and launch handoff");
Check(!widget.TryExecuteCommand("login", null), "no public login");
Check(await widget.PrepareForGameLaunchAsync(default), "nothing to release without helper");
Check(Localizer.Labels.Values.All(v => v.Length == 4 && v.All(t => !string.IsNullOrWhiteSpace(t))), "four languages");
Check(Hotkeys.Parse("F3") == 114 && Hotkeys.Parse("NumPad2") == 98 && "WASDQ".All(c => Hotkeys.Parse(c.ToString()) == 0), "key restrictions");
Check(Radio.Image("https://p6.music.126.net/x.png").Length > 0 &&
    Radio.Image("https://example.invalid/fixture.png") == "" && Radio.Image("http://p6.music.126.net/x") == "" &&
    Radio.Image("https://user@p1.music.126.net/img") == "", "verified HTTPS sources only");

var local = new ModBridgeSnapshot
{
    ModId = Widget.ModId, SelectedRepository = "skuza-oss/vodka", SelectedVersion = "0.9.0.1", BuildId = "universal",
    InstalledInSelectedRepo = true, EnabledInSelectedRepo = true, HealthStatus = "ready", InstallId = "test",
    IsGameRunning = true, GamePid = 3048
};
var target = Target.From(local)!;
Check(Widget.ModeFor(local, true, false) == "attached", "PID-confirmed game may attach");
var now = DateTimeOffset.Parse("2027-01-01T00:00:00Z");
UiNode View(Card card, ModBridgeSnapshot? mod) => WidgetViewBuilder.Build(card, mod, "zh-CN", now);
Check(View(new(), local).Children.Any(n => n.Text.Contains("等待接口")), "no fake online state");
foreach (string health in new[] { "conflict", "disabled", "missing", "ready" })
{
    var mod = new ModBridgeSnapshot { InstalledInSelectedRepo = true, EnabledInSelectedRepo = health != "disabled",
        HealthStatus = health, CanRepair = true, InstallId = "test" };
    var actions = View(new(), mod).Children;
    Check(actions.Any(a => a.Command == "repair") == (health == "missing"), "only missing files permit repair");
}
var status = new Status(target, "running", "loaded", "ready", "available", "r1", "game", "2027-01-01T00:00:00Z", default, null);
Check(status.Label(now) == "ready" && status.Label(now.AddSeconds(16)) == "unknown" && status.Label(now.AddSeconds(-1)) == "unknown", "heartbeat freshness");
Check((status with { RunId = null }).Label(now) == "unknown" && (status with { Station = "starting", Music = "error" }).Label(now) == "error", "run and error priority");

using var mock = new MockClient();
var observer = new RadioSession(mock);
Card observation = await observer.ReadAsync(target, default);
Check(observation.Current == null && observation.Status != null && !observation.CanLogin && mock.AccountReads == 0,
    "observe cannot request accounts even if advertised");
Check((status with { Target = target with { GamePid = null } }).Label(now) != "ready", "never ready without PID");
var session = new RadioSession(mock, "attached");
Card card = await session.ReadAsync(target, default);
Check(card.Current?.AccountId == "00001" && card.Playlists.Single().PlaylistId == "00002", "string IDs and empty middle page");
Check((await session.TickAsync(card, target, default)).Playlists == card.Playlists && mock.AccountReads == 1,
    "heartbeat does not re-fetch account or playlists");
Check(card.CanLogin && card.CanPlay(now) && !card.CanPlay(now.AddMinutes(1)), "capabilities and heartbeat");
Check(View(card, local).Children[0].Children[0].MenuItems.Any(x => x.Command == "switch"), "other account enabled");
const string defaultArt = "https://p1.music.126.net/default.jpg";
const string requestedArt = "https://p2.music.126.net/requested.jpg";
var request = new PlayRequest("p", target, "game", "00001", "r1", "2");
var confirmed = card with
{
    Playlists = [new("1", "First", 10, defaultArt), new("2", "Second", 4, requestedArt)],
    Preference = new("playlist", "1"), ConfirmedPlay = request,
    Status = status with { LastPlay = JsonSerializer.SerializeToElement(new
        { requestId = "p", accountId = "00001", accountRevision = "r1", playlistId = "2", state = "playing" }) }
};
Check(View(confirmed, local).ImageSource == requestedArt && View(confirmed with
    { ConfirmedPlay = request with { RunId = "old" } }, local).ImageSource == defaultArt &&
    View(confirmed with { ConfirmedPlay = null }, local).ImageSource == defaultArt &&
    View(confirmed with { Revision = "stale" }, local).ImageSource == "",
    "cover selection requires matching request, game session and account revision");
foreach (var language in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP" })
{
    var localized = WidgetViewBuilder.Build(confirmed, local, language, now);
    Check(localized.Children.Any(n => n.Variant == UiHeroVariants.Select && n.Text == Localizer.Text(language, "play"))
          && !localized.Children.Any(n => n.AutomationId == "BetterRadio.default")
        && localized.Children[0].Children.Last().Tooltip == Localizer.Text(language, "more"),
        "localized playlist and options menu");
}
foreach (bool elsewhere in new[] { false, true })
{
    var missing = View(card, new ModBridgeSnapshot { ModId = Widget.ModId, InstalledAnywhere = elsewhere });
    Check(missing.Children.Any(n => n.Text == (elsewhere ? "当前版本未安装 Mod" : "未安装 Mod")),
        "distinguish missing on this build from missing everywhere");
    Check(missing.ImageSource == "" && missing.Children[0].Children[0].Text == "" && missing.Children.Last() is
        { Command: "install", AutomationId: "BetterRadio.install", Text: "去创意工坊安装 Mod" },
        "show only the Workshop action even if a previous account is cached");
}
Check(!View(card, local).Children[0].Children[0].MenuItems.Any(x => x.Command == "remove" && x.Argument!.EndsWith("/00001")), "never remove active account");
Check(await session.SelectAsync(card, "default", "", now, default) == "unknown" && mock.PlayCount == 0, "attached mode cannot change defaults");
var offlineSession = new RadioSession(mock, "offline");
var stopped = card with { Mode = "offline", Status = status with { Game = "stopped", Target = target with { GamePid = null } } };
Check(await offlineSession.SelectAsync(stopped, "default", "", now, default) == "next" && mock.PlayCount == 0, "resume preference cannot play");
Check(await offlineSession.SelectAsync(stopped with { Status = status }, "default", "", now, default) == "unknown",
    "prevent default writes when the game starts");
Check(await session.SelectAsync(card, "play", "00002", now, default) == "queued" && mock.PlayCount == 1, "queued is not playing");
Check(await session.SelectAsync(card, "play", "00002", now.AddMinutes(1), default) == "unknown" && mock.PlayCount == 1, "no stale replay");
Check(await session.SetKeyAsync(new(114, "F3"), 116, default) == "unknown", "no in-game setting changes");
mock.StalePage = true;
Check((await session.ReadAsync(target, default)).Current == null, "drop account-mismatched playlist response");

using (var frames = new BetterRadioIpcClient(new MemoryStream("{}\r\n{\"k\":1}\n"u8.ToArray()), Stream.Null))
{
    using var a = await frames.ReadFrameAsync(default);
    using var b = await frames.ReadFrameAsync(default);
    Check(b.RootElement.GetProperty("k").GetInt32() == 1, "multiple frames and CRLF");
}

foreach (var corrupt in new[] { "{\"v\":1,\"v\":1}", "{\"id\":\"wrong\"}", "{", "\uFEFF{}", "[]", "/*bad*/{}", "{\"x\":NaN}", "{\"x\":1,}" })
{
    using var bad = new BetterRadioIpcClient(new MemoryStream(Encoding.UTF8.GetBytes(corrupt + "\n")), Stream.Null);
    Check((await bad.SendAsync("hello", new { })).Error == "DISCONNECTED", "malformed frame");
}
foreach (var broken in new[] { new byte[] { 0xff, 10 }, "{}"u8.ToArray(), new byte[BetterRadioIpcClient.MaxFrameBytes] })
{
    using var bad = new BetterRadioIpcClient(new MemoryStream(broken), Stream.Null);
    Check((await bad.SendAsync("hello", new { })).Error == "DISCONNECTED" && bad.Session == null, "closed on invalid transport");
}

using (var wire = new ScriptedStream(req => new JsonObject { ["v"] = 1, ["id"] = req["id"]!.DeepClone(),
    ["ok"] = true, ["result"] = new JsonObject { ["contract"] = "0.1", ["protocolVersion"] = 1 } }))
using (var old = new BetterRadioIpcClient(wire, wire))
{
    Check((await old.SendAsync("get_account", new { })).Error == "NOT_READY", "hello first");
    Check((await old.SendAsync("hello", new { })).Error == "UNSUPPORTED_VERSION" && old.Session == null, "reject 0.1");
}

if (args.Length == 1)
{
    // The author package is data only. Never extract or invoke its scripts.
    using var archive = ZipFile.OpenRead(args[0]);
    using var source = archive.GetEntry("examples.json")!.Open();
    var scenes = JsonNode.Parse(source)!.AsObject();
    var ids = new HashSet<string>();
    var methods = new HashSet<string>();
    foreach (var (name, exchanges) in scenes)
    {
        var map = new Dictionary<string, string>();
        JsonNode? exchange = null;
        using var wire = new ScriptedStream(request =>
        {
            string generated = (string)request["id"]!;
            Check(Guid.TryParseExact(generated, "D", out _) && ids.Add(generated), "unique request UUID");
            var expected = exchange!["request"]!.DeepClone();
            map.Add((string)expected["id"]!, generated);
            expected["id"] = generated;
            Check(JsonNode.DeepEquals(expected, request), "request matches fixture");
            var response = exchange["response"]!.DeepClone();
            response["id"] = generated;
            if (response["result"]?["lastPlay"] is JsonNode receipt)
                receipt["requestId"] = map[(string)receipt["requestId"]!];
            return response;
        });
        using var adapter = new BetterRadioIpcClient(wire, wire, name is "first_login" or "cancel_race" ? "offline" : "attached");
        PlayRequest? pending = null;
        foreach (var pair in exchanges!.AsArray())
        {
            exchange = pair;
            string method = (string)pair!["request"]!["method"]!;
            methods.Add(method);
            var parameters = pair["request"]!["params"]!;
            var response = await adapter.SendAsync(method, parameters);
            Check(response.Ok == (bool)pair["response"]!["ok"]!, method + " result");
            if (!response.Ok)
            {
                Check(response.Error == (string)pair["response"]!["error"]!["code"]!, "error code");
                continue;
            }
            if (method == "hello") Check(adapter.Session!.CanLogin("login"), "negotiation");
            if (method == "get_vip") Check(Radio.Image(response.Result.Text("badgeUrl")) == "", "reject fixture host");
            if (method == "play_playlist")
                pending = new(response.Id, parameters["target"]!.Deserialize<Target>(Radio.Json)!, (string)parameters["runId"]!,
                    (string)parameters["accountId"]!, (string)parameters["accountRevision"]!, (string)parameters["playlistId"]!);
            if (method != "get_status") continue;
            var snapshot = response.Result.Deserialize<Status>(Radio.Json)!;
            if (pending != null && snapshot.LastPlay.ValueKind == JsonValueKind.Object)
            {
                Check(snapshot.Receipt(pending) == snapshot.LastPlay.Text("state"), "match exact lastPlay");
                Check(snapshot.Receipt(pending with { RunId = "other" }) == "unconfirmed", "discard prior run");
            }
            if (name == "degraded") Check(snapshot.Label(now) != "ready", "degraded state");
        }
    }
    // Exercise the widget's actual polling, retry and cancel decisions against the authored scenes.
    foreach (var (scene, start, end, cancel, outcome) in new[]
    {
        ("first_login", 3, 9, false, ""), ("cancel_race", 2, 3, true, "cancelled"),
        ("cancel_race", 4, 5, false, "qrExpired"), ("cancel_race", 6, 7, true, "")
    })
    {
        var rows = scenes[scene]!.AsArray();
        int index = 0;
        using var scripted = new ScriptedStream(req =>
        {
            var pair = rows[index]!;
            Check((string)pair["request"]!["method"]! == (string)req["method"]!, "login method");
            if (index != 0) Check(JsonNode.DeepEquals(pair["request"]!["params"], req["params"]), "login action and revision");
            index = index == 0 ? start : index + 1;
            var result = pair["response"]!.DeepClone();
            result["id"] = req["id"]!.DeepClone();
            return result;
        });
        using var connection = new BetterRadioIpcClient(scripted, scripted, "offline");
        await connection.SendAsync("hello", new { client = "LauncherVI", clientVersion = "dev", contract = "0.2" });
        var dialogs = new DialogMock(cancel);
        var loginCard = new Card { Session = connection.Session, Revision = scene == "first_login" ? "r0" : "x0",
            AccountState = "signed_out" };
        string label = await widget.LoginAsync(loginCard, new(connection, "offline"), dialogs, default,
            (delay, ct) => { Check(delay == 2000, "engine poll interval"); return Task.CompletedTask; });
        Check(label == outcome && index == end + 1 && dialogs.Rendered, "login terminal state");
        if (scene == "first_login") Check(dialogs.Retries == 1, "explicit retry only");
    }
    Check(scenes.Count == 5 && methods.Count == 17 && ids.Count == 56, "full draft coverage");
    Console.WriteLine("Author fixtures passed: 5 sessions, 56 exchanges, 17 methods.");
}
if (args is ["--bridge", var root])
{
    foreach (string mode in new[] { "observe", "attached", "offline" })
    {
        using var connection = BridgeProcess.Connect(root, mode, out var failure)
            ?? throw new InvalidOperationException(failure);
        var radio = new RadioSession(connection, mode);
        var snapshot = await radio.ReadAsync(target with { GamePid = null }, default);
        Check(snapshot.Status != null && snapshot.Mode == mode && snapshot.Session?.Has("get_status") == true, "real status");
        Check(BridgeProcess.Connect(root, mode) == null, "no concurrent helper");
        if (mode == "offline")
        {
            Check(snapshot.Status!.ProfileState == "available" && snapshot.Revision.Length > 0, "readable profile");
            Check(snapshot.CanLogin == (snapshot.AccountState == "signed_out"), "first sign-in only");
            Check(snapshot.Has("get_hotkey") && snapshot.Has("set_hotkey") &&
                snapshot.Hotkey is { } key && Hotkeys.Parse(key.Label) == key.Vk, "offline panel key read");
            Console.WriteLine($"Account available: {snapshot.Current != null}, accepted avatar: {Radio.Image(snapshot.Current?.AvatarUrl).Length > 0}");
            Check(snapshot.Has("get_default_playlist") && snapshot.Has("set_default_playlist") &&
                snapshot.Has("get_playlists") && snapshot.Has("get_vip") && !snapshot.Has("play_playlist"),
                "offline library methods");
            if (snapshot.Current != null)
            {
                Console.WriteLine($"Playlists: {snapshot.Playlists.Length}, accepted covers: {snapshot.Playlists.Count(p => Radio.Image(p.CoverUrl).Length > 0)}, " +
                    $"preference: {snapshot.Preference?.Mode}, VIP reply: {snapshot.Vip != null}, " +
                    $"badge URL accepted: {Radio.Image(snapshot.Vip?.BadgeUrl).Length > 0}, expiry parsed: {Radio.Time(snapshot.Vip?.ExpiresAt) != null}");
                Check(snapshot.Preference != null, "account preference readable");
            }
        }
        else
        {
            Check(!snapshot.CanLogin && !snapshot.Has("login_qr") && !snapshot.Has("get_hotkey") &&
                !snapshot.Has("set_hotkey") && snapshot.Hotkey == null &&
                !snapshot.Has("get_vip") && !snapshot.Has("set_default_playlist"), "no offline operations");
            Check(snapshot.Has("get_account") == (mode == "attached") &&
                snapshot.Has("get_playlists") == (mode == "attached") &&
                snapshot.Has("play_playlist") == (mode == "attached"), "attached and observe capabilities");
            Check(snapshot.Current == null && !snapshot.CanPlay(DateTimeOffset.UtcNow), "no game PID, no attached data");
        }
        var lifetime = (IBridgeLifetime)connection;
        Check(await lifetime.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(3)), "clean EOF handoff");
        Check(await lifetime.ReleaseAsync(), "idempotent shutdown");
        Console.WriteLine($"Helper {mode} handshake and shutdown passed.");
    }
}
Console.WriteLine($"Better Radio checks passed: {checks}.");

sealed class ScriptedStream(Func<JsonNode, JsonNode> respond) : MemoryStream
{
    private MemoryStream _response = new();
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        var bytes = ToArray();
        if (bytes.Length == 0 || bytes[^1] != 10) throw new InvalidDataException();
        var reply = respond(JsonNode.Parse(bytes)!);
        _response = new MemoryStream(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
        SetLength(0);
        return Task.CompletedTask;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _response.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], cancellationToken);
}

sealed class MockClient : IBetterRadioClient
{
    public bool StalePage;
    public int PlayCount;
    public int AccountReads;
    public Capabilities? Session { get; private set; }
    public void Dispose() => Session = null;

    public Task<Reply> SendAsync(string method, object parameters, CancellationToken cancellation = default)
    {
        var p = JsonSerializer.SerializeToElement(parameters, Radio.Json);
        object value;
        switch (method)
        {
            case "hello":
                value = Session = new("test", ["hello", "get_status", "get_account", "list_accounts", "login_qr",
                    "poll_login", "cancel_login", "get_playlists", "play_playlist", "get_default_playlist",
                    "set_default_playlist", "switch_account", "remove_account"], ["login", "add"]);
                break;
            case "get_status":
                value = new { target = p.GetProperty("target"), game = "running", station = "loaded", music = "ready",
                    profileState = "available", accountRevision = "r1", runId = "game", observedAt = "2027-01-01T00:00:00Z" };
                break;
            case "get_account":
                AccountReads++;
                value = new { accountRevision = "r1", state = "ready", account = new Account("00001", "A", null) };
                break;
            case "list_accounts":
                value = new { accountRevision = "r1", activeAccountId = "00001",
                    accounts = new[] { new Account("00001", "A", null), new Account("00003", "B", null, true) } };
                break;
            case "get_playlists":
                bool first = p.GetProperty("cursor").ValueKind == JsonValueKind.Null;
                value = new { accountId = "00001", accountRevision = StalePage ? "r0" : "r1",
                    items = first ? Array.Empty<Playlist>() : [new Playlist("00002", "Test", 1)], nextCursor = first ? "2" : null };
                break;
            case "get_default_playlist":
            case "set_default_playlist":
                if (method == "set_default_playlist" && p.Text("expectedPreferenceRevision") != "s1") throw new InvalidDataException();
                value = new { accountId = "00001", accountRevision = "r1", preferenceRevision = "s1", preference = new Preference("resume", null) };
                break;
            case "play_playlist":
                PlayCount++;
                value = new { accountId = "00001", accountRevision = "r1", runId = "game", playlistId = "00002", state = "queued" };
                break;
            default: throw new NotSupportedException(method);
        }
        return Task.FromResult(new Reply(Guid.NewGuid().ToString(), JsonSerializer.SerializeToElement(value, Radio.Json)));
    }
}

sealed class DialogMock(bool cancel) : IPluginDialogService, IPluginQrDialog
{
    public bool Rendered;
    public int Retries;
    // The authored race starts after login_qr has returned a QR, not before the dialog opens.
    public CancellationToken Cancelled => new(cancel && Rendered);
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive = false)
    {
        Retries++;
        return Task.FromResult(true);
    }
    public Task<string?> PickHotkeyAsync(string title, string currentKey, string? defaultKey = "F3", string? hint = null)
        => throw new NotSupportedException();
    public Task<IPluginQrDialog?> ShowQrDialogAsync(string title, string subtitle, string? initialStatus = null,
        CancellationToken cancellation = default) => Task.FromResult<IPluginQrDialog?>(this);
    public void SetQrImage(byte[] pngBytes) => throw new NotSupportedException();
    public void SetQrText(string payload) => throw new NotSupportedException();
    public bool SetQrRows(IReadOnlyList<string> qrRows) =>
        Rendered = qrRows.Count == 29 && qrRows.All(r => r.Length == qrRows.Count && r.All(c => c is '0' or '1'));
    public void SetStatus(string status, bool isError = false) { }
    public void Close() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
