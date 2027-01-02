using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LauncherVI;

int checks = 0;
void Check(bool assertion, string test)
{
    if (!assertion) throw new InvalidOperationException(test);
    checks++;
}

var strings = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "launcher-strings.json")))!;
foreach (var (width, height) in new[] { (625, 248), (720, 320), (938, 429), (1322, 645), (1440, 760), (1920, 980) })
{
    var dial = SettingsDialLayout.Measure(width, height);
    Check(dial.Height <= height && dial.Pitch >= 64 && dial.Width <= width * .15,
        "The settings dial leaves room for the form and its focus visuals");
    var wideLabels = SettingsDialLayout.Measure(width, height, longLabels: true);
    Check(wideLabels.Height == dial.Height && wideLabels.Pitch == dial.Pitch && wideLabels.Sides == dial.Sides &&
          Math.Abs(wideLabels.Position(0).Y - dial.Position(0).Y) < .01, "Localization preserves the same centre and pitch");
    Check(width - wideLabels.Width - 32 >= 450, "Long labels leave room for the form");
    Check(dial.Inset(0) > 0 && dial.Inset(dial.Sides) == 0 && dial.Inset(-dial.Sides) == 0,
        "Retain the shallow curve");
    double gutter = Math.Max(width < 640 ? 16 : 24, (width - 1000) / 2d);
    double edge = SettingsDialLayout.RevealWidth(gutter);
    Check(edge <= gutter && edge is >= 16 and <= 24, "The hot strip never overlays settings controls");
    Check(edge == (width < 640 ? 16 : 24), "Use the full empty strip, capped on wide screens");
    foreach (var layout in new[] { dial, wideLabels })
    {
        double extra = layout.ExtraGutter(gutter);
        Check(gutter + extra == Math.Max(gutter, layout.Width + 8),
            "Move the form only as far as needed to clear the dial");
        Check(layout.ExtraGutter(layout.Width + 8) == 0 && layout.ExtraGutter(layout.Width + 24) == 0,
            "On wide windows the dial does not resize the form");
        Check(width - 2 * gutter - extra >= 450, "The field column fits at both ends of the reveal");
    }
    Check(dial.Tick(0, 0, 19, 19).Length > dial.Tick(4, 0, 19, 19).Length &&
        dial.Tick(4, 0, 19, 19).Alpha > dial.Tick(1, 0, 19, 19).Alpha, "The selected category has the strongest tick");
    Check(dial.Tick(-2, 0, 16, 32).Y == (dial.Tick(-4, 0, 16, 32).Y + dial.Tick(0, 0, 32, 16).Y) / 2,
        "Minor ticks stay evenly spaced between single and double-line icon centres");
    for (int slot = -dial.TickRadius + 4; slot <= dial.TickRadius; slot++)
    {
        Check(dial.Tick(slot, .5, 19, 19) == dial.Tick(slot - 4, -.5, 19, 19),
            "The arc is continuous when the selected category changes at a half step");
    }
    foreach (double turn in new[] { -.49, -.25, 0, .25, .49 })
    {
        for (int i = -dial.Sides; i <= dial.Sides; i++)
        {
            var tick = dial.Tick(i * 4, turn, 19, 19);
            var button = dial.Position(i - turn);
            Check(tick.Y == button.Y - 10 && tick.X >= 0 && tick.Length > 0 &&
                tick.X + tick.Length <= button.X - dial.CellWidth / 2 && tick.Alpha is >= 0 and <= 1,
                "Major ticks follow the icon centres without entering their hit areas");
        }
    }
    for (int i = -dial.Sides; i <= dial.Sides; i++)
    {
        var (cx, cy) = dial.Position(i);
        double pad = dial.CellWidth / 2;
        Check(cx >= pad && cx + pad <= dial.Width && cy >= dial.Pitch / 2 && cy + dial.Pitch / 2 <= dial.Height,
            "Every resting category is fully inside the dial");
        if (i == 0) continue;
        var adjacent = dial.Position(i - Math.Sign(i));
        Check(Math.Abs(adjacent.Y - cy) >= dial.Pitch && adjacent.X > cx,
            "Adjacent buttons do not overlap");
    }
}
var compactDial = SettingsDialLayout.Measure(600, 298);
foreach (double scale in new[] { 1, 1.25, 1.5625, 938d / 600, 1.875, 2 })
foreach (double inset in new[] { 16d, 24d, 114.5 })
foreach (double gap in new[] { 0d, .1, 12.34, 47.125, 90.45, 91 })
{
    double origin = inset * scale;
    double adjustment = SettingsDialLayout.PixelCorrection(gap, origin, scale);
    double left = origin + (gap + adjustment) * scale;
    Check(Math.Abs(left - Math.Round(left)) < .0001 && gap + adjustment >= 0 &&
          Math.Abs(adjustment * scale) < 1.5, "The dial moves only by whole screen pixels at fractional zoom");
}
Check(compactDial.ExtraGutter(16) == 85 && SettingsDialLayout.Measure(1024, 500).ExtraGutter(24) == 91,
    "Reserve only the missing part of the left gutter on compact and default windows");
