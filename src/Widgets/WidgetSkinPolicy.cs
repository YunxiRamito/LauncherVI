namespace LauncherVI;

// Geometry shared by the native card and declarative plugin cards. A profile
// never changes the space reserved by an ordinary card or its command targets.
internal readonly record struct WidgetSkinPolicy
{
    internal string Style { get; }
    private readonly double? _radius;

    internal WidgetSkinPolicy(string? style, double? radius = null)
    {
        Style = style is "bevel" or "flat" or "glass" ? style : "native";
        _radius = Style != "native" && radius is >= 0 && double.IsFinite(radius.Value) ? radius : null;
    }

    internal bool Active(bool highContrast) => !highContrast && Style is "bevel" or "flat" or "glass";
    internal bool BevelButton(bool framed) => framed && Style == "bevel";

    internal double Radius(double design) =>
        _radius ?? (Style is "bevel" or "flat" ? 0 : design);

    internal (double Left, double Top, double Right, double Bottom) Stroke => Style switch
    {
        "bevel" => (2, 2, 2, 2),
        "flat" => (4, 1, 1, 1),
        _ => (1, 1, 1, 1)
    };

    internal (double Left, double Top, double Right, double Bottom) Padding(bool cover, bool compact = false)
    {
        if (cover) return default;
        var (left, top, right, bottom) = Stroke;
        return (15 - left, (compact ? 2 : 12) - top, 15 - right, (compact ? 2 : 13) - bottom);
    }
}
