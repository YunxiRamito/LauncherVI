using BetterRadio.Quick;
using LauncherVI.Plugins;

internal static class CardChecks
{
    private sealed class UnselectedStation(Card card) : IBetterRadioClient
    {
        public Capabilities? Session => card.Session;
        public void Dispose() { }
        public Task<Reply> SendAsync(string method, object parameters, CancellationToken cancellation = default)
            => Task.FromResult(method switch
            {
                "play_playlist" => Reply.Failure("STATION_NOT_READY", "denied"),
                "get_status" => new Reply("tick", System.Text.Json.JsonSerializer.SerializeToElement(card.Status, Radio.Json)),
                _ => throw new InvalidOperationException(method)
            });
    }

    internal static void Run(Action<bool, string> check)
    {
        var local = new ModBridgeSnapshot
        {
            ModId = Widget.ModId, SelectedRepository = "skuza-oss/vodka", SelectedVersion = "0.9.0.1",
            BuildId = "universal", InstalledInSelectedRepo = true, EnabledInSelectedRepo = true,
            HealthStatus = "ready", InstallId = "card-test"
        };
        var target = Target.From(local)!;
        var now = DateTimeOffset.Parse("2027-01-01T00:00:00Z");
        var status = new Status(target, "stopped", "not_running", "stopped", "available",
            "r1", null, "2027-01-01T00:00:00Z", default, null);
        var offline = new Card
        {
            Mode = "offline", Revision = "r1", Status = status, AccountState = "signed_out",
            Session = new("helper", ["hello", "get_status", "get_account", "login_qr", "poll_login", "cancel_login"], ["login"])
        };
        UiNode View(Card card) => WidgetViewBuilder.Build(card, local, "zh-CN", now);
        bool HasLogin(Card card) => View(card).Children.Any(n =>
            n is { AutomationId: "BetterRadio.login", Command: "login" } && n.Argument == card.Key + "/");

        check(HasLogin(offline), "signed-out offline profile can request QR sign-in");
        check(!HasLogin(offline with { AccountState = "expired" }), "never overwrite an expired account");
        check(!HasLogin(offline with { AccountState = "unknown" }), "unknown does not imply signed out");
        check(!HasLogin(offline with { Status = status with { ProfileState = "busy" } }), "busy profile blocks sign-in");
        check(!HasLogin(offline with { Revision = "r0" }), "old account revision blocks sign-in");
        check(!HasLogin(offline with { Mode = "observe" }), "observers cannot render account commands");
        check(!HasLogin(offline with { Status = status with { Target = target with { InstallId = "other" } } }),
            "do not reuse an account card from a different install");
        var running = new ModBridgeSnapshot
        {
            ModId = local.ModId, SelectedRepository = local.SelectedRepository, SelectedVersion = local.SelectedVersion,
            BuildId = local.BuildId, InstalledInSelectedRepo = true, EnabledInSelectedRepo = true, HealthStatus = "ready",
            InstallId = local.InstallId, IsGameRunning = true
        };
        check(!WidgetViewBuilder.Build(offline, running, "zh-CN", now).Children.Any(n => n.Command == "login"),
            "offline action disappears on game launch even before PID resolution");

        var account = offline with { Current = new("1", "Listener", null), AccountState = "ready" };
        var panel = account with
        {
            Hotkey = new(114, "F3"),
            Session = new("helper", ["hello", "get_status", "get_account", "get_hotkey", "set_hotkey"], [])
        };
        bool HasKey(Card card, ModBridgeSnapshot mod) => WidgetViewBuilder.Build(card, mod, "zh-CN", now)
            .Children[0].Children.Last().MenuItems.Any(n => n is { Command: "key", BadgeText: "F3" }
                && n.Argument == card.Key + "/");
        check(HasKey(panel, local) && HasKey(panel with { Current = null, AccountState = "signed_out" }, local),
            "offline key is independent of sign-in");
        var tick = panel with { Status = status with { ObservedAt = "2027-01-01T00:00:05Z" } };
        check(tick.IsHeartbeatOf(panel, now) && !(tick with { Hotkey = new(115, "F4") }).IsHeartbeatOf(panel, now)
            && !(tick with { Current = null }).IsHeartbeatOf(panel, now) && !(tick with { Notice = "busy" }).IsHeartbeatOf(panel, now),
            "only a heartbeat may skip rebuilding the offline avatar");
        check(!HasKey(panel, running) && !HasKey(panel with { Mode = "attached" }, local) &&
            !HasKey(panel with { Status = status with { Target = target with { InstallId = "other" } } }, local) &&
            !HasKey(panel with { Session = new("helper", ["get_hotkey"], []) }, local),
            "hide edit on game launch, new target or missing write capability");
        UiNode Profile(Card state) => View(state).Children[0].Children[0];
        UiNode Avatar(string? url) => Profile(account with { Current = new("1", "Listener", url) })
            .Children.Single().Children.Single(n => n.Kind == UiNodeKindName.Avatar);
        const string thumbnail = "https://p1.music.126.net/sample.jpg?param=128y128";
        check(Avatar(thumbnail).ImageSource == thumbnail && Avatar(null).FallbackText == "L" &&
            Avatar("https://p1.music.126.net.example.org/image").ImageSource == "" &&
            Avatar("https://p1.music.126.net:444/image").ImageSource == "", "avatar thumbnail or initial fallback");
        check(!HasLogin(account) && Profile(account).MenuItems is
            [{ Text: "Listener", SecondaryCommand: "", SecondaryGlyph: "\uE74D", Command: "" },
             { IsDivider: true }, { Glyph: "\uE710", Text: "登录账号", IsDisabled: true, Command: "" }],
            "read-only account shows the profile and unavailable actions without dispatching a login or removal");
        var multi = account with { Session = new("helper",
            ["get_account", "login_qr", "poll_login", "cancel_login", "list_accounts", "switch_account", "remove_account"], ["add"]),
            Accounts = [account.Current!, new("2", "Other", thumbnail, true)] };
        check(Profile(multi).MenuItems is
            [{ SecondaryCommand: "" }, { Command: "switch", SecondaryCommand: "remove" } other,
             { IsDivider: true }, { Command: "login", IsDisabled: false }] &&
             other.SecondaryArgument == multi.Key + "/2", "secondary removal is scoped to an inactive account");
        check(View(panel).Children[0].Children.Last().MenuItems.Select(i => i.Command)
            .SequenceEqual(["key", "refresh", "manage", "about"]) && View(panel).ImageSource == "",
            "overflow keeps all commands without invented artwork");
        static IEnumerable<UiNode> Visible(UiNode node) =>
            node.Children.SelectMany(Visible).Prepend(node);
        check(!Visible(View(panel)).Any(n => n.Command == "key" || n.Text == "F3" || n.Detail == "F3" ||
            n.Kind == UiNodeKindName.Select || n.Variant == UiHeroVariants.Glass),
            "hotkey belongs only in the overflow menu, no substitute for a missing playlist selector");
        var chosen = panel with { Playlists = [new("2", "Radio", 10, thumbnail)], Preference = new("playlist", "2"),
            Session = new("helper", ["get_account", "get_playlists", "set_default_playlist"], []) };
        check(View(chosen).ImageSource == thumbnail && View(chosen).Children.Last().MenuItems.Last().ImageSource == thumbnail &&
            View(chosen).Height > View(panel).Height,
            "use the default playlist cover on the card and list");
        var large = chosen with { Playlists = Enumerable.Range(1, 1000)
            .Select(n => new Playlist(n.ToString(), $"List {n}", n)).ToArray(), Preference = new("playlist", "1000") };
        var library = chosen with { Playlists = Enumerable.Range(1, 50)
            .Select(n => new Playlist(n.ToString(), $"List {n}", n, thumbnail)).ToArray(), Preference = new("resume", null) };
        check(View(library).Children.Any(n => n.AutomationId == "BetterRadio.library" && n.Text.Contains("50")) &&
            View(library).Children.Last() is { Children.Count: 0, ImageSource: "" } &&
            View(library).ImageSource == "" && View(library).Children.Last().MenuItems.Count == 51,
            "resume shows count and full menu without an arbitrary cover or gallery");
        check(View(chosen).Children.Last() is { Children.Count: 0, ImageSource: thumbnail, Detail: "Radio" } &&
            View(chosen with { Preference = new("playlist", "missing") }).Children.Last().ImageSource == "",
            "only the selected playlist has an inline thumbnail, unavailable selection has none");
        UiNode Picker(Card state, int page) =>
            WidgetViewBuilder.Build(state, local, "zh-CN", now, playlistPage: page).Children.Single(n => n.Kind == UiNodeKindName.Select);
        var exact = Picker(large with { Playlists = large.Playlists[..255] }, 0);
        check(exact.MenuItems.Count == 256 && exact.MenuItems.All(i => i.Command == "default"),
            "255 playlists and resume fit without page controls");
        int page = 0;
        var visited = new List<string>();
        var beat = large with { Status = tick.Status };
        while (true)
        {
            var picker = Picker(beat, page);
            check(picker.MenuItems.Count <= 256 && picker.Detail == "List 1000", "selector respects host limit and keeps selection");
            visited.AddRange(picker.MenuItems.Where(i => i.Command == "default" && i.Text.StartsWith("List ")).Select(i => i.Text));
            var next = picker.MenuItems.SingleOrDefault(i => i.Command == "playlistPage" && i.Text == "下一页");
            if (next == null) break;
            if (!WidgetViewBuilder.TryMovePage(beat, next.Argument, ref page)) throw new Exception("Cannot advance playlist page");
            check(!WidgetViewBuilder.TryMovePage(beat, next.Argument, ref page), "stale next click rejected");
        }
        var last = Picker(large, page);
        check(visited.SequenceEqual(large.Playlists.Select(p => p.Name)) && last.MenuItems.Last().IsChecked &&
            last.MenuItems.Last().Argument == WidgetViewBuilder.PlaylistPrefix(large, page) + "1000",
            "all playlists selectable and checked across heartbeat and page changes");
        var back = last.MenuItems.Single(i => i.Command == "playlistPage");
        int prior = page;
        check(!WidgetViewBuilder.TryMovePage(new Card { Playlists = large.Playlists }, back.Argument, ref page)
            && WidgetViewBuilder.TryMovePage(large, back.Argument, ref page) && page == prior - 1,
            "navigation requires the same account snapshot and never uses a default or playback command");
        var active = new ModBridgeSnapshot { SelectedRepository = local.SelectedRepository, SelectedVersion = local.SelectedVersion,
            BuildId = local.BuildId, InstalledInSelectedRepo = true, EnabledInSelectedRepo = true, HealthStatus = "ready",
            InstallId = local.InstallId, IsGameRunning = true, GamePid = 123 };
        var live = large with { Mode = "attached", Session = new("game", ["get_account", "get_playlists", "play_playlist"], []),
            Status = status with { Target = Target.From(active)!, Game = "running", RunId = "run", Station = "loaded", Music = "ready" } };
        var liveTick = live with { Status = live.Status! with { ObservedAt = "2027-01-01T00:00:05Z" } };
        check(liveTick.IsHeartbeatOf(live, now.AddSeconds(5)) && !liveTick.IsHeartbeatOf(live, now.AddSeconds(21)) &&
            !(liveTick with { Notice = "playing" }).IsHeartbeatOf(live, now.AddSeconds(5)),
            "keep attached playlist searches across healthy ticks, refresh for changed receipt or lost connection");
        var play = WidgetViewBuilder.Build(live, active, "en-US", now, playlistPage: prior).Children.Single(n => n.Kind == UiNodeKindName.Select);
        check(play.MenuItems.First() is { Command: "playlistPage", Text: "Previous page" }
            && play.MenuItems.Last() is { Command: "play", SecondaryCommand: "shuffle" } song
            && song.Argument == song.SecondaryArgument && song.Argument == WidgetViewBuilder.PlaylistPrefix(live, prior) + "1000",
            "last attached playlist supports both play modes, navigation is separate");
        var station = live with { Session = new("game", ["get_status", "play_playlist"], []),
            Status = live.Status! with { LastPlay = System.Text.Json.JsonSerializer.SerializeToElement<object?>(null) } };
        using var peer = new UnselectedStation(station);
        var radio = new RadioSession(peer, "attached");
        var notice = radio.SelectAsync(station, "play", "1", now, default).GetAwaiter().GetResult();
        var after = radio.TickAsync(station with { Notice = notice }, station.Status!.Target, default).GetAwaiter().GetResult();
        check(notice == "selectStation" && radio.LastRequest == null && after.Notice == notice && after.ConfirmedPlay == null,
            "an unselected station rejects requests without leaving a pending playback receipt");
        foreach (string language in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP" })
            check(WidgetViewBuilder.Build(after, active, language, now).Children.Last().Text == Localizer.Text(language, "selectStation"),
                $"show the station selection hint in {language}");
        check(View(chosen with { Revision = "stale" }).ImageSource == "" &&
            View(chosen with { Preference = new("resume", null) }).ImageSource == "" &&
            View(chosen with { Playlists = [new("2", "Radio", 10, "https://other.invalid/")] }).ImageSource == "",
            "unknown, stale or unsafe artwork falls back to a standard widget");
        var noImage = account with { Vip = new("vip", null, "2027-01-03T12:00:00Z", false) };
        check(Profile(noImage).MenuItems.First() is { Text: "Listener", BadgeImageSource: WidgetViewBuilder.VipIcon } info &&
            info.Detail.EndsWith(" 到期") && Radio.Image(info.BadgeImageSource).Length > 0 &&
            Visible(Profile(noImage)).Any(n => n.Kind == UiNodeKindName.Badge && n.ImageSource == info.BadgeImageSource) &&
            Profile(noImage with { Vip = noImage.Vip! with { Stale = true } }).MenuItems.First().BadgeImageSource == "",
            "valid ordinary VIP uses the official non-level icon in both locations, stale membership gets no icon");
        bool HasBadge(Vip vip) => Profile(account with { Vip = vip }).Children.Single().Children
            .Any(n => n.Variant == UiHeroVariants.Vip && n.ImageSource == thumbnail);
        check(HasBadge(new("vip", thumbnail, null, false)) && !HasBadge(new("vip", null, null, false))
            && !HasBadge(new("vip", thumbnail, null, true)) && !HasBadge(new("svip", thumbnail, "2025-01-01T00:00:00Z", false)),
            "official membership image only with fresh data");
        foreach (string key in new[] { "helperMissing", "helperInvalid", "helperUnavailable", "handoff" })
        {
            var disconnected = View(new() { Notice = key });
            check(disconnected.Children.Any(n => n.Text == Localizer.Text("zh-CN", key)) &&
                disconnected.Children.Any(n => n.Text.Contains("Mod 已安装")),
                $"show local install state alongside {key}");
        }

        var inaccessible = offline with { Status = status with
            { ProfileState = "unknown", AccountRevision = null, Game = "unknown", Music = "unknown", Station = "unknown" } };
        check(!HasLogin(inaccessible) && View(inaccessible).Children.Any(n => n.Text.Contains("目录权限")),
            "inaccessible profile reports a permissions hint and no sign-in action");
        var attached = new Card { Mode = "attached", Status = inaccessible.Status, Session = new("game", ["hello", "get_status"], []) };
        check(!HasLogin(attached) && View(attached).Children.Any(n => n.Text == Localizer.Text("zh-CN", "gameOnly")),
            "read-only attached service directs players to the game without a profile access warning");
    }
}