Check(600 - compactDial.Width - 8 - 16 - 18 >= 460, "The compact update pane keeps its command row at 150%");
int fraction = 0;
Check(SettingsDialLayout.Snap(.5) == 1 && SettingsDialLayout.Snap(-.5) == -1 &&
    SettingsDialLayout.Snap(.49) == 0, "Preview and release agree on half steps");
Check(SettingsDialLayout.WheelSteps(ref fraction, -40) == 0 &&
    SettingsDialLayout.WheelSteps(ref fraction, -80) == 1 && fraction == 0, "Combine precision-wheel ticks");
Check(SettingsDialLayout.WheelSteps(ref fraction, 90) == 0 &&
    SettingsDialLayout.WheelSteps(ref fraction, -240) == 2 && fraction == 0, "Reverse direction without stale ticks");
Check(SettingsDialLayout.Wrap(-1, 14) == 13 && SettingsDialLayout.Wrap(29, 14) == 1 &&
    SettingsDialLayout.Distance(-13, 14) == 1 && SettingsDialLayout.Distance(13.25, 14) == -.75,
    "Wrap smoothly in both directions including a fractional drag");
foreach (int count in new[] { 1, 2, 3, 5, 6, 7, 9, 14, 42, 501 })
{
    bool roundTrip = true;
    for (int step = -2 * count; step <= 2 * count; step++)
    {
        int current = SettingsDialLayout.Wrap(step, count);
        double delta = SettingsDialLayout.Distance(step, count);
        roundTrip &= current >= 0 && current < count && Math.Abs(delta) <= count / 2d &&
            SettingsDialLayout.Wrap((int)delta, count) == current;
    }
    Check(roundTrip, $"Nearest arc, half-turn and wraparound for {count} rows");
}
foreach (var (height, sides) in new[] { (264, 1), (349, 1), (350, 2), (495, 2), (496, 3), (810, 3) })
{
    var dial = SettingsDialLayout.Measure(900, height);
    Check(dial.Sides == sides && dial.Height <= height - 20, "Small windows retain whole dial rows");
}

foreach (var (width, columns) in new[] { (340, 1), (400, 2), (582, 2), (660, 3), (770, 4), (887, 4), (888, 5), (950, 5), (1120, 5) })
{
    foreach (var scale in new[] { 1, 1.25, 1.5, 2 })
    {
        var layout = SettingsOverviewLayout.Measure(width, 226, 14, scale);
        Check(layout.Columns == columns && layout.Rows == (14 + columns - 1) / columns &&
            layout.IconBesideText == (columns <= 3), $"Responsive categories at {width} DIP and {scale}x");
        Check(layout.TileMinHeight >= (layout.IconBesideText ? 56 : 108) &&
            layout.TileMinHeight * layout.Rows > 226, "Short viewports scroll without hiding labels or icons");
        Check(layout.Below(-1, 14) == 0 && layout.Below(13, 14) == 13 &&
            layout.Below(13 - columns, 14) == 13, "Down enters the grid and reaches the final row");
        int lastRow = (layout.Rows - 1) * columns;
        Check(layout.Below(lastRow, 14) == lastRow && layout.Below(lastRow - 1, 14) == 13,
            "Down respects incomplete rows");
        var tall = SettingsOverviewLayout.Measure(width, 600, 14, scale);
        Check(tall.Columns == columns && tall.Rows == layout.Rows, "Height changes preserve columns");
    }
}

foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
{
    var album = SettingsOverviewLayout.Measure(955, 437, 14, scale, "album");
    Check(album.Columns == 5 && album.Rows == 3 && album.Below(9, 14) == 13 &&
        3 * album.TileMinHeight + 2 * album.RowGap <= 437, "Three illustrated rows fit the desktop viewport");
    Check(album.Track(10, 14) == 1 && album.Track(13, 14) == 7 && album.TrackSpan == 2,
        "Four album cards occupy eight of ten tracks with equal margins");
    var narrow = SettingsOverviewLayout.Measure(575, 281, 14, scale, "album");
    Check(narrow.Columns == 3 && narrow.Rows == 5 && narrow.Below(11, 14) == 13,
        "Short albums keep the final category keyboard accessible");
    foreach (int width in new[] { 250, 390, 575, 710, 824 })
    {
        var grid = SettingsOverviewLayout.Measure(width, 330, 14, scale, "album");
        int start = (grid.Rows - 1) * grid.Columns;
        Check(grid.Track(start, 14) + grid.Track(13, 14) + grid.TrackSpan == grid.Columns * 2,
            "Partial row stays centered");
        for (int i = start; i < 14; i++)
            Check(grid.Below(grid.Above(i, 14), 14) == i, "Up and Down return to the same album entry");
    }
}
var medium = SettingsOverviewLayout.Measure(904, 394, 14, 1.5);
Check(medium.Columns == 5 && medium.Rows == 3 && medium.TileMinHeight * 3 + medium.RowGap * 2 <= 394,
    "All 14 categories fit in three rows in a 1440 x 810 window at 150%");

