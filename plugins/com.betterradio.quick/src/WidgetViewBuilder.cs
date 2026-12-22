using System.Globalization;
using LauncherVI.Plugins;
using static LauncherVI.Plugins.UiNodeKindName;

namespace BetterRadio.Quick;

internal static class WidgetViewBuilder
{
    internal static UiNode Build(Card card, ModBridgeSnapshot? mod, string language, DateTimeOffset now, bool repairing = false)
    {
        string T(string key) => Localizer.Text(language, key);
        string Arg(string id = "") => card.Key + "/" + id;
        var head = new UiNode
        {
            Kind = Row, Spacing = 6, Children =
            {
                new() { Kind = Icon, Glyph = "\uE8D6", Tone = "accent" },
                new() { Kind = Text, Text = "Better Radio", Weight = "semibold" }
            }
        };
        if (mod is { InstalledInSelectedRepo: true, EnabledInSelectedRepo: true } && card.Hotkey != null)
            head.Children.Add(new() { Kind = Badge, Text = card.Hotkey.Label, Variant = UiBadgeVariants.Hotkey,
                Command = card.Has("set_hotkey") ? "key" : "", Argument = Arg(), Tooltip = T("key") });
        head.Children.Add(new() { Kind = Button, Glyph = "\uE72C", Command = "refresh", Tooltip = T("refresh") });

        var root = new UiNode { Kind = Stack, Spacing = 6, Children = { head } };
        var row = new UiNode { Kind = Row, Spacing = 6, AutomationId = "BetterRadio.Status" };
        root.Children.Add(row);
        string status = card.Status?.Label(now) ?? (card.Session == null ? "waiting" : "unknown");
        string? action = null;
        if (mod is null || mod.HealthStatus == "conflict") status = mod == null ? "unknown" : "conflict";
        else if (!mod.InstalledInSelectedRepo)
        {
            row.Children.Add(new() { Kind = Text, Text = T(mod.InstalledAnywhere ? "elsewhere" : "absent"),
                FontSize = 12, Tone = "muted" });
            root.Children.Add(new() { Kind = Button, Text = T("install"), Command = "install",
                Variant = UiButtonVariants.Accent, AutomationId = "BetterRadio.install" });
            return root;
        }
        else if (!mod.EnabledInSelectedRepo) (status, action) = ("disabled", "manage");
        else if (mod.HealthStatus == "missing")
        {
            status = mod.Busy || repairing ? "busy" : !mod.CanRepair ? "unavailable" : "missing";
            if (status == "missing") action = "repair";
        }
        row.Children.Add(new() { Kind = Text, Text = T("status") + " · " + T(status), FontSize = 12,
            Tone = status is "error" or "conflict" or "missing" ? "danger" : "muted" });
        if (action != null)
            row.Children.Add(new() { Kind = Button, Text = T(action), Command = action, Argument = mod?.InstallId,
                Variant = UiButtonVariants.Accent, AutomationId = "BetterRadio." + action });
        else if (!string.IsNullOrEmpty(mod?.InstalledVersion))
            row.Children.Add(new() { Kind = Badge, Text = "v" + mod.InstalledVersion.TrimStart('v', 'V') });

        if (card.Notice.Length != 0)
            root.Children.Add(new() { Kind = Text, Text = T(card.Notice), FontSize = 12 });
        if (card.Session == null || card.Revision.Length == 0) return root;

        var account = card.Current;
        var menu = new UiNode { Kind = MenuButton, AutomationId = "BetterRadio.Account" };
        if (account != null)
        {
            var trigger = new UiNode { Kind = Row, Spacing = 6, Children =
            {
                new() { Kind = Avatar, Width = 32, Height = 32, ImageSource = Radio.Image(account.AvatarUrl),
                    FallbackText = StringInfo.GetNextTextElement(account.Nickname) },
                new() { Kind = Text, Text = account.Nickname, Weight = "semibold" }
            }};
            if (card.Vip is { Stale: false, Type: "vip" or "svip" } vip)
            {
                DateTimeOffset? expiry = Radio.Time(vip.ExpiresAt);
                if (expiry == null || expiry > now)
                    trigger.Children.Add(new() { Kind = Badge, Variant = vip.Type == "svip"
                            ? UiBadgeVariants.VipSvip : UiBadgeVariants.VipCvip,
                        Text = vip.Type.ToUpperInvariant(), ImageSource = Radio.Image(vip.BadgeUrl),
                        Tooltip = expiry is null ? "" : T("expires") + " " + expiry.Value.ToLocalTime().ToString("yyyy-MM-dd") });
            }
            trigger.Children.Add(new() { Kind = Icon, Glyph = "\uE70D" });
            menu.Children.Add(trigger);
            if (card.Has("logout"))
                menu.MenuItems.Add(new() { Text = T("logout"), Command = "logout", Argument = Arg(account.AccountId) });
        }
        else menu.Text = T(card.AccountState == "expired" ? "expired" : "signedOut");

        foreach (var other in card.Accounts.Where(a => a.AccountId != account?.AccountId))
        {
            if (other.CanSwitch && card.Has("switch_account"))
                menu.MenuItems.Add(new() { Text = other.Nickname, Detail = T("switch"), ImageSource = Radio.Image(other.AvatarUrl),
                    Command = "switch", Argument = Arg(other.AccountId) });
            if (card.Has("remove_account"))
                menu.MenuItems.Add(new() { Text = T("remove") + " · " + other.Nickname, Glyph = "\uE74D",
                    Command = "remove", Argument = Arg(other.AccountId) });
        }
        if (card.CanLogin)
            menu.MenuItems.Add(new() { Text = T(account == null ? "login" : "add"), Glyph = "\uED14",
                Command = "login", Argument = Arg() });
        if (account == null && card.CanLogin && menu.MenuItems.Count == 1)
            root.Children.Add(new() { Kind = Button, Text = T("login"), Command = "login", Argument = Arg(), Glyph = "\uED14" });
        else
        {
            if (menu.MenuItems.Count == 0) menu.MenuItems.Add(new() { Text = T("refresh"), Command = "refresh" });
            root.Children.Add(menu);
        }
        if (account == null) return root;
        var selectors = new UiNode { Kind = Row, Spacing = 6 };
        if (card.Preference is { } pref && card.Has("set_default_playlist"))
        {
            string current = pref.PlaylistId == null ? T("resume") :
                card.Playlists.FirstOrDefault(p => p.PlaylistId == pref.PlaylistId)?.Name ?? T("specified");
            var select = new UiNode { Kind = Select, Text = T("default"), Detail = current,
                MenuItems = { new() { Text = T("resume"), IsChecked = pref.Mode == "resume", Command = "default", Argument = Arg() } } };
            foreach (var p in card.Playlists)
                select.MenuItems.Add(new() { Text = p.Name, IsChecked = pref.PlaylistId == p.PlaylistId, Command = "default", Argument = Arg(p.PlaylistId) });
            selectors.Children.Add(select);
        }
        if (card.CanPlay(now) && card.Playlists.Length > 0)
        {
            var select = new UiNode { Kind = Select, Text = T("play") };
            foreach (var p in card.Playlists)
                select.MenuItems.Add(new() { Text = p.Name, Command = "play", Argument = Arg(p.PlaylistId),
                    SecondaryCommand = "shuffle", SecondaryArgument = Arg(p.PlaylistId), SecondaryGlyph = "\uE8B1",
                    SecondaryTooltip = T("shuffle") });
            selectors.Children.Add(select);
        }
        if (selectors.Children.Count > 0) root.Children.Add(selectors);
        return root;
    }
}
