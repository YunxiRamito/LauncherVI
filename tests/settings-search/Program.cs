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
foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
{
    var text = strings[language];
    foreach (var key in new[] { "themeColorFollowWallpaper", "appearanceAccountThemeColor", "launcherAccentFollowCurrent", "background", "themePacksHeading", "wallpaperSearchPlaceholder", "wallpaperAccentLabel",
        "backgroundCity", "backgroundSourceLauncher", "backgroundSourceEngine", "backgroundSourceCustom", "themeKeySoundOff" })
        Check(!string.IsNullOrWhiteSpace(text[key]), language + " localized " + key);
    Check(!text.ContainsKey("themeColorOverrideGroup") && !text.ContainsKey("themePackColorFormat") &&
          !text.ContainsKey("themePackColorNone"), language + " no obsolete pack colors in search");
    Check(!text.ContainsKey("themePackConfirmRemoveTitle") && !text.ContainsKey("themePackConfirmRemoveBody"),
          language + " direct pack removal");
    string page = text["general"];
    int activations = 0;
    void Activate() => activations++;
    var window = new SettingSearchResult(0, page, text["settingsRememberWindowBounds"],
        text["settingsRememberWindowBoundsDescription"], Activate);
    var tray = new SettingSearchResult(0, page, text["settingsTrayCloseLabel"], "", Activate, text["settingsTrayCloseTray"]);
    List<SettingSearchResult> items =
    [
        new(0, page, page, text["settingsOverviewGeneral"], null, window.Title),
        window, tray,
        new(1, text["notifications"], text["noticeQuietMode"], text["noticeQuietHelp"], Activate),
        new(2, text["precompile"], text["precompileOnLaunchLabel"], "", Activate)
    ];
    SettingSearchResult[] Search(string query) => SettingSearchResult.Find(items, query);
    Check(Search(window.Title)[0] == window, language + " exact setting before category keyword");
    Check(Search(page + "　" + window.Title)[0] == window, language + " category and label");
    Check(Search(window.Description).Contains(window), language + " description");
    Check(Search(tray.Keywords).Contains(tray), language + " fixed choice");
    Check(Search(items[3].Title)[0] == items[3], language + " notification");
    Check(Search(items[4].Title)[0] == items[4], language + " switch header");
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
    if (pane == "SettingsPane")
    {
        XElement Named(string id) => elements.Single(e => (string?)e.Attribute(x + "Name") == id);
        Check(Named("ThemeComboBox").Elements().Select(e => (string?)e.Attribute("Tag"))
            .SequenceEqual(new[] { "Light", "Dark", "System" }), "Light/dark mode stays independent of accent selection");
        Check(Named("ThemeCard").ElementsAfterSelf().First() == Named("WallpaperAccentRow") &&
              Named("WallpaperAccentRow").Parent == Named("PersonalizationMainPanel"), "Global accent just below theme mode");
        var detail = Named("WallpaperContent");
        var packs = Named("ThemePacksContent");
        var summary = Named("BackgroundSummaryButton");
        var themes = Named("ThemePackSummaryButton");
        var bodies = Named("AppearanceDialogParts");
        Check(summary.Parent == Named("PersonalizationMainPanel") && summary.ElementsAfterSelf().First() == themes,
            "Two adjacent summaries in personalization");
        Check((string?)summary.Attribute("Click") == "BackgroundSummaryButton_Click" &&
            (string?)themes.Attribute("Click") == "ThemePackSummaryButton_Click", "Separate dialog commands");
        Check(detail.Parent == bodies && packs.Parent == bodies &&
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
        foreach (string id in new[] { "ThemePackPreviewIntroButton", "ThemePackPreviewLoadingButton", "ThemePackRemoveButton",
                     "ThemePackOpenWorkshopButton", "ThemeKeySoundComboBox" })
            Check(Named(id).Ancestors().Contains(packs), id + " stays inside theme packs");
        Check(Named("WallpaperAccentComboBox").Ancestors().Contains(Named("WallpaperAccentRow")), "Launcher accent selector");
        Check(!packs.Descendants().Any(e =>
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
            Check(code.Contains("SetName(CompactBackgroundSources, _text(\"backgroundSourceLabel\"))") &&
                code.Contains("() => EngineSource"), "Compact background sources have the same search targets");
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