var compact = SettingsOverviewLayout.Measure(584, 248, 14, 1.5);
double unusedPixels = (248 - compact.TileMinHeight * 4 - compact.RowGap * 3) * 1.5;
Check(compact.Columns == 2 && unusedPixels is >= 0 and < 4,
    "Four complete rows fit the 960 x 540 window at 150%");

Check(SettingsOverviewLayout.ScrollBarWidth >= 12, "The native scrollbar has a full mouse target");
foreach (double width in new double[] { 420, 625, 767, 768, 1010, 1600 })
{
    var side = SettingsOverviewLayout.CategoryStrip("sidebar", width);
    Check(width < 768 ? side == (0, 52) :
        side.Width is >= 212 and <= 264 && width - side.Width >= 540 && side.Height == 0,
        $"Side navigation keeps the fields usable at {width}");
    Check(SettingsOverviewLayout.CategoryStrip("tabs", width) == (0, 52),
        $"Horizontal categories never take width away from settings at {width}");
    foreach (string? preset in new[] { null, "native", "tiles", "list" })
        Check(SettingsOverviewLayout.CategoryStrip(preset, width) == default,
            $"Ordinary detail pages keep the whole viewport at {width}");
}
foreach (var width in new[] { 320d, 480d, 625d, 720d, 960d, 1440d, 2160d })
{
    foreach (bool inlineBack in new[] { false, true })
    {
        var tiles = SettingsOverviewLayout.Frame(width, inlineBack, "tiles");
        var list = SettingsOverviewLayout.Frame(width, inlineBack, "list");
        foreach (var frame in new[] { tiles, list })
        {
            Check(frame.Left >= (inlineBack ? 62 : 12) && frame.Right >= 4 &&
                Math.Abs(frame.Left + frame.Width + SettingsOverviewLayout.ScrollBarWidth + frame.Right - width) < .01,
                $"The scrollbar fits beside the search and category column at {width}, inline back {inlineBack}");
        }
        Check(tiles.Width <= 808 && (inlineBack || Math.Abs(tiles.Left - tiles.Right - SettingsOverviewLayout.ScrollBarWidth) < .01),
            "Tile group is centered and width bounded");
        Check(list.Width <= 608 && (width < 960 || list.Width == 608 && list.Left < list.Right), "List is narrow and left aligned");
    }
}
foreach (var (width, columns) in new[] { (290, 1), (491, 1), (492, 2), (575, 2), (808, 2), (1280, 2) })
{
    foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
    {
        var tiles = SettingsOverviewLayout.Measure(width, 349, 14, scale, "tiles");
        var list = SettingsOverviewLayout.Measure(width, 349, 14, scale, "list");
        Check(tiles.Columns == columns && tiles.Rows == 14 / columns && tiles.IconBesideText &&
            tiles.TileMinHeight is >= 56 and <= 62 && tiles.RowGap == 6, "Equal slab keys retain labels and icons");
        Check(list.Columns == 1 && list.Rows == 14 && list.IconBesideText && list.RowGap == 0 &&
            list.TileMinHeight is >= 49 and <= 54, "List keeps full-width rows with single thin dividers");
        foreach (var layout in new[] { tiles, list })
        {
            Check(layout.Rows * layout.TileMinHeight + layout.RowGap * (layout.Rows - 1) > 349,
                "Small windows scroll instead of clipping text");
            Check(layout.Below(-1, 14) == 0 && layout.Below(13 - layout.Columns, 14) == 13 &&
                layout.Below(13, 14) == 13, "Search and arrow keys can reach the last skinned entry");
        }
        Check(SettingsOverviewLayout.Measure(width, 349, 14, scale, "native") ==
            SettingsOverviewLayout.Measure(width, 349, 14, scale), "Native layout remains unchanged");
    }
}
var compactTiles = SettingsOverviewLayout.Measure(SettingsOverviewLayout.Frame(625, false, "tiles").Width, 242, 14, 1.5, "tiles");
Check(compactTiles.Columns == 2 && compactTiles.TileMinHeight * 4 + 3 * compactTiles.RowGap <= 242,
    "Two columns and four full rows fit the compact preview before wrapping");
var wideTiles = SettingsOverviewLayout.Measure(SettingsOverviewLayout.Frame(1010, false, "tiles").Width, 436, 14, 1.5, "tiles");
Check(wideTiles.Rows == 7 && wideTiles.TileMinHeight * 7 + 6 * wideTiles.RowGap <= 436,
    "All fourteen compact tiles fit the desktop preview before wrapping");
Check(SettingsOverviewLayout.Frame(625, false, "tiles").Width == 575 &&
      SettingsOverviewLayout.Frame(1010, false, "list").Width == 608, "The track leaves the preview widths unchanged");
Check(SettingsOverviewLayout.ScrollRange(240, 0, 0) == default &&
      SettingsOverviewLayout.ScrollRange(0, 480, 0) == default, "Hide the scrollbar for an empty viewport or no overflow");
Check(SettingsOverviewLayout.ScrollRange(240, 480, -1) == (480, 240, 0) &&
      SettingsOverviewLayout.ScrollRange(240, 480, 240) == (480, 240, 240) &&
      SettingsOverviewLayout.ScrollRange(240, 480, 500) == (480, 240, 480), "Thumb and page steps use viewport units and clamp overscroll");
