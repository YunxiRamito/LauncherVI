using System.Globalization;
using LauncherVI.Plugins;
using static LauncherVI.Plugins.UiNodeKindName;

namespace BetterRadio.Quick;

internal static class WidgetViewBuilder
{
    // NetEase Cloud Music's public, non-level VIP icon. Never infer a membership level.
    internal const string VipIcon = "https://p6.music.126.net/obj/wonDlsKUwrLClGjCm8Kx/31289879300/0ce6/0791/894f/2d90cb8ac138e4e4eda83f13d7979e88.png";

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

    internal static UiNode Build(Card card, ModBridgeSnapshot? mod, string language, DateTimeOffset now,
        bool repairing = false, int playlistPage = 0)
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
        var root = new UiNode { Kind = Stack, Spacing = 8, Height = 198, Variant = UiHeroVariants.Cover,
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
            else if (card.Playlists.Length > 0 && (card.CanPlay(now) || card.Mode == "offline"))
            {
                root.Height = 154;
                root.Children.Add(new() { Kind = Text, Weight = "semibold", FontSize = 14,
                    Text = string.Format(T("library"), card.Playlists.Length), AutomationId = "BetterRadio.library" });
            }
            else if (card.Mode == "offline") Title(T("connected"), T("listen"));
            else Title(T("status"), T(status));
            AddSelectors(root, card, language, now, playlistPage, chosen, requested);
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
        var current = new UiMenuItem
        {
            Text = account.Nickname, ImageSource = Radio.Image(account.AvatarUrl),
            FallbackText = StringInfo.GetNextTextElement(account.Nickname), Detail = T("currentAccount"),
            SecondaryGlyph = "\uE74D", SecondaryTooltip = T("removeDisabled")
        };
        menu.MenuItems.Add(current);
        if (card.Vip is { Stale: false, Type: "vip" or "svip" or "other" } vip)
        {
            DateTimeOffset? expiry = Radio.Time(vip.ExpiresAt);
            if (vip.ExpiresAt == null || expiry > now)
            {
                string detail = expiry == null ? "" : string.Format(T("expires"), expiry.Value.ToLocalTime().ToString("yyyy.MM.dd"));
                string tier = vip.Type == "other" ? "" : vip.Type.ToUpperInvariant();
                string badge = Radio.Image(vip.BadgeUrl);
#if BETTER_RADIO_SKINS
                if (vip.Type == "svip" && badge.Split('?')[0] == VipIcon) badge = "";
                if (tier.Length != 0) current.BadgeText = tier;
#endif
                if (badge.Length == 0 && vip.Type == "vip") badge = VipIcon;
                if (badge.Length > 0)
                {
                    trigger.Children.Add(new() { Kind = Badge, Variant = UiHeroVariants.Vip, ImageSource = badge,
                        Text = tier, Tooltip = detail });
                    current.BadgeImageSource = badge;
                    current.BadgeVariant = UiHeroVariants.Vip;
                    current.BadgeText = tier;
                }
                if (detail.Length > 0) current.Detail = badge.Length == 0 && tier.Length != 0 ? tier + " · " + detail : detail;
            }
        }
        foreach (var other in card.Accounts.Where(a => a.AccountId != account.AccountId))
        {
            bool canSwitch = other.CanSwitch && card.Has("switch_account");
            bool canRemove = card.Has("remove_account");
            menu.MenuItems.Add(new() { Text = other.Nickname, ImageSource = Radio.Image(other.AvatarUrl),
                FallbackText = StringInfo.GetNextTextElement(other.Nickname),
                Command = canSwitch ? "switch" : "", Argument = canSwitch ? Arg(other.AccountId) : null,
                SecondaryCommand = canRemove ? "remove" : "", SecondaryArgument = canRemove ? Arg(other.AccountId) : null,
                SecondaryGlyph = canRemove ? "\uE74D" : "", SecondaryTooltip = T("remove") });
        }
        if (card.Mode == "offline" || card.CanLogin)
        {
            menu.MenuItems.Add(new() { IsDivider = true });
            menu.MenuItems.Add(new() { Text = T("accountLogin"), Glyph = "\uE710",
                Detail = card.CanLogin ? "" : T("singleOnly"), IsDisabled = !card.CanLogin,
                Command = card.CanLogin ? "login" : "", Argument = card.CanLogin ? Arg() : null });
        }
        if (card.Has("logout")) menu.MenuItems.Add(new() { Text = T("logout"), Glyph = "\uF3B1", Command = "logout", Argument = Arg(account.AccountId) });
        return menu;
    }

