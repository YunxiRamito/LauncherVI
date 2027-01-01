using System.Text.Json;
using System.Net;
using System.Threading.Channels;
using LauncherVI.Plugins;
using LauncherVI;
using LauncherV.Danmaku;
using Windows.Foundation;

int passed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException($"Assertion failed: {message}");
    passed++;
}

if (args is [] or ["--preferences"])
{
    using var log = new StreamFixture();
    await PreferenceChecks.RunAsync(log, Assert);
    if (args.Length != 0)
    {
        Console.WriteLine($"{passed} preference checks passed");
        return;
    }
}

using (var http = new StreamFixture())
using (var first = new DanmakuStream(http, http, () => "https://fixture.test/api/danmaku/events"))
using (var second = new DanmakuStream(http, http, () => "https://fixture.test/api/danmaku/events"))
{
    int a = 0, b = 0;
    using var broken = first.Mutes.Observe(_ => throw new InvalidOperationException());
    using var previousWatch = first.Mutes.Observe(_ => a++);
    using var nextWatch = second.Mutes.Observe(_ => b++);
    first.Mutes.Publish(new(true, null, false));
    Assert(a == 2 && b == 1 && !second.Mutes.Current.Muted, "muting first overlay isolates observer failure");
    second.Mutes.Publish(new(true, null, true));
    Assert(b == 2 && a == 2 && !first.Mutes.Current.Community, "second overlay cannot overwrite first");
    previousWatch.Dispose();
    first.Dispose();
    first.Mutes.Publish(DanmakuMuteState.Clean);
    Assert(a == 2 && b == 2 && second.Mutes.Current.Muted, "late old request and disposal do not clear new mute");
    second.Mutes.Publish(DanmakuMuteState.Clean);
    Assert(b == 3 && !second.Mutes.Current.Muted, "new overlay still receives unmute");
}

{
    var previous = new ModerationConnection { Failures = 5, Degraded = true };
    var next = new ModerationConnection { Mode = DanmakuModerationStreamMode.Streaming };
    var active = previous;
    int delivered = 0;
    Action<int> recipients = _ => throw new InvalidOperationException("observer");
    recipients += _ => { delivered++; active = next; };
    recipients += _ => delivered++;
    ModerationConnection.Publish(recipients, 1, () => active == previous);
    ModerationConnection.Publish(recipients, 2, () => active == previous);
    previous.Mode = DanmakuModerationStreamMode.Idle;
    Assert(delivered == 1 && active.Mode == DanmakuModerationStreamMode.Streaming &&
        !active.Degraded && active.Failures == 0, "old stream cannot alter new stream or finish stale dispatch");
    ModerationConnection.Publish(recipients, 3, () => active == next);
    Assert(delivered == 3, "fresh observers survive a throwing peer");
    var queue = new Queue<Action>();
    bool Post(Action work) { queue.Enqueue(work); return true; }
    ModerationConnection.Post(Post, recipients, 4, () => active == next);
    active = previous;
    queue.Dequeue()();
    Assert(delivered == 3, "UI ignores a queued moderation event after account switch");
    active = next;
    ModerationConnection.Post(Post, recipients, 5, () => active == next);
    queue.Dequeue()();
    Assert(delivered == 5, "UI receives events from the current moderation stream");
}

using (var releaseCallback = new ManualResetEventSlim())
using (var callbackStarted = new ManualResetEventSlim())
{
    var lifetime = new CancellationTokenSource();
    var loopFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var throwing = lifetime.Token.Register(() => throw new InvalidOperationException("fixture"));
    int expired = 0;
    using var slow = lifetime.Token.Register(() =>
    {
        callbackStarted.Set();
        if (!releaseCallback.Wait(5000)) Interlocked.Exchange(ref expired, 1);
    });
    var cleanup = DanmakuCancellation.StopAsync(lifetime, loopFinished.Task);
    Assert(lifetime.IsCancellationRequested && callbackStarted.Wait(2000) && Volatile.Read(ref expired) == 0,
        "shutdown signals before a slow callback completes");
    releaseCallback.Set();
    Assert(!cleanup.IsCompleted && lifetime.Token.IsCancellationRequested, "loop retains cancellation source");
    loopFinished.SetResult();
    await cleanup.WaitAsync(TimeSpan.FromSeconds(3));
    try { _ = lifetime.Token; throw new InvalidOperationException("source leaked"); }
    catch (ObjectDisposedException) { Assert(true, "source released after faulting callback"); }
}