Check(SettingsOverviewLayout.ScrollRange(300, 12.5, 480) == (12.5, 300, 12.5),
    "Resizing near the end clamps the scrollbar to the new fractional extent");
foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
{
    var text = strings[language];
    var summaries = text.Where(row => row.Key.StartsWith("settingsOverview", StringComparison.Ordinal)).ToArray();
    Check(summaries.Length == 14 && summaries.All(row => !string.IsNullOrWhiteSpace(row.Value) &&
        row.Value.Length <= 36 && !row.Value.Contains('\u00b7')), language + " compact overview labels");
    Check(text["settingsOverviewSaves"] != text["savesDescription"] &&
          text["settingsOverviewRepository"] != text["repoManageDescription"], language + " separate short management labels");
}
if (args.Contains("--overview"))
{
    Console.WriteLine($"{checks} settings overview checks passed.");
    return;
}

foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
{
    var text = strings[language];
    var cachePolicy = text["gameDirDownloadsHint"];
    Check(cachePolicy.Contains("30") && cachePolicy.Contains("1 GiB") && cachePolicy.Contains("768 MiB"),
        language + " download cache explains the age limit, threshold and cleanup target");
    var cacheResult = string.Format(text["gameDirDownloadsResult"], 13, 27, "4096 B");
    Check(cacheResult.Contains("13") && cacheResult.Contains("27") && cacheResult.Contains("4096 B"),
        language + " download cleanup reports removed, skipped and recovered space");
    foreach (var key in new[] { "themeColorFollowWallpaper", "skinTheme", "skinAnimations", "wallpaperSearchPlaceholder",
        "backgroundCity", "skinSourceLauncher", "skinSourceEngine", "backgroundSourceCustom", "themeKeySoundOff",
        "skinSourceLabel", "skinSounds", "skinEditLayout", "skinRestoreTheme", "skinBrowseWorkshop", "skinLockedByTheme",
        "skinRadius", "skinThemesSection", "skinFollowTheme", "skinMotionPage", "skinMotionDialog", "skinMotionControl",
        "skinMotionNative", "skinMotionNone", "skinMotionFade", "skinMotionSlide", "skinMotionClassic", "skinMotionLayers",
        "skinMotionCoast", "skinMotionBlocks", "settingsDial", "settingsDialHelp" })
        Check(!string.IsNullOrWhiteSpace(text[key]), language + " localized " + key);
    Check(strings["zh-CN"].Keys.Where(k => k.StartsWith("settingsDial", StringComparison.Ordinal))
        .All(k => text.TryGetValue(k, out string? value) && !string.IsNullOrWhiteSpace(value) && value != k),
        language + " has accessible category help");
    Check(!text.ContainsKey("themeColorOverrideGroup") && !text.ContainsKey("themePackColorFormat") &&
          !text.ContainsKey("themePackColorNone"), language + " no obsolete pack colors in search");
    Check(text["skinLockedByTheme"].Contains("{0}") && text["skinRadius"].Contains("{0}"),
          language + " names the theme controlling a setting and its radius");
    foreach (string key in new[] { "accentPickerPalette", "accentPickerSample", "accentPickerSampling", "accentPickerFailed",
                                   "accentPickerAutomatic", "accentPickerLabel", "confirm", "cancel" })
        Check(!string.IsNullOrWhiteSpace(text[key]), language + " custom background colors " + key);
    string page = text["general"];
    int activations = 0;
    void Activate() => activations++;
    var window = new SettingSearchResult(0, page, text["settingsRememberWindowBounds"],
        text["settingsRememberWindowBoundsDescription"], Activate);
    var tray = new SettingSearchResult(0, page, text["settingsTrayCloseLabel"], "", Activate, text["settingsTrayCloseTray"]);
    var gameExit = new SettingSearchResult(0, page, text["settingsGameExitLabel"], text["settingsGameExitDescription"],
        Activate, string.Join(" ", text["settingsGameExitShow"], text["settingsGameExitQuit"]));
    var cleanup = new SettingSearchResult(0, page, text["memoryCleanupLabel"], text["memoryCleanupDescription"],
        Activate, string.Join(" ", text["memoryCleanupOff"], text["memoryCleanupLow"], text["memoryCleanupAlways"]));
    List<SettingSearchResult> items =
    [
        new(0, page, page, text["settingsOverviewGeneral"], null, window.Title),
        window, tray,
        new(1, text["notifications"], text["noticeQuietMode"], text["noticeQuietHelp"], Activate),
        new(2, text["precompile"], text["precompileOnLaunchLabel"], "", Activate),
        gameExit, cleanup
    ];
    SettingSearchResult[] Search(string query) => SettingSearchResult.Find(items, query);
    Check(Search(window.Title)[0] == window, language + " exact setting before category keyword");
    Check(Search(page + "　" + window.Title)[0] == window, language + " category and label");
    Check(Search(window.Description).Contains(window), language + " description");
    Check(Search(tray.Keywords).Contains(tray), language + " fixed choice");
    Check(Search(gameExit.Title).First() == gameExit && Search(gameExit.Description).Contains(gameExit) &&
        Search(text["settingsGameExitShow"]).Contains(gameExit) && Search(text["settingsGameExitQuit"]).Contains(gameExit),
        language + " find the game exit preference by its title, description and either action");
    Check(Search(cleanup.Title).First() == cleanup && Search(cleanup.Description).Contains(cleanup) &&
        new[] { "memoryCleanupOff", "memoryCleanupLow", "memoryCleanupAlways" }
            .All(key => Search(text[key]).Contains(cleanup)),
        language + " find memory cleanup by title, description and all three choices");
    foreach (string key in new[] { "settingsGameExitSaveFailed", "gameExitCloudFailedTitle", "gameExitCloudFailedBody",
        "gameExitCloudRetry", "gameExitAnyway", "gameExitReturn", "gameExitCloudUnavailable" })
        Check(!string.IsNullOrWhiteSpace(text[key]) && text[key] != key, language + " localized " + key);
    Check(Search(items[3].Title)[0] == items[3], language + " notification");
    Check(Search(items[4].Title)[0] == items[4], language + " switch header");
    foreach (var (key, help) in new[] { ("savesSection", "settingsOverviewSaves"), ("repositorySection", "settingsOverviewRepository") })
    {
        string name = text[key];
        var related = new SettingSearchResult(0, page, window.Title + " " + name, window.Description, Activate);
        var direct = new SettingSearchResult(1, name, name, text[help], null);
        Check(SettingSearchResult.Find([related, direct], name).First() == direct,
            language + " open " + key + " before a partial title match");
        var field = new SettingSearchResult(11, text["updates"], name, "", Activate, "internal-keyword");
        var other = new SettingSearchResult(2, text["account"], name, text[help], Activate);
        Check(SettingSearchResult.Find([field, related, other, direct], name).SequenceEqual([direct, field, other, related]),
            language + " exact " + key + " page before same-name fields in original order");
        Check(SettingSearchResult.Find([field, direct], name[..1]).SequenceEqual([field, direct]),
            language + " partial " + key + " preserves original order");
        Check(field.ToString() == name + "\n" + text["updates"] &&
              direct.ToString() == name + "\n" + text[help] && other.ToString() == name + "\n" + other.Context,
            language + " spoken " + key + " result contains only title and context");
    }
    foreach (string key in new[] { "precompileAdvancedHeading", "aiAdvancedToolPermissions", "precompileJobsLabel", "aiAllowExtraInstallLabel" })
    {
        var option = new SettingSearchResult(8, page, text[key], "", Activate);
        items.Add(option);
        Check(!string.IsNullOrWhiteSpace(option.Title) && Search(option.Title)[0] == option,
            language + " folded option " + key);
    }
    Check(Search(page)[0] == items[0], language + " category");
    Check(Search("  ").Length == 0 && Search("nonexistent_7953").Length == 0, language + " empty");
    var plugin = new SettingSearchResult(1, text["notifications"], "Plugin event", "Update ready", Activate);
    items.Add(plugin);
    Check(Search("UPDATE  plugin").Single() == plugin, language + " dynamic registration and case");
    items.Remove(plugin);
    Check(Search("UPDATE plugin").Length == 0, language + " unregister");
    Check(activations == 0, language + " search side effects");
    Search(window.Title)[0].Reveal!();
    Check(activations == 1, language + " activate only selected entry");
}
// A new editable XAML field needs a searchable caption. Keep this check headless
// so it also runs on machines without the Windows App Runtime.
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root != null && !File.Exists(Path.Combine(root.FullName, "LauncherVI.csproj"))) root = root.Parent;
if (root == null) throw new InvalidOperationException("Run this check from the launcher checkout.");
XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
foreach (var pane in new[] { "SettingsPane", "PrecompilePane", "GameDirectoryPane", "ConnectionPane",
                             "AiIntegrationPane", "UpdatePane", "LaunchParamsPane" })
{
    string folder = Path.Combine(root.FullName, "src", pane == "ConnectionPane" ? "Connection" : "Settings");
    var elements = XDocument.Load(Path.Combine(folder, pane + ".xaml")).Descendants().ToArray();
    if (pane == "AiIntegrationPane")
    {
        var modes = elements.Where(e => (string?)e.Attribute("GroupName") == "AiServiceModeGroup").ToArray();
        Check(modes.Length == 2 && modes[0].Parent == modes[1].Parent &&
              modes[0].Parent?.Name.LocalName == "LauncherRankBadgeWrapPanel" &&
              modes.All(e => (string?)e.Attribute("Checked") == "ModeRadio_Checked"),
              "AI mode choices wrap as a group when the dial narrows the form");
    }
    if (pane == "SettingsPane")
    {
        XElement Named(string id) => elements.Single(e => (string?)e.Attribute(x + "Name") == id);
        var gameExit = Named("GameExitComboBox");
        Check(gameExit.Name.LocalName == "LauncherComboBox" &&
              (string?)gameExit.Attribute("AutomationProperties.AutomationId") == "GameExitComboBox" &&
              gameExit.Ancestors().Contains(Named("GeneralSettingsContent")) &&
              gameExit.Elements().Select(e => (string?)e.Attribute("Tag")).SequenceEqual(["show", "exit"]) &&
              Named("GameExitLabel").Parent == Named("GameExitDescription").Parent &&
              Named("GameExitLabel").Parent?.Parent == gameExit.Parent,
              "General provides one labeled, non-wheel game exit picker with the safe choice first");
        var cleanup = Named("MemoryCleanupComboBox");
        Check(cleanup.Name.LocalName == "LauncherComboBox" &&
              (string?)cleanup.Attribute("AutomationProperties.AutomationId") == "MemoryCleanupComboBox" &&
              cleanup.Ancestors().Contains(Named("GeneralSettingsContent")) &&
              cleanup.Elements().Select(e => (string?)e.Attribute("Tag")).SequenceEqual(["off", "low", "always"]) &&
              Named("MemoryCleanupLabel").Parent == Named("MemoryCleanupDescription").Parent &&
              Named("MemoryCleanupLabel").Parent?.Parent == cleanup.Parent &&
              Named("MemoryCleanupSaveError").Parent == cleanup.Parent,
              "General offers a labeled three-way memory policy and an inline save error");
        var host = Named("DialHost");
        var gutter = Named("DialGutter");
        Check(gutter.Parent == Named("ContentArea") && (string?)gutter.Attribute("Width") == "0" &&
              (string?)gutter.Attribute("IsHitTestVisible") == "False",
              "The dial reserves no space or hit area at rest");
        Check((string?)gutter.Attribute("UseLayoutRounding") == "False",
              "Avoid a second round to monitor DPI after accounting for viewport zoom");
        Check((string?)Named("DetailBody").Attribute("Grid.ColumnSpan") == "3" &&
              Named("DetailSearchButton").Parent == gutter.Parent && Named("DetailOptions").Parent == gutter.Parent &&
              (string?)Named("DetailSearchButton").Attribute("Grid.Column") == "2" &&
              (string?)Named("DetailOptions").Attribute("Grid.Column") == "3",
              "Search and more keep dedicated columns at the fixed right edge");
        foreach (string id in new[] { "CategoryHeader", "DetailBody" })
            Check(Named(id).Parent == gutter.Parent && (string?)Named(id).Attribute("Grid.Column") == "1" &&
                  !Named(id).AncestorsAndSelf().TakeWhile(e => e != Named("DetailPane"))
                      .Any(e => e.Elements().Any(p => p.Name.LocalName.EndsWith(".RenderTransform"))),
                  "The dial moves the left gutter without transforming the header or the form");
        Check((string?)host.Attribute("Visibility") == "Collapsed" &&
              (string?)Named("DialEdge").Attribute("Visibility") == "Collapsed" &&
              (string?)host.Attribute("PointerWheelChanged") == "Dial_Wheel" &&
              host.Ancestors().All(parent => parent.Attribute("PointerWheelChanged") == null),
              "The hidden dial alone receives its wheel gesture");
        Check(!elements.Any(e => (string?)e.Attribute(x + "Name") == "DialBack") &&
              !host.Descendants().Any(e => e.Name.LocalName == "Button") &&
              strings.Values.All(table => !table.ContainsKey("settingsDialBack")),
              "The category dial does not offer a second level");
        Check(Named("DialSlide").Ancestors().Contains(Named("CategoryDial")) &&
              (string?)Named("DialEdge").Attribute("PointerEntered") == "DialEdge_Entered",
              "Only the inner canvas moves so hit testing is stable during entry");
        string dialCode = File.ReadAllText(Path.Combine(folder, "SettingsPane.xaml.cs"));
        Check(dialCode.Contains("DialHost.AddHandler(UIElement.RightTappedEvent") &&
              dialCode.Contains("RightTappedEventHandler(Dial_RightTapped), true)"),
              "The dial handles secondary clicks including those handled by its child buttons");
        Check(new[] { "PointerPressed", "PointerMoved", "PointerReleased", "PointerCanceled", "PointerCaptureLost" }
              .All(name => Named("CategoryDial").Attribute(name) != null), "Drag and capture cancellation stay on the stationary canvas");
        var overview = Named("OverviewTiles");
        var categories = overview.Elements().Where(e => e.Name.LocalName == "Button").ToArray();
        Check(categories.Length == 14 && categories.Select(c => (string?)c.Attribute("Tag")).Distinct().Count() == 14,
            "One responsive grid for all fourteen categories");
        foreach (var button in categories)
        {
            string id = (string)button.Attribute(x + "Name")!;
            Check((string?)button.Attribute("Click") == "CategoryButton_Click" &&
                (string?)button.Attribute("AutomationProperties.AutomationId") == "Settings" + id &&
                strings.Values.All(lang => lang.ContainsKey("settingsOverview" + id[..^"Button".Length])),
                id + " has the standard command, stable accessible id and dedicated summary");
        }
        Check((string?)Named("SavesButton").Attribute("Tag") == "savesSection" &&
            (string?)Named("RepositoryButton").Attribute("Tag") == "repositorySection" &&
            !File.ReadAllText(Path.Combine(folder, "SettingsPane.xaml.cs")).Contains("=> ShellPage.Launch,"),
            "Management categories route to settings details");
        var scroller = Named("CategoryScroll");
        Check(overview.Ancestors().Contains(scroller) && (string?)scroller.Attribute("VerticalScrollMode") == "Enabled" &&
            (string?)scroller.Attribute("VerticalScrollBarVisibility") == "Auto" &&
            !Named("NavSearchBox").Ancestors().Contains(scroller), "Scroll the grid independently of search");
        Check(Named("ThemeComboBox").Elements().Select(e => (string?)e.Attribute("Tag"))
            .SequenceEqual(new[] { "Light", "Dark", "System" }), "Light/dark mode stays independent of accent selection");
        Check(Named("ThemeCard").ElementsAfterSelf().First() == Named("WindowStyleCard") &&
              !Named("WallpaperAccentRow").Ancestors().Contains(Named("PersonalizationMainPanel")),
              "Personalization has no global accent selector");
        var accentRow = Named("WallpaperAccentRow");
        foreach (var id in new[] { "WallpaperAccentButton", "WallpaperAccentSampleButton", "WallpaperAccentResetButton", "WallpaperAccentEditor" })
            Check(Named(id).Ancestors().Contains(accentRow), id + " follows custom background visibility");
        Check((string?)Named("WallpaperAccentEditor").Attribute("Visibility") == "Collapsed",
            "Only open the editor for an explicit color action");
        var detail = Named("WallpaperContent");
        var packs = Named("LauncherThemeOptions");
        var summary = Named("BackgroundSummaryButton");
        var animation = Named("AnimationSummaryButton");
        var motion = Named("AnimationContent");
        var bodies = Named("AppearanceDialogParts");
        Check(summary.Parent == Named("PersonalizationMainPanel") && summary.ElementsAfterSelf().Take(4).SequenceEqual(
            new[] { Named("ThemeCard"), Named("WindowStyleCard"), animation, Named("ThemeKeySoundCard") }),
            "One theme entry with independent window, animation and sound preferences");
        Check((string?)summary.Attribute("Click") == "BackgroundSummaryButton_Click" &&
            (string?)animation.Attribute("Click") == "AnimationSummaryButton_Click", "Separate dialog commands");
        Check(detail.Parent == bodies && motion.Parent == bodies && packs.Parent == detail &&
            (string?)bodies.Attribute("Visibility") == "Collapsed", "Dialog controls stay off the page");
        Check(!bodies.Descendants().Any(e => e.Name.LocalName == "ScrollViewer"), "Only native dialog scrolling");
        var desktop = elements.Single(e => (string?)e.Attribute(x + "Key") == "MaterialDesktop").Elements().Single();
        var canvas = desktop.Elements().Single();
        Check(desktop.Name.LocalName == "Viewbox" && (string?)desktop.Attribute("Stretch") == "Uniform" &&
            (int)canvas.Attribute("Width")! * 9 == (int)canvas.Attribute("Height")! * 16,
            "Launcher wallpaper previews scale their 16:9 desktop uniformly");
        var tiles = Named("LauncherWallpaperTiles");
        Check((int?)tiles.Attribute("MaxWidth") == 688 && (int?)tiles.Attribute("ColumnSpacing") == 8,
            "Launcher wallpaper grid leaves room for both label rows at the standard dialog size");
        Check(Named("WallpaperGalleryScroller").Ancestors().Contains(detail) &&
            elements.Any(e => e.Name.LocalName == "ItemsRepeater" &&
                (string?)e.Attribute("ElementPrepared") == "WallpaperTile_Prepared" &&
                (string?)e.Attribute("ElementClearing") == "WallpaperTile_Clearing"), "Reuse and release gallery tiles");
        Check(Named("WallpaperScanButton").Parent == Named("WallpaperSearchBox").Parent &&
            Named("WallpaperFilterImageButton").Parent == Named("WallpaperWeToolbar"), "Group search with refresh and filter images");
        foreach (string id in new[] { "ActiveThemePackComboBox", "ThemePackInstallButton", "ThemePackRemoveButton",
                     "ThemePackOpenWorkshopButton", "ThemeLayoutButton" })
            Check(Named(id).Ancestors().Contains(packs), id + " belongs only to launcher themes");
        Check(Named("ThemeKeySoundComboBox").Ancestors().Contains(Named("ThemeKeySoundCard")),
            "Interface sounds can be chosen independently of the active source");
        foreach (var group in new[] { "Intro", "Loading", "Page", "Dialog", "Control" })
        {
            var field = Named(group + "MotionComboBox");
            Check(field.Ancestors().Contains(motion) && (string?)field.Attribute("SelectionChanged") == "MotionPreset_SelectionChanged"
                && Named(group + "MotionLabel").Parent == field.Parent, group + " has a discoverable animation override");
        }
        foreach (string id in new[] { "ThemePackPreviewIntroButton", "ThemePackPreviewLoadingButton", "MotionEffectsCard" })
            Check(Named(id).Ancestors().Contains(motion), id + " belongs only to animation settings");
        foreach (string name in new[] { "Theme", "WindowStyle" })
            Check(Named(name + "LockHint").Ancestors().Contains(Named(name + "Card")) &&
                (string?)Named(name + "LockHint").Attribute("Visibility") == "Collapsed",
                name + " reserves a reason for a skin lock");
        var workshop = Named("LauncherGroup");
        Check(workshop.Elements().Select(e => (string?)e.Attribute("Tag")).SequenceEqual(
            new[] { "workshopSection", "modsSection", "pluginsSection", "themesSection" }) &&
            (string?)Named("ThemeManagementButton").Attribute("Click") == "CategoryButton_Click",
            "Single workshop navigation with a fourth theme management entry");
        Check(Named("WallpaperAccentRow").Ancestors().Contains(Named("ActiveWallpaperRow")) &&
            Named("WallpaperAccentButton").Ancestors().Contains(detail) &&
            Named("WallpaperAccentResetButton").Ancestors().Contains(detail) &&
            (string?)Named("WallpaperAccentRow").Attribute("Visibility") == "Collapsed" &&
            !elements.Any(e => (string?)e.Attribute(x + "Name") == "WallpaperAccentComboBox"),
            "Only custom backgrounds expose a palette and reset, with no preset selector");
        Check(!bodies.Descendants().Any(e =>
            (string?)e.Attribute(x + "Name") is "ThemeColorOverrideToggle" or "ThemePackColorSwatch" or "ThemePackColorValue"),
            "Theme packs do not expose a color override");
    }
    if (pane is "AiIntegrationPane" or "PrecompilePane")
    {
        string fieldName = pane == "PrecompilePane" ? "JobsBox" : "AllowExtraInstallToggle";
        var advanced = elements.Single(e => (string?)e.Attribute(x + "Name") == fieldName)
            .Ancestors().Single(e => e.Name.LocalName == "Expander");
        Check((string?)advanced.Attribute("IsExpanded") == "False", pane + " advanced group initially collapsed");
    }
    var labels = elements.Where(e => e.Name.LocalName == "TextBlock")
        .Select(e => (string?)e.Attribute(x + "Name")).OfType<string>().ToHashSet();
    string code = string.Join("\n", Directory.GetFiles(folder, pane + ".*cs").Select(File.ReadAllText));
    string launchSearch = pane == "LaunchParamsPane" ? File.ReadAllText(Path.Combine(folder, pane + ".Search.cs")) : "";
    foreach (var field in elements.Where(e => e.Name.LocalName is "ToggleSwitch" or "NumberBox" or "TextBox"
        or "PasswordBox" or "Slider" or "CheckBox" or "LauncherComboBox" or "ComboBox" or "RadioButton"))
    {
        string name = (string?)field.Attribute(x + "Name") ?? "";
        if (name == "NavSearchBox" || (string?)field.Attribute("IsReadOnly") == "True") continue;
        if (pane == "LaunchParamsPane")
        {
            // Draft argument name and value share an indexed section.
            if (name is "NewSetName" or "NewSetValue") continue;
            Check(launchSearch.Contains(", " + name + ","),
                "Missing launch search target " + name);
            continue;
        }
        string stem = Regex.Replace(name, "(Toggle|ComboBox|Box|Selector|Slider|Radio)$", "");
        if (name == "CompactBackgroundSources")
        {
            Check(code.Contains("SetName(CompactBackgroundSources, _text(\"skinSourceLabel\"))") &&
                code.Contains("() => EngineSource"), "Compact background sources have the same search targets");
            continue;
        }
        if (name == "ActiveThemePackComboBox")
        {
            Check(code.Contains("SetName(ActiveThemePackComboBox, _text(\"skinSourceLauncher\"))") &&
                code.Contains("() => LauncherSource"), "The theme selector has a localized name and a direct search entry");
            continue;
        }
        if (name == "WallpaperSearchBox")
        {
            Check(code.Contains("SetName(WallpaperSearchBox, _text(\"wallpaperSearchPlaceholder\"))") &&
                code.Contains("Add(_text(\"wallpaperSearchPlaceholder\"), BackgroundSummaryLabel.Text, () => WallpaperSearchBox)") &&
                strings.Values.All(lang => !string.IsNullOrWhiteSpace(lang["wallpaperSearchPlaceholder"])),
                "Wallpaper search has a localized accessible name and explicit search entry");
            continue;
        }
        bool covered = labels.Contains(stem + "Label") || labels.Contains(stem + "Title") ||
            Regex.IsMatch(code, $@"Set(LabeledBy|Name)\({name}, \w+(Label|Title|Heading)(\.Text)?\)") ||
            code.Contains(name + ".Header =") || code.Contains("GetName(" + name + ")") ||
            field.Name.LocalName is "RadioButton" or "CheckBox";
        Check(name.Length > 0 && covered, $"Missing searchable label for {pane}.{name}");
    }
}
Console.WriteLine($"{checks} settings search checks passed.");
