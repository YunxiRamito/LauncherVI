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
        check(!HasLogin(account) && View(account).Children.Any(n => n.Kind == UiNodeKindName.Row &&
            n.AutomationId == "BetterRadio.Account" && n.Children.Any(child => child.Text == "Listener")),
            "read-only account displays a nickname without a menu or repeat login action");
        foreach (string key in new[] { "helperMissing", "helperInvalid", "helperUnavailable", "handoff" })
        {
            var disconnected = View(new() { Notice = key });
            check(disconnected.Children.Any(n => n.Text == Localizer.Text("zh-CN", key)) &&
                disconnected.Children[1].Children[0].Text.Contains("Mod 已安装"),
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
