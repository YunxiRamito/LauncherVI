using LauncherVI;
using System.Globalization;

int passed = 0;
void Assert(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    passed++;
}

void Reject(Action operation, string label)
{
    try { operation(); }
    catch (InvalidDataException) { passed++; return; }
    throw new InvalidOperationException("Unexpectedly accepted " + label);
}

CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
const string valid = """
    <?xml version="1.0" encoding="UTF-8"?>
    <Layout page="home">
      <!-- Author notes are allowed. -->
      <Grid columns="Auto,2*,*" rows="32,*" gap="8" width="620" height="190" anchor="bottomRight" x="-12.5" y="-32">
        <Slot id="home.title" columnSpan="3" template="native" />
        <Slot id="home.launch" row="1" column="1" columnSpan="2" margin="8,4" template="solid" />
        <Stack row="1" id="quick" gap="4" orientation="vertical" minWidth="700" maxWidth="1400">
          <Text id="subtitle" text="选择 &amp; 游玩" />
          <Button id="openSettings" command="settings" text="设置" />
        </Stack>
      </Grid>
    </Layout>
    """;
var grid = SkinLayoutXml.ParseLayout(valid, "home").Single();
Assert(grid.Kind == "Grid" && grid.X == -12.5 && grid.Y == -32 && grid.Anchor == "bottomRight", "invariant offsets");
Assert(grid.Columns[0].Auto && grid.Columns[1].Stars && grid.Columns[1].Value == 2 && grid.Rows[0].Value == 32, "track units");
var launch = grid.Children[1];
Assert(launch.Id == "home.launch" && launch.Template == "solid" && launch.ColumnSpan == 2 && launch.Row == 1, "native slot");
Assert(launch.Margin == new SkinInsets(8, 4, 8, 4), "margin");
var stack = grid.Children[2];
Assert(!stack.Horizontal && stack.Matches(700) && stack.Matches(1400) && !stack.Matches(699) && !stack.Matches(1401), "width bounds");
Assert(stack.Children[0].Text == "选择 & 游玩" && stack.Children[1].Command == "settings", "decoded labels and commands");
Assert(grid.Walk().Count() == 6, "traversal");
var styles = SkinLayoutXml.ParseStyles("""
    <Styles>
      <Style target="home.launch" cornerRadius="12" background="#FFFFFF" foreground="#AA112233"/>
      <Style target="home.launch" state="hover" opacity="0.8" mode="dark" borderThickness="2" />
      <Style target="subtitle" fontFamily="Microsoft YaHei UI" fontSize="12"/>
      <Style target="openSettings" fontFamily="海岸" fontAsset="fonts/Body.otf"/>
    </Styles>
    """);
Assert(styles[0].Mode == "any" && styles[0].State == "normal" && styles[0].CornerRadius == 12, "defaults");
Assert(styles[1].Opacity == .8 && styles[1].State == "hover" && styles[1].Mode == "dark", "dark hover");
Assert(styles[2].FontFamily == "Microsoft YaHei UI" && styles[3].FontAsset == "fonts/Body.otf", "font");
var states = SkinLayoutXml.ParseStyles("""
    <Styles>
      <Style target="navigation.database" state="selected" mode="dark" foreground="#FEA654"/>
      <Style target="home.launch" state="focused" borderColor="#FFCB00"/>
    </Styles>
    """);
Assert(states[0].State == "selected" && states[1].State == "focused", "selected and keyboard focus states");
var navFills = SkinLayoutXml.ParseStyles("""
    <Styles>
      <Style target="navigation.home" state="selected" background="#FFF9F6"/>
      <Style target="navigation.home" state="selected" mode="dark" background="#00111111"/>
      <Style target="navigation.settings" state="selected" background="#DA3A536E"/>
      <Style target="navigation.workshop" state="selected" background="#8BFFFFFF"/>
      <Style target="navigation.database" state="hover" background="#FF112233"/>
    </Styles>
    """);