if (args is [] or ["--widget-style"])
{
    foreach (bool dark in new[] { false, true })
    {
        foreach (string? id in new[] { null, "", "native", "unknown", "bevel", "flat" })
        {
            Assert(DanmakuTheme.WidgetPaint.Resolve(id, dark, true) is null, "high contrast keeps native colors");
            var widget = DanmakuTheme.WidgetPaint.Resolve(id, dark, false);
            if (id is not ("bevel" or "flat"))
            {
                Assert(widget is null, "missing or unknown styles keep the native overlay");
                continue;
            }
            Assert(widget is not null && widget.Bevel == (id == "bevel"), "only the requested style is enabled");
            var paint = widget!;
            Assert(paint.Fill.R == paint.Fill.G && paint.Fill.G == paint.Fill.B, "neutral message paper");
            Assert(paint.FrameWidth.Left == 1 && paint.FrameWidth.Bottom == (paint.Bevel ? 2 : 1), "square frame");
            foreach (var fill in new[] { paint.Fill, paint.Hover, paint.Pressed })
                Assert(fill.A == 255 && DanmakuTheme.Contrast(paint.Ink, fill) >= 4.5, "opaque and legible controls");
            foreach (var palette in DanmakuColors.All)
            {
                var card = paint.Card(palette, DanmakuColors.ViceCityPink.Accent);
                Assert(card.Background.Equals(paint.Fill) && card.IsDark == dark, "skin always owns the full background");
                Assert(palette.Name == "default" ? card.Stripe is null : card.Stripe.Equals(palette.Accent),
                    $"keep the original member and role colors for {palette.Name}");
                foreach (var fill in new[] { paint.Fill, paint.Hover })
                    foreach (var ink in new[] { card.NameInk, card.GuestNameInk, card.BodyInk, card.LinkInk,
                        card.TimeInk, card.LikeIdle, card.LikeActive, card.QuoteInk, card.ThinkingInk, card.AvatarInk })
                        Assert(DanmakuTheme.Contrast(ink, fill) >= 4.5, $"contrast for {palette.Name} on {id}");
                if (palette.Name == "moderation")
                    Assert(card.BodyInk.R > card.BodyInk.G && card.BodyInk.R > card.BodyInk.B, "moderation remains red");
                if (palette.Name == "ai-blue")
                    Assert(card.NameInk.B > card.NameInk.R, "AI remains identifiable");
            }
        }
    }
    // Old hosts only send a style. The new host also identifies color-only skins
    // and can remove a radius override while the same plugin is still mounted.
    foreach (bool dark in new[] { false, true })
    {
        static Windows.UI.Color Rgb(byte r, byte g, byte b) => Windows.UI.Color.FromArgb(255, r, g, b);
        var surface = dark ? Rgb(32, 29, 61) : Rgb(249, 244, 231);
        var text = dark ? Rgb(255, 248, 239) : Rgb(29, 30, 42);
        var accent = dark ? Rgb(255, 224, 141) : Rgb(19, 74, 135);
        var palette = new DanmakuTheme.HostPalette(surface, text, text, accent, accent);
        foreach (string id in new[] { "native", "flat", "bevel", "glass" })
        {
            var active = DanmakuTheme.WidgetPaint.Resolve(id, dark, false, true, 7.5, palette)!;
            Assert(active.Native == (id == "native") && active.Glass == (id == "glass"), "single style");
            Assert(active.CornerRadius == 7.5, "authored non-integral corner has priority on all skins");
            Assert(active.Fill.R != active.Fill.B && active.Accent.Equals(accent), "skin surface and accent reach controls");
            Assert(active.Fill.A == 255 && (active.OuterFill.A < 255) == active.Glass, "only glass shell uses translucent paper");
            Assert(active.FrameWidth.Right == (id == "bevel" ? 2 : 1), "hairline except for the raised frame");
            Assert(DanmakuTheme.WidgetPaint.Resolve(id, dark, true, true, 48, palette) is null, "contrast mode restores native");
            Assert(DanmakuTheme.WidgetPaint.Resolve(id, dark, false, false, 48, palette) is null, "detached skin restores native");
            foreach (double? corner in new double?[] { null, 0, 3, 48, -1, 49, double.NaN, double.PositiveInfinity })
            {
                var adjusted = DanmakuTheme.WidgetPaint.Resolve(id, dark, false, true, corner, palette)!;
                double? expected = corner is >= 0 and <= 48 ? corner : id is "bevel" or "flat" ? 0 : null;
                Assert(adjusted.CornerRadius == expected, "cleared/invalid corners restore style default");
            }
            foreach (var source in new[] { palette, new DanmakuTheme.HostPalette(surface, surface, surface, surface, surface) })
            {
                var ink = DanmakuTheme.WidgetPaint.Resolve(id, dark, false, true, 0, source)!;
                foreach (var background in new[] { ink.Fill, ink.Hover, ink.Pressed })
                    foreach (var foreground in new[] { ink.Ink, ink.Muted, ink.Accent })
                        Assert(DanmakuTheme.Contrast(foreground, background) >= 4.5, "legible interaction and focus states");
                foreach (var member in DanmakuColors.All)
                {
                    var message = ink.Card(member, ink.Accent);
                    Assert(member.Name == "default" ? message.Stripe is null : message.Stripe.Equals(member.Accent),
                        "member choice and role stripe survive palette changes");
                    var chosen = DanmakuColors.ForTheme(member, dark).Ink;
                    if (member.Name is not ("default" or "ai-blue" or "moderation") &&
                        DanmakuTheme.Contrast(chosen, ink.Hover) >= 4.5)
                        Assert(message.BodyInk.Equals(chosen), "preserve legible member text colors exactly");
                }
            }
        }
    }
    if (args.Length != 0)
    {
        Console.WriteLine($"PASS: {passed} widget style checks");
        return;
    }
}

if (args is [] or ["--history"])
{
    var first = new DanmakuMessage("a", "one", "Alice", "sky", false)
        { Uid = 42, Member = true, RankTags = ["creator"], CreatedAt = "2026-12-26T08:52:00Z" };
    var second = first with { Id = "b", Text = "two", CreatedAt = "2026-12-26T16:53:00+08:00", ReplyTo = "a", Likes = 2 };
    var third = second with { Id = "c", Uid = 43, CreatedAt = "2026-12-26T08:53:01Z" };
    DanmakuMessage[] cache = [third, second, first];
    var rows = DanmakuHistoryRow.FromCache(cache).ToArray();
    Assert(rows.Select(x => x.Message.Id).SequenceEqual(["a", "b", "c"]) && cache[0] == third,
        "display oldest first without changing the shared live archive");
    Assert(rows.Select(x => x.Continuation).SequenceEqual([false, true, false]) &&
        rows[1].Message is { ReplyTo: "a", Likes: 2 }, "distinct messages share only their author header");
    Assert(!DanmakuHistoryRow.FromCache([third, second]).First().Continuation, "restore header when the oldest row expires");
    Assert(!DanmakuHistoryRow.FromCache([second, third, first]).Last().Continuation, "another sender interrupts a group");
    Assert(!first.ContinuesHistoryOf(second), "out-of-order timestamps");
    Assert(!DanmakuHistoryRow.FromCache([]).Any(), "empty cache");
    foreach (var other in new[] {
        second with { CreatedAt = "2026-12-26T08:53:01Z" }, second with { CreatedAt = "" },
        second with { Color = "rose" }, second with { RankTags = [] }, second with { Nickname = "Bob" },
        second with { GroupTag = 3 }, second with { Kind = "moderation" }, second with { Kind = "ai" },
        second with { IsGuest = true }, second with { Anonymous = true }, second with { Uid = 0 } })
        Assert(!other.ContinuesHistoryOf(first), "do not hide a changed or unknown identity");
    var guest = first with { Uid = -1, Member = false, IsGuest = true };
    Assert(!guest.ContinuesHistoryOf(guest), "two unnamed guests never share a header");
    const string avatar = "0123456789abcdef0123456789abcdef";
    var publicFirst = first with { Uid = -1, Avatar = avatar };
    var publicNext = second with { Uid = -1, Avatar = avatar };
    Assert(publicNext.ContinuesHistoryOf(publicFirst), "public member messages without uid");
    Assert(!(publicNext with { Avatar = new string('a', 32) }).ContinuesHistoryOf(publicFirst) &&
        !(publicNext with { Avatar = "" }).ContinuesHistoryOf(publicFirst with { Avatar = "" }),
        "nickname alone is insufficient");
    var known = new HashSet<string> { first.Id };
    Assert(DanmakuHistoryRow.WithArrivals(cache, known, [first]).SequenceEqual(cache), "preserve live messages during reload");
    Assert(DanmakuHistoryRow.WithArrivals(cache, known, [second, first]).SequenceEqual(cache), "no duplicate live messages");
    Assert(DanmakuHistoryRow.WithArrivals(cache, known, [second], partial: true).SequenceEqual(cache),
        "a partial archive does not replace older cached rows or move them below recent arrivals");
    Assert(DanmakuHistoryRow.AtBottom(0, 0) && DanmakuHistoryRow.AtBottom(300, 299.5) &&
        !DanmakuHistoryRow.AtBottom(300, 270), "only follow incoming messages when already at the bottom");
    if (args.Length != 0)
    {
        Console.WriteLine($"PASS: {passed} history checks");
        return;
    }
}

