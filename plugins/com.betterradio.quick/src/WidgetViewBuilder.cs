using System.Globalization;
using LauncherVI.Plugins;
using static LauncherVI.Plugins.UiNodeKindName;

namespace BetterRadio.Quick;

internal static class WidgetViewBuilder
{
    internal static string StatusKey(Card card, ModBridgeSnapshot? mod, DateTimeOffset now, bool repairing)
    {
        if (mod == null) return "unknown";
        if (mod.HealthStatus == "conflict") return "conflict";
        if (!mod.InstalledInSelectedRepo) return mod.InstalledAnywhere ? "elsewhere" : "absent";
        if (!mod.EnabledInSelectedRepo) return "disabled";
        if (mod.HealthStatus == "missing")
            return repairing ? "repairing" : mod.Busy ? "busy" : mod.CanRepair ? "missing" : "unavailable";
        string state = card.Status != null && card.Status.Target == Target.From(mod) ? card.Status.Label(now) : "unknown";
        if (state is not ("unknown" or "stopped")) return state;
        return card.Session == null && card.Notice.Length == 0 ? "waiting" : "installed";
    }

    internal static UiNode Build(Card card, ModBridgeSnapshot? mod, string language, DateTimeOffset now, bool repairing = false)
    {
        string T(string key) => Localizer.Text(language, key);
        string Arg(string id = "") => card.Key + "/" + id;
        var more = new UiNode { Kind = MenuButton, Variant = UiHeroVariants.More, Tooltip = T("more"),
            AutomationId = "BetterRadio.more" };
        bool edit = card.ShowsHotkey(mod) && card.Has("set_hotkey");
        if (edit)
            more.MenuItems.Add(new() { Text = T("shortcut"), Glyph = "\uE765", BadgeText = card.Hotkey!.Label,
                BadgeVariant = UiBadgeVariants.Hotkey, Command = "key", Argument = Arg() });
        more.MenuItems.Add(new() { Text = T("refresh"), Glyph = "\uE72C", Command = "refresh" });
        if (mod is { InstalledInSelectedRepo: true })
            more.MenuItems.Add(new() { Text = T("manageMod"), Glyph = "\uE713", Command = "manage" });
        more.MenuItems.Add(new() { Text = T("about"), Glyph = "\uE946", Command = "about" });

        var head = new UiNode { Kind = Row, Spacing = 8, Children = { new() { Kind = Text }, more } };
        var root = new UiNode { Kind = Stack, Spacing = 8, Height = 216, Variant = UiHeroVariants.Cover,
            AutomationId = "BetterRadio.card", Children = { head } };
        void Title(string caption, string title, string glyph = "\uE8D6")
        {
            if (caption.Length > 0)
                root.Children.Add(new() { Kind = Row, Spacing = 6, Children = {
                    new() { Kind = Icon, Glyph = glyph, FontSize = 13 },
                    new() { Kind = Text, Text = caption, FontSize = 12, AutomationId = "BetterRadio.Status" } } });
            root.Children.Add(new() { Kind = Text, Variant = UiHeroVariants.Headline, Text = title,
                Weight = "semibold", AutomationId = "BetterRadio.title", Tooltip = title });
        }
        void Action(string command, string text, string glyph, string? argument = null)
        {
            root.Children.Add(new() { Kind = Button, Text = text, Glyph = glyph, Command = command, Argument = argument,
                Variant = UiHeroVariants.Accent, AutomationId = "BetterRadio." + command });
        }

        string status = StatusKey(card, mod, now, repairing);
        if (mod is not { InstalledInSelectedRepo: true, EnabledInSelectedRepo: true, HealthStatus: "ready" })
        {
            root.Height = 166;
            Title("Better Radio", T(status));
            if (status is "absent" or "elsewhere") Action("install", T("install"), "\uE710");
            else if (status == "missing") Action("repair", T("repair"), "\uE90F", mod?.InstallId);
            else if (status is "disabled" or "conflict" or "unavailable") Action("manage", T("manageMod"), "\uE713");
            return root;
        }

        bool sameTarget = card.Status != null && card.Status.Target == Target.From(mod);
        bool readable = sameTarget && card.Session != null && Radio.ValidId(card.Revision) &&
            card.Status is { ProfileState: "available" } && card.Status.AccountRevision == card.Revision &&
            card.Mode != "observe" && !(card.Mode == "offline" && mod.IsGameRunning);
        string notice = card.Notice;
        if (notice.Length == 0 && card.Session != null)
        {
            if (card.Mode == "observe") notice = "observing";
            else if (card.Mode == "attached" && !card.Has("get_account")) notice = "gameOnly";
            else if (card.Status?.ProfileState is "busy" or "handing_off") notice = "accountBusy";
            else if (card.Mode == "offline" && card.Status?.ProfileState == "unknown") notice = "profileUnavailable";
            else if (!readable) notice = "accountUnknown";
        }
        var account = readable ? card.Current : null;
        if (account != null)
        {
            head.Children[0] = Profile(card, account, language, now);
            var requested = card.ConfirmedPlay is { } play && play.AccountId == account.AccountId &&
                play.AccountRevision == card.Revision && status == "ready" && card.Status?.Receipt(play) == "playing"
                ? card.Playlists.FirstOrDefault(p => p.PlaylistId == play.PlaylistId) : null;
            var chosen = card.Preference is { Mode: "playlist" } pref
                ? card.Playlists.FirstOrDefault(p => p.PlaylistId == pref.PlaylistId) : null;
            root.ImageSource = Radio.Image((requested ?? chosen)?.CoverUrl);
            if (root.ImageSource.Length == 0) root.Height = 176;
            if (status == "error") Title(T("status"), T(status), "\uE7BA");
            else if (requested != null) Title(T("requested"), requested.Name);
            else if (chosen != null) Title(T("default"), string.Format(T("startWith"), chosen.Name));
            else if (card.Mode == "offline") Title(T("connected"), T("listen"));
            else Title(T("status"), T(status));
            AddSelectors(root, card, language, now);
            if (root.ImageSource.Length == 0 && !root.Children.Any(n => n.Kind == Select))
                root.Height = 132;
        }
        else if (readable && card.CanLogin)
        {
            root.Height = 160;
            Title("", T("loginHint"));
            Action("login", T("loginMusic"), "\uED14", Arg());
        }
        else
        {
            root.Height = 166;
            Title(T("status"), T(status));
            if (readable && card.AccountState is "expired" or "signed_out")
                notice = card.AccountState == "expired" ? "expired" : "signedOut";
        }
        if (notice.Length != 0)
            root.Children.Add(new() { Kind = Text, Text = T(notice), FontSize = 12,
                Tone = notice is "helperInvalid" or "helperUnavailable" ? "danger" : "muted" });
        return root;
    }