Assert(SkinLayoutXml.HasSelectionSurface(navFills, "navigation.home", false), "opaque tab needs no second marker");
Assert(!SkinLayoutXml.HasSelectionSurface(navFills, "navigation.home", true), "transparent dark override restores marker");
Assert(SkinLayoutXml.HasSelectionSurface(navFills, "navigation.settings", true), "strong glass selection has its own face");
Assert(!SkinLayoutXml.HasSelectionSurface(navFills, "navigation.database", false), "hover alone is not selection");
Assert(!SkinLayoutXml.HasSelectionSurface(navFills, "navigation.workshop", true), "faint ordinary fill keeps the active marker");
Assert(SkinLayoutXml.HasSelectionSurface(navFills, "navigation.workshop", true, glass: true), "translucent glass pill replaces marker");
Assert(!SkinLayoutXml.HasSelectionSurface(navFills, "navigation.home", true, glass: true), "fully clear glass still needs a marker");
var surfaceStyles = SkinLayoutXml.ParseStyles("""
    <Styles>
      <Style target="titlebar.surface" mode="dark" borderColor="#999999" borderThickness="1"/>
      <Style target="titlebar.surface" background="#AA111111"/>
      <Style target="titlebar.surface" mode="light" background="#EEEEEE"/>
    </Styles>
    """);
var darkSurface = SkinLayoutXml.MatchingStyles(surfaceStyles, "titlebar.surface", true).ToArray();
Assert(darkSurface.Length == 2 && darkSurface[0].Background == "#AA111111" && darkSurface[1].BorderThickness == 1, "surface cascade");
var chrome = SkinLayoutXml.ParseStyles("""
    <Styles>
      <Style target="navigation.home" template="bevel" fontFamily="Consolas" borderThickness="1"/>
      <Style target="titlebar.assistant" template="outline"/>
      <Style target="titlebar.console" state="focused" borderColor="#FFCC00" borderThickness="2"/>
      <Style target="titlebar.caption" mode="light" state="hover" foreground="#FFFFFF" background="#292929"/>
    </Styles>
    """);
Assert(chrome[0].Template == "bevel" && chrome[1].Template == "outline", "title buttons accept templates");
Assert(chrome[2].BorderThickness == 2 && chrome[3].Mode == "light", "native chrome style states");
foreach (string item in new[] {
    """target="titlebar.console" state="selected" background="#112233" """,
    """target="titlebar.assistant" state="hover" template="solid" """,
    """target="titlebar.assistant" opacity="0.35" """,
    """target="titlebar.console" borderThickness="3" """,
    """target="titlebar.assistant" fontFamily="Consolas" """,
    """target="titlebar.caption" foreground="#FF112233" """,
    """target="titlebar.caption" state="focused" foreground="#112233" """,
    """target="titlebar.caption" cornerRadius="0" """,
    """target="titlebar.caption" template="bevel" """,
    """target="titlebar.close" foreground="#ABCDEF" """,
    """target="titlebar.surface" state="hover" background="#000000" """,
    """target="titlebar.surface" foreground="#000000" """,
    """target="titlebar.surface" borderThickness="3" """,
    """target="home.title" template="bevel" """,
    """target="navigation.home" state="pressed" template="solid" """
}) Reject(() => SkinLayoutXml.ParseStyles($"<Styles><Style {item}/></Styles>"), "invalid title style " + item);
Reject(() => SkinLayoutXml.ParseLayout("""<Layout><Slot id="titlebar.console"/></Layout>""", "navigation"), "non-movable tool");
var branches = SkinLayoutXml.ParseLayout("""
    <Layout>
      <Slot id="home.launch" maxWidth="719" template="solid" />
      <Stack minWidth="720"><Slot id="home.launch" template="bevel" /></Stack>
    </Layout>
    """, "home");
Assert(branches.Single(b => b.Matches(719)).Template == "solid", "narrow launch");
Assert(branches.Single(b => b.Matches(720)).Children.Single().Template == "bevel", "wide launch");
var tabVariants = SkinLayoutXml.ParseLayout("""
    <Layout>
      <Slot id="navigation.settings" order="1" maxWidth="719" />
      <Slot id="navigation.settings" order="3" minWidth="720" />
    </Layout>
    """, "navigation");