if (args is [] or ["--rank-styles"])
{
    DanmakuMessage ParseRank(string json)
    {
        Assert(DanmakuMessage.TryParse(json, out var msg) && msg is not null, "rank message parse");
        return msg!;
    }
    var creator = ParseRank("""{"member":true,"text":"a","creator":true,"sponsor":true,"color":"tianyi-blue"}""");
    Assert(creator.StaffKey == "" && !creator.Admin && creator.VisibleRankTags.SequenceEqual(["creator", "sponsor"]),
        "creator is independent of staff");
    Assert(DanmakuColors.Resolve(creator).AccentHex == "#66CCFF", "Tianyi accent");
    var prefs = new BadgeTestSettings();
    Assert(!SponsorBadgePreference.Read(prefs, 42) && SponsorBadgePreference.Color(false, "sky") is null,
        "default sponsor badge uses its own foil");
    SponsorBadgePreference.Save(prefs, 42, true);
    var reopened = new BadgeTestSettings { Saved = prefs.Saved };
    Assert(SponsorBadgePreference.Read(reopened, 42) && !SponsorBadgePreference.Read(reopened, 17)
        && !SponsorBadgePreference.Read(reopened, 0), "follow preference survives reopening and stays account-scoped");
    foreach (var color in new[] { "default", "mint", "rose", "sky", "lemon", "tianyi-blue", "vice-city-pink" })
        Assert(SponsorBadgePreference.Color(true, color) == color, "changing the swatch repaints the badge");
    Assert(SponsorBadgePreference.Color(true, null) == "default", "follow without an explicit color");
    Assert(SponsorBadgePreference.ShouldSend(true, true, null) &&
        SponsorBadgePreference.ShouldSend(true, true, ["sponsor"]) &&
        !SponsorBadgePreference.ShouldSend(true, true, ["creator"]) &&
        !SponsorBadgePreference.ShouldSend(true, true, []) &&
        !SponsorBadgePreference.ShouldSend(true, false, null) &&
        !SponsorBadgePreference.ShouldSend(false, true, ["sponsor"]), "send only for an equipped contributor badge");
    var followed = ParseRank("""{"member":true,"text":"a","rankTags":["sponsor"],"color":"sky","sponsorTagFollowColor":true}""");
    SponsorBadgePreference.Save(reopened, 42, false);
    Assert(!SponsorBadgePreference.Read(new BadgeTestSettings { Saved = reopened.Saved }, 42) &&
        SponsorBadgePreference.Color(followed.SponsorTagFollowColor, followed.Color) == "sky" &&
        SponsorBadgePreference.Color(creator.SponsorTagFollowColor, creator.Color) is null,
        "turning follow off persists without recoloring history");
    Assert(!ParseRank("""{"member":true,"text":"a","rankTags":[],"sponsorTagFollowColor":true}""").SponsorTagFollowColor &&
        !ParseRank("""{"anonymous":true,"text":"a","sponsor":true,"sponsorTagFollowColor":true}""").SponsorTagFollowColor,
        "anonymous messages and absent badges ignore follow");
    var owner = ParseRank("""{"member":true,"text":"a","staff":"owner","color":"owner-red"}""");
    var red = DanmakuColors.Resolve(owner);
    Assert(red.AccentHex == "#E53935" && red.InkHex == "#FF655C" && red.SurfaceHex == "#381414", "owner palette");
    Assert(DanmakuColors.ForTheme(red, false) is { InkHex: "#B91C1C", SurfaceHex: "#FFF0EE" }, "light owner preview");
    var presets = DanmakuColors.All.Where(p => DanmakuColors.IsPreset(p.Name)).ToArray();
    Assert(presets.Length == 15 && !DanmakuColors.IsPreset("unknown"), "only real user colors");
    foreach (var preset in presets)
    {
        var sent = ParseRank($$"""{"member":true,"text":"a","staff":"owner","color":"{{preset.Name}}"}""");
        Assert(DanmakuColors.Resolve(sent) == preset, "explicit sent color " + preset.Name);
        var light = DanmakuColors.ForTheme(preset, false);
        Assert(light.AccentHex == preset.AccentHex && DanmakuColors.ForTheme(preset, true) == preset,
            "keep the same accent in both themes " + preset.Name);
        if (preset.Name != "default")
        {
            Assert(DanmakuColors.ContrastReport(light, light.Surface.A).OnLight >= 4.5,
                "light preset contrast " + preset.Name);
            foreach (bool dark in new[] { false, true })
            {
                var surface = dark ? Windows.UI.Color.FromArgb(255, 34, 35, 37) : Windows.UI.Color.FromArgb(255, 250, 250, 250);
                var ink = dark ? Windows.UI.Color.FromArgb(255, 246, 245, 244) : Windows.UI.Color.FromArgb(255, 26, 25, 24);
                var row = DanmakuTheme.HistoryColors(preset, dark, surface, ink);
                Assert(row.Background != surface, "distinct history tint " + preset.Name);
                foreach (var background in new[] { row.Background, DanmakuTheme.Mix(row.Background, row.Body, .045) })
                    Assert(DanmakuTheme.Contrast(row.Name, background) >= 4.5 && DanmakuTheme.Contrast(row.Body, background) >= 4.5,
                        "history label and body contrast " + preset.Name);
            }
        }
    }
    Assert(DanmakuColors.ForTheme(DanmakuColors.TianyiBlue, true) is { InkHex: "#66CCFF", SurfaceHex: "#092A41" },
        "dark creator preview");
    Assert(DanmakuColors.ForTheme(DanmakuColors.TianyiBlue, false) is { InkHex: "#08496C", SurfaceHex: "#DEF5FF" },
        "light creator preview");
    Assert(DanmakuColors.CanDisplay("tianyi-blue", owner), "owner Tianyi blue");
    Assert(owner.VisibleRankTags.SequenceEqual(["owner"]), "owner must not auto-equip creator");
    var selectedOwner = ParseRank("""{"member":true,"staff":"owner","text":"a","rankTags":["creator"]}""");
    Assert(selectedOwner.VisibleRankTags.SequenceEqual(["creator"]) && !selectedOwner.Creator,
        "owner may display creator without gaining the role");
    var custom = ParseRank("""{"member":true,"text":"a","rankTags":["future-tag","creator"],"color":"tianyi-blue"}""");
    Assert(custom.VisibleRankTags.SequenceEqual(["future-tag", "creator"]) && !custom.Creator &&
        !DanmakuColors.CanDisplay("tianyi-blue", custom) && !custom.Admin, "style IDs do not grant permissions");
    var hidden = ParseRank("""{"member":true,"text":"a","creator":true,"rankTags":[]}""");
    Assert(hidden.VisibleRankTags.Count == 0, "respect explicitly hidden badges");
    var anonymous = ParseRank("""{"member":true,"text":"a","anonymous":true,"creator":true,"rankTags":["creator"]}""");
    Assert(!anonymous.Creator && anonymous.VisibleRankTags.Count == 0, "no identity on anonymous posts");
    string tag = """
        {"id":"future-tag","label":{"zh-CN":"新标签","zh-TW":"新標籤","en":"New Badge","ja":"新バッジ"},
         "base":"#66CCFF","foil":"#FFD36A","text":"#10243A"}
        """;
    bool ApplyRanks(string contents) => LauncherRankStyles.TryApply(System.Text.Encoding.UTF8.GetBytes(
        "{\"version\":1,\"tags\":[" + contents + "]}"));
    Assert(ApplyRanks(tag + "," + tag.Replace("future-tag", "owner")), "accept valid data");
    var style = LauncherRankStyles.Find("future-tag");
    Assert(style is { Base: 0x66CCFF, Foil: 0xFFD36A, Text: 0x10243A } &&
        style.Label("zh-CN") == "新标签" && style.Label("zh-Hant") == "新標籤" &&
        style.Label("en") == "New Badge" && style.Label("ja") == "新バッジ", "four localized labels");
    Assert(LauncherRankStyles.Find("owner") is null, "built-in identity protected");
    foreach (string invalid in new[] { tag.Replace("新标签", "<script>"), tag.Replace("#66CCFF", "#1234567"),
                                        tag.Replace("future-tag", "bad id"), tag + "," + tag, "null" })
        Assert(!ApplyRanks(invalid) && LauncherRankStyles.Find("future-tag") == style, "retain last good styles");
    Assert(!LauncherRankStyles.TryApply(new byte[LauncherRankStyles.MaxBytes + 1]), "payload bound");
    string motion = """
        {"effect":"foil","durationMs":3200,"angle":110,"intensity":0.8,"reverse":false,
         "colors":["#66CCFF","#F4CB7D","#66CCFF"]}
        """;
    uint[] blue = [0x249BDE, 0x66CCFF, 0xB6ECFF, 0xE6FAFF, 0x66CCFF, 0x39A9EA];
    Assert(LauncherRankStyles.Find("creator") is { Base: 0x66CCFF, Foil: 0xBDEEFF, Text: 0x07344D, Motion: { } local } &&
        local.Angle == 115 && local.Colors.SequenceEqual(blue), "offline creator blue foil");
    string cachedCreator = tag.Replace("future-tag", "creator").Replace("#FFD36A", "#F4CB7D").TrimEnd()[..^1]
        + ",\"motion\":" + motion + "}";
    Assert(ApplyRanks(cachedCreator) && LauncherRankStyles.Find("creator") is
        { Foil: 0xBDEEFF, Motion: { } received } && received.Colors.SequenceEqual(blue), "old gold creator definition");
    Assert(ApplyRanks(cachedCreator.Replace("\"effect\":\"foil\"", "\"effect\":\"none\"")) &&
        LauncherRankStyles.Find("creator")?.Motion is { } still && !still.CanAnimate(false) &&
        still.Colors.SequenceEqual(blue), "static creator keeps blue foil");
    Assert(ApplyRanks(cachedCreator.Replace("#F4CB7D", "#9DE8FF")) && LauncherRankStyles.Find("creator") is
        { Foil: 0x9DE8FF, Motion: { } updated } && updated.Colors.SequenceEqual([0x66CCFFu, 0x9DE8FFu, 0x66CCFFu]),
        "future creator definitions can update the palette");
    LauncherRankMotion Motion(string value)
    {
        ApplyRanks(tag.TrimEnd()[..^1] + ",\"motion\":" + value + "}");
        return LauncherRankStyles.Find("future-tag")!.Motion!;
    }
    foreach (string effect in new[] { "foil", "flow", "pulse" })
    {
        var config = Motion(motion.Replace("foil", effect));
        Assert(config.Effect == effect && config.DurationMs == 3200 && config.Angle == 110 && config.Intensity == .8 &&
            !config.Reverse && config.Colors.SequenceEqual([0x66CCFFu, 0xF4CB7Du, 0x66CCFFu]), "local motion template");
        Assert(config.CanAnimate(false) && !config.CanAnimate(true), "reduce motion");
    }
    Assert(Motion(motion.Replace("3200", "15000").Replace("false", "true").Replace("110", "360"))
        is { DurationMs: 15000, Angle: 360, Reverse: true }, "inclusive motion limits");
    Assert(!Motion(motion.Replace("0.8", "0")).CanAnimate(false), "no zero-intensity animation");
    foreach (string value in new[] { "null", "{}", motion.Replace("foil", "none"), motion.Replace("foil", "custom"),
        motion.Replace("3200", "999"), motion.Replace("3200", "15001"), motion.Replace("110", "361"),
        motion.Replace("110", "-1"), motion.Replace("0.8", "1.1"), motion.Replace("0.8", "-0.1"),
        motion.Replace("false", "1"), motion.Replace("#66CCFF", "bad"),
        motion.Replace("\"#F4CB7D\",", "").Replace("\"#66CCFF\",", ""),
        motion.Replace("\"#F4CB7D\",", string.Concat(Enumerable.Repeat("\"#ABCDEF\",", 5))) })
        Assert(Motion(value) == LauncherRankMotion.Static, "invalid motion must fall back to static");
    if (args.Length != 0)
    {
        Console.WriteLine($"PASS: {passed} rank appearance checks");
        return;
    }
}