    private static UiNode Profile(Card card, Account account, string language, DateTimeOffset now)
    {
        string T(string key) => Localizer.Text(language, key);
        string Arg(string id = "") => card.Key + "/" + id;
        var trigger = new UiNode { Kind = Row, Spacing = 6, Children =
        {
            new() { Kind = Avatar, AutomationId = "BetterRadio.avatar", Width = 31, Height = 31,
                ImageSource = Radio.Image(account.AvatarUrl), FallbackText = StringInfo.GetNextTextElement(account.Nickname) },
            new() { Kind = Text, Text = account.Nickname, Weight = "semibold" }
        }};
        var menu = new UiNode { Kind = MenuButton, Variant = UiHeroVariants.Account,
            AutomationId = "BetterRadio.Account", Children = { trigger } };
        if (card.Vip is { Stale: false, Type: "vip" or "svip" or "other" } vip &&
            Radio.Image(vip.BadgeUrl) is { Length: > 0 } badge)
        {
            DateTimeOffset? expiry = Radio.Time(vip.ExpiresAt);
            if (vip.ExpiresAt == null || expiry > now)
            {
                string detail = expiry == null ? "" : T("expires") + " " + expiry.Value.ToLocalTime().ToString("yyyy.MM.dd");
                trigger.Children.Add(new() { Kind = Badge, Variant = UiHeroVariants.Vip, ImageSource = badge,
                    Text = vip.Type == "other" ? "" : vip.Type.ToUpperInvariant(), Tooltip = detail });
                if (detail.Length != 0) menu.MenuItems.Add(new() { IsGroupHeader = true, Text = detail });
            }
        }
        if (card.Has("list_accounts"))
            menu.MenuItems.Add(new() { Text = account.Nickname, ImageSource = Radio.Image(account.AvatarUrl),
                IsChecked = true, IsDisabled = true });
        foreach (var other in card.Accounts.Where(a => a.AccountId != account.AccountId))
        {
            if (other.CanSwitch && card.Has("switch_account"))
                menu.MenuItems.Add(new() { Text = other.Nickname, ImageSource = Radio.Image(other.AvatarUrl),
                    Command = "switch", Argument = Arg(other.AccountId) });
            if (card.Has("remove_account"))
                menu.MenuItems.Add(new() { Text = T("remove") + " · " + other.Nickname, Glyph = "\uE74D",
                    Command = "remove", Argument = Arg(other.AccountId) });
        }
        if (card.CanLogin) menu.MenuItems.Add(new() { Text = T("add"), Glyph = "\uE710", Command = "login", Argument = Arg() });
        if (card.Has("logout")) menu.MenuItems.Add(new() { Text = T("logout"), Glyph = "\uF3B1", Command = "logout", Argument = Arg(account.AccountId) });
        if (!menu.MenuItems.Any(item => item.Command.Length > 0)) menu.MenuItems.Clear();
        return menu;
    }

    private static void AddSelectors(UiNode root, Card card, string language, DateTimeOffset now)
    {
        string T(string key) => Localizer.Text(language, key);
        string Arg(string id = "") => card.Key + "/" + id;
        if (card.Preference is { } pref && card.Has("set_default_playlist"))
        {
            string current = pref.PlaylistId == null ? T("resume") :
                card.Playlists.FirstOrDefault(p => p.PlaylistId == pref.PlaylistId)?.Name ?? T("specified");
            var select = new UiNode { Kind = Select, Text = T("default"), Detail = current, Glyph = "\uE90B",
                Variant = UiHeroVariants.Select, AutomationId = "BetterRadio.default",
                MenuItems = { new() { Text = T("resume"), IsChecked = pref.Mode == "resume", Command = "default", Argument = Arg() } } };
            foreach (var p in card.Playlists)
                select.MenuItems.Add(new() { Text = p.Name, ImageSource = Radio.Image(p.CoverUrl),
                    IsChecked = pref.PlaylistId == p.PlaylistId, Command = "default", Argument = Arg(p.PlaylistId) });
            root.Children.Add(select);
        }
        if (card.CanPlay(now) && card.Playlists.Length > 0)
        {
            var select = new UiNode { Kind = Select, Variant = UiHeroVariants.Select, Text = T("play"), Glyph = "\uE768",
                AutomationId = "BetterRadio.play" };
            foreach (var p in card.Playlists)
                select.MenuItems.Add(new() { Text = p.Name, ImageSource = Radio.Image(p.CoverUrl), Command = "play", Argument = Arg(p.PlaylistId),
                    SecondaryCommand = "shuffle", SecondaryArgument = Arg(p.PlaylistId), SecondaryGlyph = "\uE8B1",
                    SecondaryTooltip = T("shuffle") });
            root.Children.Add(select);
        }
    }
}
