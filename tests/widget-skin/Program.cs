using System.Xml.Linq;
using LauncherVI;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    checks++;
}

foreach (var name in new[] { "native", "flat", "bevel", "glass", "unknown" })
{
    var policy = new WidgetSkinPolicy(name);
    bool active = name is "flat" or "bevel" or "glass";
    Check(policy.Active(false) == active, name + " active");
    Check(!policy.Active(true), name + " high contrast");
    Check(policy.BevelButton(true) == (name == "bevel"), name + " command template");
    Check(!policy.BevelButton(false), name + " inline badges and menu actions");
    Check(policy.Padding(cover: true) == default, name + " full-bleed artwork");

    foreach (double design in new[] { HomeCorners.Card, HomeCorners.Control, HomeCorners.Badge })
    {
        double expected = name is "flat" or "bevel" ? 0 : design;
        Check(policy.Radius(design) == expected, name + " default corners");
        Check(new WidgetSkinPolicy(name, 3).Radius(design) == (active ? 3 : design), name + " explicit radius");
        Check(new WidgetSkinPolicy(name, 0).Radius(design) == (active ? 0 : design), name + " square override");
        Check(new WidgetSkinPolicy(name, double.NaN).Radius(design) == expected, name + " invalid radius");
    }

    foreach (bool compact in new[] { false, true })
    {
        var stroke = policy.Stroke;
        var p = policy.Padding(cover: false, compact: compact);
        Check(p.Left >= 0 && p.Right >= 0 && p.Top >= 0 && p.Bottom >= 0, name + " nonnegative padding");
        Check(stroke.Left + p.Left == 15 && stroke.Right + p.Right == 15, name + " steady horizontal bounds");
        Check(stroke.Top + p.Top == (compact ? 2 : 12) && stroke.Bottom + p.Bottom == (compact ? 2 : 13),
            name + " steady vertical bounds");
    }
}
// Both command faces must leave pointer hit testing and the original button
// content in WinUI's hands, including right clicks that bubble to the card.
var xaml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "WidgetTemplates.xaml"));
XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
foreach (var key in new[] { "SkinBevelButtonTemplate", "SkinSurfaceButtonTemplate" })
{
    var template = xaml.Descendants(ui + "ControlTemplate").Single(t => (string?)t.Attribute(x + "Key") == key);
    var presenter = template.Descendants(ui + "ContentPresenter").Single();
    Check((string?)presenter.Attribute("Content") == "{TemplateBinding Content}", key + " preserve content");
    foreach (string state in new[] { "PointerOver", "Pressed", "Disabled" })
    {
        var visual = template.Descendants(ui + "VisualState").Single(s => (string?)s.Attribute(x + "Name") == state);
        Check(visual.HasElements, key + " missing " + state + " feedback");
    }
    Check(template.Descendants(ui + "Border").All(b => (string?)b.Attribute("IsHitTestVisible") == "False"),
        key + " avoid intercepting pointer or context menu");
}
Console.WriteLine($"PASS {checks} widget skin checks");