// Test actual layout math without creating a XAML window or requesting a live connection.
{
    Assert(DanmakuDockLayout.ToggleSize(626, 304) == new Size(34, 34) &&
        DanmakuDockLayout.ToggleSize(699, 350) == new Size(35, 35) &&
        DanmakuDockLayout.ToggleSize(700, 349) == new Size(35, 35) &&
        DanmakuDockLayout.ToggleSize(700, 350) == new Size(80, 35) &&
        DanmakuDockLayout.ToggleSize(1024, 528) == new Size(80, 40) &&
        DanmakuDockLayout.ToggleSize(2560, 1392) == new Size(80, 40), "toggle respects caption breakpoints and height limits");
    foreach (var (language, closed, open) in new[] {
        ("zh-CN", "弹幕", "收起"), ("zh-Hant", "彈幕", "收合"), ("en", "Chat", "Hide"), ("ja", "弾幕", "閉じる") })
    {
        Assert(DanmakuLocale.DockLabel(language, false) == closed && DanmakuLocale.DockLabel(language, true) == open,
            "toggle uses the localized editor action");
        var expand = DanmakuLocale.ExpandDockTooltip(language);
        var collapse = DanmakuLocale.CollapseDockTooltip(language);
        Assert(expand.Length > 1 && collapse.Length > 1 && expand != collapse &&
            expand != DanmakuLocale.ShowFeedTooltip(language) && collapse != DanmakuLocale.HideFeedTooltip(language),
            "editor actions have distinct accessible labels from feed visibility");
    }
    foreach (double gap in new[] { 40d, 42d, 45d, 56d, 79d, 80d, 83d, 85d })
    {
        var slot = new Rect(310, 200, gap, 80);
        var dock = DanmakuDockLayout.BesideAccount(slot, 580, new Size(260, 42), 8, new Size(80, 40));
        double expectedWidth = gap < 80 ? 40 : 80;
        Assert(dock.Button.Width == expectedWidth && dock.Button.Left >= slot.Left &&
            dock.Button.Right == slot.Right - Math.Min(5, gap - expectedWidth),
            "narrow slots give up the caption or inset before overlapping the launch button");
    }
    foreach (double viewport in new[] { 320d, 640d, 842d, 1280d, 1920d })
    {
        double right = viewport - 24;
        Size toggleSize = DanmakuDockLayout.ToggleSize(viewport, viewport * .5625 - 48);
        foreach (double gap in new[] { 52d, 115d, 265d, 440d })
        foreach (double height in new[] { 42d, 76d })
        {
            double accountLeft = right - 116;
            var slot = new Rect(Math.Max(8, accountLeft - gap), 247, Math.Min(accountLeft - 8, gap), 103);
            double width = DanmakuDockLayout.EditorWidth(slot, right, viewport, 228);
            var dock = DanmakuDockLayout.BesideAccount(slot, right, new Size(width, height), 8, toggleSize);
            var compact = DanmakuDockLayout.BesideAccount(slot, right, new Size(228, 42), 8, toggleSize);
            Assert(dock.Button == compact.Button && dock.Button.Right == accountLeft - 5 &&
                dock.Button.Left >= slot.Left && dock.Button.Top + toggleSize.Height / 2 == slot.Bottom &&
                dock.Button.Width == (slot.Width < toggleSize.Width ? toggleSize.Height : toggleSize.Width) &&
                dock.Button.Height == toggleSize.Height,
                "toggle and collapse share a centred target clear of launch controls");
            Assert(dock.Editor.Bottom <= dock.Button.Top - 8 && dock.Editor.Right == right &&
                dock.Editor.Left >= 8, "editor opens upwards within the window");
            Assert(dock.Editor.Left >= slot.Left || dock.Editor.Bottom <= slot.Top - 8,
                "narrow editor clears the launcher controls");
            foreach (bool scrolling in new[] { false, true })
            {
                var feed = DanmakuDockLayout.AccountFeed(right, dock.Editor.Top, 16, 8, 8, scrolling);
                Assert(feed.Left >= 8 && (scrolling || feed.Width <= 312) && feed.Right == right &&
                    feed.Bottom == dock.Editor.Top - 8, "cards clear the open editor");
                var shorter = DanmakuDockLayout.AccountFeed(right, dock.Editor.Top, 155, 8, 8, scrolling);
                Assert(shorter.Top == 155 && shorter.Bottom == feed.Bottom && shorter.Right == feed.Right,
                    "right-side widgets shorten the feed from the top only");
            }
        }
        Assert(DanmakuDockLayout.AccountFeed(right, 72, 90, 8, 8, false).Height == 0, "no negative card space");
        foreach (double room in new[] { 48d, 140d, 208d, 580d })
        {
            var wideSlot = new Rect(8, 150, right - 124, 100);
            double editor = DanmakuDockLayout.EditorWidth(wideSlot, right, viewport, 260);
            var size = DanmakuDockLayout.HistorySize(editor, viewport * .5625, room);
            Assert(size.Width + DanmakuDockLayout.HistoryFrame == editor &&
                size.Height >= 0 && size.Height <= Math.Max(0, room - 58) &&
                size.Height <= 400, "history matches the editor and respects available space");
        }
    }
    // The plugin is mounted before the first layout pass, with a zero-width viewport.
    var initial = DanmakuDockLayout.BesideAccount(new Rect(8, 8, 0, 32), 8,
        new Size(0, 42), 8, DanmakuDockLayout.ToggleSize(0, 0));
    var initialBand = initial.FeedBesidePanel(default, 8, 8, 8, 8, 8, 8, false);
    Assert(!initial.UsesLeftColumn(8) && initialBand.Right >= 0, "initial empty viewport has a valid clip");
    foreach (double viewport in new[] { 768d, 1010d, 1152d, 1536d })
    {
        double right = viewport - 36;
        var slot = new Rect(36, 66, 90, viewport * .5625 - 182);
        var toggle = DanmakuDockLayout.ToggleSize(viewport, 450);
        foreach (double minimum in new[] { 228d, 260d })
        {
            double width = DanmakuDockLayout.EditorWidth(slot, right, viewport, minimum);
            var dock = DanmakuDockLayout.BesideAccount(slot, right, new Size(width, 48), 8, toggle);
            Assert(dock.Editor.Left == dock.Button.Left && dock.Editor.Bottom <= dock.Button.Top - 8,
                "left-side account opens the editor immediately above its toggle");
            Assert(dock.Editor.Right < viewport - 340, "editor clears the right-side launch controls");
            var panel = new Rect(right - 384, 66, 384, 410);
            foreach (bool scrolling in new[] { false, true })
            foreach (double ceiling in new[] { dock.Button.Top, dock.Editor.Top })
            {
                var feed = dock.FeedBesidePanel(panel, right, ceiling, panel.Top, 16, 8, 8, scrolling);
                Assert(feed.Right <= panel.Left - 8 && feed.Left >= 8 && feed.Width >= 210,
                    "incoming messages avoid the ticket");
                Assert(dock.UsesLeftColumn(right) && (scrolling || feed.Left == dock.Button.Left),
                    "short and long cards share the toggle's left edge with the editor open or closed");
                var belowBoard = dock.FeedBesidePanel(panel, right, ceiling, panel.Top, 176, 8, 8, scrolling);
                Assert(belowBoard.Top >= 176 && belowBoard.Left == feed.Left && belowBoard.Bottom == feed.Bottom,
                    "a leaderboard shortens the left column without changing horizontal alignment");
                Assert(feed.Top >= 16 && feed.Bottom <= ceiling - 8 && feed.Height >= 108,
                    "a full message with name and likes fits above the composer");
            }
        }
    }
    double previousWidth = 0, previousHeight = 0;
    foreach (double viewport in new[] { 626d, 842d, 1280d, 1500d, 1920d })
    {
        double right = viewport - 24;
        double editor = DanmakuDockLayout.EditorWidth(new Rect(332, 200, right - 448, 85), right, viewport, 228);
        var size = DanmakuDockLayout.HistorySize(editor, viewport * .5625 - 48, viewport * .5625 - 172);
        Assert((editor > previousWidth || editor == previousWidth && editor == DanmakuDockLayout.MaxEditorWidth) &&
            editor <= DanmakuDockLayout.MaxEditorWidth && size.Height >= previousHeight,
            "editor and history grow together until capped");
        previousWidth = editor;
        previousHeight = size.Height;
    }
}
if (args is ["--dock-layout"])
{
    Console.WriteLine($"PASS: {passed} dock placement checks");
    return;
}