    // Launcher VI 1.0.4 searches only the first 256 entries, including resume and page controls.
    private const int PageSize = 200;
    private static int PageCount(Card card) => card.Playlists.Length <= 255 ? 1 :
        (card.Playlists.Length + PageSize - 1) / PageSize;
    internal static string PlaylistPrefix(Card card, int page) => $"{card.Key}/{page}/";

    internal static bool TryMovePage(Card card, string? argument, ref int page)
    {
        string prefix = PlaylistPrefix(card, page);
        int next = argument == prefix + "next" ? page + 1 :
            argument == prefix + "previous" ? page - 1 : -1;
        if (next < 0 || next >= PageCount(card)) return false;
        page = next;
        return true;
    }

    private static void AddSelectors(UiNode root, Card card, string language, DateTimeOffset now, int page,
        Playlist? chosen, Playlist? requested)
    {
        string T(string key) => Localizer.Text(language, key);
        int count = PageCount(card);
        page = Math.Clamp(page, 0, count - 1);
        string prefix = PlaylistPrefix(card, page);
        string Arg(string id = "") => prefix + id;
        IEnumerable<Playlist> items = count == 1 ? card.Playlists : card.Playlists.Skip(page * PageSize).Take(PageSize);
        void AddNavigation(UiNode select)
        {
            select.Tooltip = T("browse");
            if (count == 1) return;
            select.Text += $" {page + 1}/{count}";
            if (page > 0)
                select.MenuItems.Add(new() { Text = T("previousPage"), Glyph = "\uE76B", Command = "playlistPage", Argument = Arg("previous") });
            if (page + 1 < count)
                select.MenuItems.Add(new() { Text = T("nextPage"), Glyph = "\uE76C", Command = "playlistPage", Argument = Arg("next") });
        }
        if (card.Mode == "offline" && card.Status is { Game: "stopped", Target.GamePid: null } &&
            card.Preference is { } pref && card.Has("set_default_playlist"))
        {
            string current = pref.PlaylistId == null ? T("resume") : chosen?.Name ?? T("specified");
            var select = new UiNode { Kind = Select, Text = T("default"), Detail = current, Glyph = "\uE90B",
                ImageSource = Radio.Image(chosen?.CoverUrl),
                Variant = UiHeroVariants.Select, AutomationId = "BetterRadio.default",
                MenuItems = { new() { Text = T("resume"), IsChecked = pref.Mode == "resume", Command = "default", Argument = Arg() } } };
            AddNavigation(select);
            foreach (var p in items)
                select.MenuItems.Add(new() { Text = p.Name, ImageSource = Radio.Image(p.CoverUrl),
                    IsChecked = pref.PlaylistId == p.PlaylistId, Command = "default", Argument = Arg(p.PlaylistId) });
            root.Children.Add(select);
        }
        if (card.CanPlay(now) && card.Playlists.Length > 0)
        {
            var select = new UiNode { Kind = Select, Variant = UiHeroVariants.Select, Text = T("play"), Glyph = "\uE768",
                Detail = requested?.Name ?? T("browse"), ImageSource = Radio.Image(requested?.CoverUrl),
                AutomationId = "BetterRadio.play" };
            AddNavigation(select);
            foreach (var p in items)
                select.MenuItems.Add(new() { Text = p.Name, ImageSource = Radio.Image(p.CoverUrl), Command = "play", Argument = Arg(p.PlaylistId),
                    SecondaryCommand = "shuffle", SecondaryArgument = Arg(p.PlaylistId), SecondaryGlyph = "\uE8B1",
                    SecondaryTooltip = T("shuffle") });
            root.Children.Add(select);
        }
    }
}