Assert(tabVariants.Single(b => b.Matches(1100)).Order == 3, "mutually exclusive navigation order");
var layouts = new Dictionary<string, string> { ["database"] = "base.xml", ["database.gpu"] = "gpu.xml" };
Assert(SkinLayoutXml.ResolveLayout(layouts, "database") == "base.xml", "parent");
Assert(SkinLayoutXml.ResolveLayout(layouts, "database.gpu.4080") == "gpu.xml", "nested");
Assert(SkinLayoutXml.ResolveLayout(layouts, "database.home") == "base.xml", "fallback");
Assert(SkinLayoutXml.ResolveLayout(layouts, "settings") is null, "no layout");
foreach (var key in new[] { "home", "workshop", "settings", "database", "settings.personalization" })
    Assert(SkinLayoutXml.ParseLayout("<Layout><Text id=\"example\" text=\"Caption\"/></Layout>", key).Length == 1, key);
var nav = SkinLayoutXml.ParseLayout("""<Layout page="navigation"><Slot id="navigation.home" order="1"/><Slot id="navigation.database" order="0"/></Layout>""", "navigation");
Assert(nav[1].Order == 0 && nav[0].Order == 1, "nav order");
var subNav = SkinLayoutXml.ParseLayout("""<Layout page="navigation.settings"><Slot id="navigation.settings" order="0"/></Layout>""", "navigation.settings");
var docked = SkinLayoutXml.ParseLayout("""
    <Layout page="navigation.home" dock="bottom" background="#080808">
      <Slot id="navigation.settings" order="1"/>
    </Layout>
    """, "navigation.home", out var dock);
Assert(docked.Length == 1 && dock is { Bottom: true, Background: "#080808" }, "native bottom dock");
SkinLayoutXml.ParseLayout("""<Layout><Slot id="navigation.home"/></Layout>""", "navigation", out var nativeBar);
Assert(nativeBar is { Bottom: false, Background: null }, "default stays in title bar");
SkinLayoutXml.ParseLayout("""<Layout dock="left" background="#161726"><Slot id="navigation.home"/></Layout>""", "navigation", out var rail);
Assert(rail is { Left: true, Bottom: false, Background: "#161726" }, "left rail with an opaque fill");
Assert(rail!.FitsLeft(1009, 569, 1) && !rail.FitsLeft(625, 352, 1) &&
       !rail.FitsLeft(1009, 350, 1) && !rail.FitsLeft(1009, 569, 1.5) && rail.FitsLeft(1270, 630, 1.5),
       "responsive rail leaves room for controls and local scaling");
Assert(!dock!.FitsLeft(1400, 920, 1), "bottom dock never becomes a rail");
foreach (string attr in new[] { "dock=\"right\"", "background=\"#ffffff\"", "dock=\"left\" background=\"#44000000\"", "dock=\"bottom\" background=\"#33000000\"" })
    Reject(() => SkinLayoutXml.ParseLayout($"<Layout {attr}><Slot id=\"navigation.home\"/></Layout>", "navigation"), "unsafe dock " + attr);