// 1. DanmakuAnswerLinks: all 9 new keys + announcements + component.* + ?lang + downloads hidden in en + external origins
string[] newKeys =
[
    "about.faq", "stats", "stats.perf", "stats.online", "stats.hardware",
    "stats.crashes", "workshop", "workshop-docs", "changelog",
];
string[] locales = ["zh-CN", "zh-Hant", "en", "ja"];

foreach (string key in newKeys)
{
    Assert(DanmakuMessage.IsValidPageKey(key), $"IsValidPageKey should accept {key}");
    Assert(DanmakuAnswerLinks.IsKnownPageKey(key), $"IsKnownPageKey should accept {key}");
    foreach (string lang in locales)
    {
        bool ok = DanmakuAnswerLinks.TryResolvePage(key, "https://vi.ramirinko.top/", lang, out string label, out string url);
        Assert(ok, $"TryResolvePage failed for {key} ({lang})");
        Assert(label.Length > 0, $"Empty label for {key} ({lang})");
        Assert(url.Contains($"?lang={lang}", StringComparison.Ordinal), $"Missing ?lang={lang} in {url}");
        int queryIdx = url.IndexOf('?');
        int hashIdx = url.IndexOf('#');
        Assert(hashIdx < 0 || queryIdx < hashIdx, $"Query must precede fragment in {url}");
    }
}

