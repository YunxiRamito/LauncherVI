using BetterRadio.Quick;
using LauncherVI.Plugins;

internal static class CardChecks
{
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
        check(tick.IsOfflineHeartbeatOf(panel) && !(tick with { Hotkey = new(115, "F4") }).IsOfflineHeartbeatOf(panel)
            && !(tick with { Current = null }).IsOfflineHeartbeatOf(panel) && !(tick with { Notice = "busy" }).IsOfflineHeartbeatOf(panel),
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
        check(!HasLogin(account) && Profile(account) is { AutomationId: "BetterRadio.Account", MenuItems.Count: 0 } &&
            Profile(account).Children.Single().Children.Any(child => child.Text == "Listener"),
            "read-only account displays a nickname without a menu or repeat login action");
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
        check(View(chosen with { Revision = "stale" }).ImageSource == "" &&
            View(chosen with { Preference = new("resume", null) }).ImageSource == "" &&
            View(chosen with { Playlists = [new("2", "Radio", 10, "https://other.invalid/")] }).ImageSource == "",
            "unknown, stale or unsafe artwork falls back to a standard widget");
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