Reject(() => SkinLayoutXml.ParseLayout("""<Layout dock="bottom"><Slot id="home.title"/></Layout>""", "home"), "dock outside navigation");
var parsed = new Dictionary<string, SkinLayoutNode[]> { ["navigation"] = nav, ["navigation.settings"] = subNav };
Assert(SkinLayoutXml.ResolveLayout(parsed, "navigation.settings.personalization") == subNav, "typed navigation subpage");
Assert(SkinLayoutXml.ResolveLayout(parsed, "navigation.workshop") == nav, "typed navigation fallback");
Reject(() => SkinLayoutXml.ParseLayout("""<Layout><Stack><Slot id="home.title" row="0"/></Stack></Layout>""", "home"), "stack cells");
Reject(() => SkinLayoutXml.ParseLayout("""<?xml version="1.0" encoding="utf-16"?><Layout><Slot id="home.title"/></Layout>""", "home"), "wrong encoding");
foreach (var id in new[] { "settings.savessection", "settings.windowStyle", "settings.sounds", "workshop.actions", "database.content" })
{
    string page = id.Split('.')[0];
    var declaration = SkinLayoutXml.ParseLayout($"<Layout><Slot id=\"{id}\" /></Layout>", page);
    Assert(declaration.Single().Id == id, $"known slot {id}");
}
Reject(() => SkinLayoutXml.ParseLayout("""<Layout><Slot id="navigation.home" x="10"/></Layout>""", "navigation"), "unbounded nav");
Reject(() => SkinLayoutXml.ParseLayout(valid, "settings"), "page mismatch");
foreach (string bad in new[]
{
    "<Layout/>", "<Layout xmlns=\"urn:bad\"/>", "<Window/>", "<Layout>hello</Layout>",
    "<Layout><?include x?><Slot id=\"home.launch\"/></Layout>",
    "<Layout xmlns:x=\"urn:x\"><Slot id=\"home.launch\"/></Layout>",
    "<!DOCTYPE Layout [<!ENTITY a 'test'>]><Layout><Text id=\"a\" text=\"&a;\"/></Layout>",
    "<Layout><Text id=\"x\" text=\"a\"><![CDATA[xx]]></Text></Layout>",
    "<Layout><Slot id=\"home.launch\"/><Slot id=\"home.launch\"/></Layout>",
    """<Layout><Slot id="home.launch" maxWidth="720"/><Slot id="home.launch" minWidth="720"/></Layout>""",
    """<Layout><Stack minWidth="400"><Slot id="home.launch" maxWidth="940"/></Stack><Slot id="home.launch" minWidth="900"/></Layout>""",
    """<Layout><Text id="name" text="a" maxWidth="600"/><Text id="name" text="b" minWidth="601"/></Layout>""",
    "<Layout><Slot id=\"home.launch\" Click=\"Execute\"/></Layout>",
    "<Layout><Slot id=\"home.announcement\"/></Layout>",
    "<Layout><Slot id=\"database.refresh\"/></Layout>",
    "<Layout><Slot id=\"home.launch\" template=\"ms-appx:///app.xaml\"/></Layout>",
    "<Layout><Slot id=\"home.launch\" width=\"Infinity\"/></Layout>",
    "<Layout><Slot id=\"home.launch\" anchor=\"anywhere\"/></Layout>",
    "<Layout><Slot id=\"home.launch\" margin=\"1,2,3\"/></Layout>",
    "<Layout><Slot id=\"home.launch\" minWidth=\"100\" maxWidth=\"80\"/></Layout>",
    "<Layout><Button id=\"app\" command=\"shutdown\" text=\"Exit\"/></Layout>",
    "<Layout><Button id=\"home.launch\" command=\"home\" text=\"Home\"/></Layout>",
    "<Layout><Button id=\"app\" command=\"home\" text=\"\"/></Layout>",
    "<Layout><Grid><Slot id=\"home.launch\" row=\"1\"/></Grid></Layout>",
    "<Layout><Grid columns=\"0*,*\"><Slot id=\"home.launch\"/></Grid></Layout>",
    "<Layout><Frame source=\"https://example.invalid\"/></Layout>",
    "<Layout>" + string.Concat(Enumerable.Range(0,129).Select(i => $"<Text id=\"a{i}\" text=\"b\"/>")) + "</Layout>",
    "<Layout>" + string.Concat(Enumerable.Repeat("<Grid>", 8)) + "<Slot id=\"home.launch\"/>" + string.Concat(Enumerable.Repeat("</Grid>", 8)) + "</Layout>",
    "<Layout><!--" + new string('字', 100000) + "--><Slot id=\"home.launch\"/></Layout>"
}) Reject(() => SkinLayoutXml.ParseLayout(bad, "home"), bad[..Math.Min(80, bad.Length)]);
foreach (string bad in new[]
{
    "<Styles/>", "<Styles><Style target=\"test\"/></Styles>",
    "<Styles><Style target=\"test\" foreground=\"red\"/></Styles>",
    "<Styles><Style target=\"test\" background=\"#ZZZZZZ\"/></Styles>",
    "<Styles><Style target=\"test\" background=\"#FFFFFF\" mode=\"disabled\"/></Styles>",
    """<Styles><Style target="test" foreground="#000000" state="focus"/></Styles>""",
    """<Styles><Style target="home.launch" foreground="#000000" state="selected"/></Styles>""",
    "<Styles><Style target=\"test\" opacity=\"0\"/></Styles>",
    "<Styles><Style target=\"test\" cornerRadius=\"49\"/></Styles>",
    "<Styles><Style target=\"test\" fontSize=\"NaN\"/></Styles>",
    "<Styles><Style target=\"test\" fontFamily=\"https://example.invalid/a.ttf#x\"/></Styles>",
    "<Styles><Style target=\"test\" fontFamily=\"a\" fontAsset=\"fonts/../a.ttf\"/></Styles>",
    "<Styles><Style target=\"test\" fontFamily=\"a\" fontAsset=\"fonts/a.ttf#b\"/></Styles>",
    "<Styles><Style target=\"test\" fontFamily=\"a\" fontAsset=\"fonts/a.exe\"/></Styles>",
    "<Styles><Style target=\"test\" fontSize=\"12\"/><Style target=\"test\" fontSize=\"16\"/></Styles>",
    "<Styles><Style target=\"system.close\" opacity=\"0.5\"/></Styles>"
}) Reject(() => SkinLayoutXml.ParseStyles(bad), bad);
var source = new SkinLayoutNode("Slot", "home.launch") { Anchor = "bottomRight", Width = 240, Height = 60, X = -24, Y = -12 };
foreach (var (width, height) in new[] { (960, 540), (1440, 810), (1920,1080) })
{
    var rect = SkinLayoutBounds.Fit(source, width, height, 100, 40);
    Assert(rect == new SkinLayoutBounds(width - 264, height - 72, 240, 60), "responsive bottom right");
}
Assert(SkinLayoutBounds.Fit(source with { X = 100 }, 180, 36, 0, 0) == new SkinLayoutBounds(0, 0, 180, 36), "clamp");
Assert(SkinLayoutBounds.Fit(source with { Width = 1, Height = 1 }, 960, 540, 0, 0).Width >= 192, "launch minimum");
Assert(SkinLayoutBounds.Fit(source, 1440, 810, 0, 0).X == 1176, "restore from original anchor");
var limited = SkinLayoutBounds.Fit(source with { Margin = new(512, 512, 512, 512) }, 350, 200, 0, 0);
Assert(limited.Width == 192 && limited.Height == 44 && limited.X + limited.Width <= 350 &&
    limited.Y + limited.Height <= 200, "excessive margins cannot hide the launch group");