// announcements route fixed to /#announcements
Assert(DanmakuAnswerLinks.TryResolvePage("announcements", "https://vix.ramirinko.top/", "en", out string annLabel, out string annUrl),
    "announcements should resolve");
Assert(annLabel == "Site Notices", $"Unexpected announcements en label: {annLabel}");
Assert(annUrl == "https://vix.ramirinko.top/?lang=en#announcements", $"Unexpected announcements url: {annUrl}");

// component.hardware-results (26 chars) accepted by IsValidPageKey (limit 32)
Assert(DanmakuMessage.IsValidPageKey("component.hardware-results"), "26-char component.hardware-results should be valid");
Assert(DanmakuMessage.IsValidPageKey("component.hardware-targets"), "26-char component.hardware-targets should be valid");
Assert(!DanmakuMessage.IsValidPageKey("a" + new string('b', 32)), "33-char key should be rejected");
Assert(DanmakuAnswerLinks.TryResolvePage("component.hardware-results", "https://vi.ramirinko.top/", "zh-CN",
    out string hwLabel, out string hwUrl), "component.hardware-results should resolve");
Assert(hwLabel == "查看对照结果", $"Expected aligned verb label, got {hwLabel}");
Assert(hwUrl == "https://vi.ramirinko.top/can-i-run/?lang=zh-CN#hardwareResults", $"Unexpected url: {hwUrl}");

// downloads hidden in en, visible in zh-CN / zh-Hant / ja
Assert(!DanmakuAnswerLinks.TryResolvePage("downloads", "https://vi.ramirinko.top/", "en", out _, out _),
    "downloads must be hidden in en");
Assert(DanmakuAnswerLinks.TryResolvePage("downloads", "https://vi.ramirinko.top/", "zh-CN", out string dlLabel, out string dlUrl),
    "downloads must resolve in zh-CN");
Assert(dlLabel == "下载区" && dlUrl == "https://vi.ramirinko.top/?lang=zh-CN#downloads", $"Unexpected downloads: {dlLabel} {dlUrl}");

// external origins must not get ?lang
Assert(DanmakuAnswerLinks.TryResolvePage("login", "https://vix.ramirinko.top/", "ja", out string loginLabel, out string loginUrl),
    "login should resolve");
Assert(loginLabel == "ログイン" && loginUrl == "https://account.ramirinko.top/", $"Unexpected login: {loginLabel} {loginUrl}");

// 2. DanmakuMessage.TryParse: page + dynamic PageKey citations + external https citation
string aiJson = """
{
  "id": "ai-1",
  "text": "当前帧率榜在星探大数据里可以看到。",
  "nickname": "哦鲸鲸",
  "color": "ai-blue",
  "kind": "ai",
  "uid": 0,
  "replyTo": "msg-1",
  "page": "stats.perf",
  "citations": [
    { "page": "workshop" },
    { "page": "component.hardware-results" },
    { "url": "https://www.rockstargames.com/VI", "label": "Rockstar" }
  ]
}
""";
Assert(DanmakuMessage.TryParse(aiJson, out DanmakuMessage? aiMsg) && aiMsg is not null, "AI message should parse");
Assert(aiMsg!.Page == "stats.perf", $"Expected page stats.perf, got {aiMsg.Page}");
Assert(aiMsg.Citations.Count == 3, $"Expected 3 citations, got {aiMsg.Citations.Count}");
Assert(aiMsg.Citations[0].PageKey == "workshop" && aiMsg.Citations[0].Url == string.Empty,
    "Page citation must retain raw PageKey without hardcoded origin/locale");
Assert(aiMsg.Citations[1].PageKey == "component.hardware-results",
    "26-char page citation must be retained");
Assert(aiMsg.Citations[2].PageKey == string.Empty && aiMsg.Citations[2].Label == "Rockstar" &&
       aiMsg.Citations[2].Url == "https://www.rockstargames.com/VI",
    "External https citation should preserve label and url");

// 3. DanmakuStream.ReadActivity: missing timestamps must NOT drop writing/level/tps
using (JsonDocument doc = JsonDocument.Parse("""{"activity":{"phase":"writing","level":3,"tps":42.5}}"""))
{
    DanmakuActivitySnapshot? snap = DanmakuStream.ReadActivity(doc.RootElement);
    Assert(snap is not null, "Simplified activity without timestamps must not be dropped");
    Assert(snap!.Phase == "writing", $"Expected writing, got {snap.Phase}");
    Assert(snap.TurnStartedAt == 0 && snap.PhaseStartedAt == 0, "Missing timestamps should default to 0");
    Assert(snap.Level == 3 && snap.Tps == 42.5, "Level and tps must be preserved");
}
using (JsonDocument doc = JsonDocument.Parse("""{"activity":{"phase":"unknown-xyz"}}"""))
{
    Assert(DanmakuStream.ReadActivity(doc.RootElement) is null, "Unknown phase must return null");
}

// 4. DanmakuActivity.TargetTailRate: exact dsh-go whale_tail.dart rateOf (0->0.3, 1->0.5, 2/3/4->1.0)
Assert(Math.Abs(DanmakuActivity.TargetTailRate(0, phase: "writing") - 0.30) < 1e-6, "level 0 should be 0.30");
Assert(Math.Abs(DanmakuActivity.TargetTailRate(1, phase: "waiting") - 0.50) < 1e-6, "level 1 should be 0.50");
Assert(Math.Abs(DanmakuActivity.TargetTailRate(1, phase: "thinking") - 0.50) < 1e-6, "level 1 thinking should be 0.50");
Assert(Math.Abs(DanmakuActivity.TargetTailRate(2, tps: 10, phase: "writing") - 1.00) < 1e-6, "level 2 should be 1.00");
Assert(Math.Abs(DanmakuActivity.TargetTailRate(3, tps: 50, phase: "writing") - 1.00) < 1e-6, "level 3 should be 1.00");
Assert(Math.Abs(DanmakuActivity.TargetTailRate(4, tps: 90, phase: "writing") - 1.00) < 1e-6, "level 4 should be 1.00");

// 5. DanmakuWhaleAnimation: Form 2/3/4 mapping, real dsh-go 120x96 sprite sheets, AdvanceStep continuity
Assert(DanmakuWhaleAnimation.FormForLevel(0) == 2, "level 0 -> Form 2");
Assert(DanmakuWhaleAnimation.FormForLevel(1) == 2, "level 1 -> Form 2");
Assert(DanmakuWhaleAnimation.FormForLevel(2) == 2, "level 2 -> Form 2");
Assert(DanmakuWhaleAnimation.FormForLevel(3) == 3, "level 3 -> Form 3");
Assert(DanmakuWhaleAnimation.FormForLevel(4) == 4, "level 4 -> Form 4");

var form2 = DanmakuWhaleAnimation.LoadMaskSheet(2);
Assert(form2 is not null && form2.Frames.Length == 24, "Form 2 whale_2.png should load 24 frames");
Assert(form2!.FrameWidth == 120 && form2.FrameHeight == 96, "Form 2 frame size should be 120x96");
Assert(Math.Abs(form2.NativeFps - 1000.0 / 30.0) < 1e-6, "Form 2 native fps should be 1000/30");
Assert(form2.Frames[0].Length == 120 * 96 && form2.Frames[0].Any(a => a > 200), "Form 2 frame 0 should have opaque pixels");
Assert(!form2.Frames[0].SequenceEqual(form2.Frames[6]), "Form 2 frames should animate across cycle");

var form3 = DanmakuWhaleAnimation.LoadMaskSheet(3);
Assert(form3 is not null && form3.Frames.Length == 24, "Form 3 whale_3.png should load 24 frames");
Assert(form3!.FrameWidth == 120 && form3.FrameHeight == 96, "Form 3 frame size should be 120x96");
Assert(Math.Abs(form3.NativeFps - 50.0) < 1e-6, "Form 3 native fps should be 50 (20ms)");
Assert(form3.Frames[0].Any(a => a > 200), "Form 3 frame 0 should have opaque pixels");
Assert(!form3.Frames[0].SequenceEqual(form3.Frames[6]), "Form 3 frames should animate across cycle");