var initial = SkinLayoutBounds.Fit(source with { Width = null, Height = null }, double.PositiveInfinity,
    double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
Assert(new[] { initial.X, initial.Y, initial.Width, initial.Height }.All(double.IsFinite), "unbounded measure");
Assert(SkinLayoutBounds.Fit(source, 0, 0, 0, 0) == default, "collapsed host");
var center = new SkinLayoutNode("Button", "info") { Anchor = "center", Margin = new(20, 0, 0, 0), X = 6 };
Assert(SkinLayoutBounds.Fit(center, 960, 540, 140, 44) == new SkinLayoutBounds(426, 248, 140, 44), "inset center");
Assert(SkinLayoutBounds.Fit(center with { Anchor = "stretch" }, 960, 540, 140, 44).Width == 940, "stretch");
Assert(string.Concat(SkinLayoutBounds.Order("abcd", c => c == 'd' ? 1 : null)) == "adbc", "partial reorder");
Assert(string.Concat(SkinLayoutBounds.Order("abcd", c => c == 'a' ? 3 : c == 'c' ? 0 : null)) == "cbda", "mixed reorder");
Assert(string.Concat(SkinLayoutBounds.Order("abcd", c => c is 'b' or 'd' ? 1 : null)) == "abdc", "stable ties");
Assert(SkinLayoutBounds.FitLaunch(800, 600, 780, 597, 1, 1) == new SkinLayoutBounds(608, 556, 192, 44), "nested launch fits outside a tiny grid");
Assert(SkinLayoutBounds.FitLaunch(160, 40, -1, -2, 400, 90) == new SkinLayoutBounds(0, 0, 160, 40), "nested launch fits a short page");
Assert(SkinLayoutBounds.FitLaunch(700, 460, double.NaN, double.PositiveInfinity, 200, 60) == new SkinLayoutBounds(0, 0, 200, 60), "nested launch survives an unarranged cell");
if (OperatingSystem.IsWindows() && args.Contains("--window-icon")) WindowIconChecks.Run(Assert);
Console.WriteLine($"Skin layout checks passed: {passed}");