var form4 = DanmakuWhaleAnimation.LoadMaskSheet(4);
Assert(form4 is not null && form4.Frames.Length == 36, "Form 4 whale_4.png should load 36 frames");
Assert(form4!.FrameWidth == 120 && form4.FrameHeight == 96, "Form 4 frame size should be 120x96");
Assert(Math.Abs(form4.NativeFps - 50.0) < 1e-6, "Form 4 native fps should be 50 (20ms)");
Assert(form4.Frames[0].Any(a => a > 200), "Form 4 frame 0 should have opaque silhouette pixels");
Assert(form4.Frames[0].Any(a => a is >= 10 and <= 200), "Form 4 should preserve anti-aliased/afterimage translucent alpha");
Assert(!form4.Frames[0].SequenceEqual(form4.Frames[9]), "Form 4 twist frames should vary across cycle");

var step1 = DanmakuWhaleAnimation.AdvanceStep(0.50, 1.00, 10.0, 0.05, 24, DanmakuWhaleAnimation.Form2SpriteNativeFps);
Assert(step1.Rate > 0.50 && step1.Rate < 1.00, "AdvanceStep should smoothly damp rate toward target");
Assert(step1.Phase > 10.0, "AdvanceStep should advance phase continuously without resetting");
var stepForm4 = DanmakuWhaleAnimation.AdvanceStep(1.0, 1.0, 0.0, 0.02, 36, DanmakuWhaleAnimation.FastFormNativeFps);
Assert(stepForm4.Frame == 1, $"Form 4 at 50fps * 0.02s should advance 1 frame, got {stepForm4.Frame}");

const string official = "https://vi.ramirinko.top/api/danmaku/events";
Assert(new Uri(DanmakuStream.ResolveActiveStreamUrl(official, 3, "vi.ramirinko.top")).Host == "vi.ramirinko.top",
    "Ordinary stream failover excludes restricted IP");
Assert(new Uri(DanmakuStream.ResolveActiveStreamUrl(official, 0, "156.233.227.16")).Host == "156.233.227.16",
    "An explicitly selected direct IP remains available");
using (var http = new StreamFixture())
{
    http.Offline();
    using var stream = new DanmakuStream(http, http, () => official);
    stream.Start();
    await Task.Delay(120);
    Assert(http.Calls == 0, "Starting offline does not initiate a stream");
    http.Resume();
    var first = await http.Next();
    Assert(first.Connected && first.Session == http.Token && http.Calls == 1, "First heartbeat confirms the stream after resume");
    await http.ReaderWaiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
    http.Offline();
    await http.ReaderStopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await Task.Delay(1250);
    Assert(http.Calls == 1 && !http.Reports.Reader.TryPeek(out _), "Offline cancels the SSE read without reporting a failure or retrying");
    http.Resume();
    var second = await http.Next();
    Assert(second.Connected && second.Session == http.Token && second.Session != first.Session && http.Calls == 2,
        "A fresh network lifetime wakes the stream without waiting for backoff");
    stream.Dispose();
    stream.Dispose();
    Assert(!http.Subscribed, "Widget teardown unregisters network notifications");
}
using (var http = new StreamFixture { InvalidAttempts = 3 })
using (var stream = new DanmakuStream(http, http, () => official))
{
    stream.Start();
    Assert(!(await http.Next()).Connected && http.Calls == 3, "A full ring of rejected responses produces just one outage report");
    Assert((await http.Next()).Connected && http.Calls == 4, "A subsequent valid SSE clears the outage");
}
using (var http = new StreamFixture { DeniedAttempts = 1 })
using (var stream = new DanmakuStream(http, http, () => "https://fixture.test/api/danmaku/events"))
{
    stream.Start();
    Assert((await http.Next()).Connected && http.Calls == 2, "Permission denial is not a transport failure");
}

Console.WriteLine($"DanmakuChecks OK: {passed} assertions passed.");

sealed class StreamFixture : IHttpAccess, IPluginLog, IObservable<CancellationToken>,
    IProgress<(CancellationToken Session, bool Connected)>, IDisposable
{
    private CancellationTokenSource _session = new();
    private IObserver<CancellationToken>? _observer;
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);
    internal bool Subscribed => _observer is not null;
    internal int InvalidAttempts { get; init; }
    internal int DeniedAttempts { get; init; }
    internal CancellationToken Token => _session.Token;
    internal TaskCompletionSource ReaderWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReaderStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Channel<(CancellationToken Session, bool Connected)> Reports { get; } = Channel.CreateUnbounded<(CancellationToken, bool)>();
    internal Task<(CancellationToken Session, bool Connected)> Next() =>
        Reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    internal void Offline()
    {
        _session.Cancel();
        _observer?.OnNext(Token);
    }
    internal void Resume()
    {
        _session.Dispose();
        _session = new();
        _observer?.OnNext(Token);
    }
    public IDisposable Subscribe(IObserver<CancellationToken> observer)
    {
        _observer = observer;
        observer.OnNext(Token);
        return new Subscription(this);
    }
    private sealed class Subscription(StreamFixture owner) : IDisposable
    {
        public void Dispose() => owner._observer = null;
    }
    public void Report((CancellationToken Session, bool Connected) value) => Reports.Writer.TryWrite(value);
    public HttpClient CreateClient() => new(new Handler(this));
    public string DescribeRoute() => "local";
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? error = null) { }
    public void Dispose() => _session.Dispose();

    private sealed class Handler(StreamFixture owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref owner._calls);
            if (call <= owner.DeniedAttempts) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (call <= owner.InvalidAttempts)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not a stream") });
            var body = new StreamContent(new Heartbeat(owner));
            body.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    private sealed class Heartbeat(StreamFixture owner) : MemoryStream(": keepalive\n\n"u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await base.ReadAsync(buffer, cancellationToken);
            if (count != 0) return count;
            owner.ReaderWaiting.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { owner.ReaderStopped.TrySetResult(); }
            return 0;
        }
    }
}
