using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LauncherVI;

internal readonly record struct SkinGridTrack(double Value, bool Stars = false, bool Auto = false);
internal readonly record struct SkinInsets(double Left, double Top, double Right, double Bottom);

/// <summary>Data only. None of the names in a skin are CLR types, bindings or executable markup.</summary>
internal sealed record SkinLayoutNode(string Kind, string Id)
{
    internal string? Text { get; init; }
    internal string? Command { get; init; }
    internal string? Template { get; init; }
    internal string? Anchor { get; init; }
    internal double X { get; init; }
    internal double Y { get; init; }
    internal double? Width { get; init; }
    internal double? Height { get; init; }
    internal double MinWidth { get; init; }
    internal double MaxWidth { get; init; } = double.PositiveInfinity;
    internal SkinInsets Margin { get; init; }
    internal int? Order { get; init; }
    internal int ZIndex { get; init; }
    internal int Row { get; init; }
    internal int Column { get; init; }
    internal int RowSpan { get; init; } = 1;
    internal int ColumnSpan { get; init; } = 1;
    internal bool Horizontal { get; init; }
    internal double Gap { get; init; }
    internal SkinGridTrack[] Rows { get; init; } = [];
    internal SkinGridTrack[] Columns { get; init; } = [];
    internal SkinLayoutNode[] Children { get; init; } = [];
    internal bool IsPositioned => Anchor is not null || X != 0 || Y != 0 || Width.HasValue || Height.HasValue ||
        Margin != default || ZIndex != 0;
    internal bool Matches(double width) => MinWidth <= width && width <= MaxWidth;
    internal IEnumerable<SkinLayoutNode> Walk()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var descendant in child.Walk()) yield return descendant;
    }
}

internal sealed record SkinLayoutStyle(string Target, string State, string Mode)
{
    internal string? Template { get; init; }
    internal string? Background { get; init; }
    internal string? Foreground { get; init; }
    internal string? BorderColor { get; init; }
    internal double? BorderThickness { get; init; }
    internal double? FontSize { get; init; }
    internal string? FontFamily { get; init; }
    internal string? FontAsset { get; init; }
    internal double? CornerRadius { get; init; }
    internal double? Opacity { get; init; }
}

internal sealed record SkinNavigationBar(string Dock, string? Background)
{
    internal bool Bottom => Dock == "bottom";
    internal bool Left => Dock == "left";
    // Base this decision on the window, never on the resulting narrower page.
    // That keeps resizing across the threshold from toggling the rail endlessly.
    internal bool FitsLeft(double width, double height, double scale) => Left &&
        width >= Math.Max(864, 152 + 660 * Math.Max(1, scale)) && height >= 408;
}

internal static class SkinLayoutXml
{
    internal const int MaxBytes = 256 * 1024;
    private static readonly string[] Coordinates = ["anchor", "x", "y", "width", "height", "zIndex", "order",
        "row", "column", "rowSpan", "columnSpan", "margin", "minWidth", "maxWidth"];
    private static readonly string[] StyleKeys = ["background", "foreground", "borderColor", "borderThickness",
        "fontSize", "cornerRadius", "opacity", "fontFamily", "fontAsset", "template"];
    private static readonly HashSet<string> KnownSlots = new(StringComparer.Ordinal)
    {
        "navigation.home", "navigation.database", "navigation.workshop", "navigation.settings",
        "home.launch", "home.repository", "home.title", "home.profile", "home.continue", "home.menu", "home.widgets",
        "database.navigation", "database.title", "database.heading", "database.search", "database.refresh", "database.content",
        "workshop.navigation", "workshop.title", "workshop.search", "workshop.refresh", "workshop.library",
        "workshop.filters", "workshop.actions",
        "settings.search", "settings.heading", "settings.general", "settings.account", "settings.personalization",
        "settings.widgets", "settings.gamedirectory", "settings.savessection", "settings.repositorysection",
        "settings.launchparams", "settings.precompile", "settings.connection", "settings.notifications",
        "settings.updates", "settings.aiintegration", "settings.about", "settings.language", "settings.scale",
        "settings.mode", "settings.windowStyle", "settings.motion", "settings.background", "settings.sounds"
    };

    internal static T? ResolveLayout<T>(IReadOnlyDictionary<string, T> layouts, string page) where T : class
    {
        // Specific pages override their parent, including nested subpages.
        while (true)
        {
            if (layouts.TryGetValue(page, out var value)) return value;
            int dot = page.LastIndexOf('.');
            if (dot < 1) return null;
            page = page[..dot];
        }
    }

    internal static SkinLayoutNode[] ParseLayout(string xml, string page) => ParseLayout(xml, page, out _);

    internal static SkinLayoutNode[] ParseLayout(string xml, string page, out SkinNavigationBar? bar)
    {
        var root = Root(xml, "Layout");
        string area = page.Split('.')[0];
        bar = null;
        if (area == "navigation")
        {
            CheckAttributes(root, ["page", "dock", "background"]);
            var dock = Choice(root, "dock", "top", "bottom", "left") ?? "top";
            string? background = Color(root, "background");
            if (background is not null && (dock == "top" || background.Length != 7))
                throw Invalid("Only a bottom or left navigation bar may supply a solid background");
            bar = new(dock, background);
        }
        else CheckAttributes(root, ["page"]);
        if (area is not ("home" or "database" or "settings" or "workshop" or "navigation") ||
            (Attribute(root, "page") is string declared && !page.Equals(declared, StringComparison.Ordinal)))
            throw Invalid("Mismatched page");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        // A native element can occur in multiple layouts, but never twice at the same viewport width.
        var slotRanges = new Dictionary<string, List<(double From, double To)>>(StringComparer.Ordinal);
        int count = 0;
        SkinLayoutNode Read(XElement item, int depth, double from = 0, double to = double.PositiveInfinity)
        {
            if (depth > 8 || ++count > 128) throw Invalid("Layout complexity limit exceeded");
            string kind = item.Name.LocalName;
            if (area == "navigation")
            {
                // The native title bar retains its drag and system hit regions at all window sizes.
                if (kind != "Slot") throw Invalid("Navigation supports ordered slots only");
                CheckAttributes(item, ["id", "order", "minWidth", "maxWidth"]);
            }
            else
            {
                string[] extra = kind switch
                {
                    "Grid" => ["rows", "columns", "gap"],
                    "Stack" => ["orientation", "gap"],
                    "Slot" => ["template"],
                    "Button" => ["text", "command", "template"],
                    "Text" => ["text"],
                    _ => throw Invalid("Unknown layout element")
                };
                CheckAttributes(item, ["id", .. Coordinates, .. extra]);
            }

            bool container = kind is "Grid" or "Stack";
            if (!container && item.HasElements) throw Invalid("Leaf elements cannot have children");
            if (container && !item.HasElements) throw Invalid("Empty layout group");
            string id = container && Attribute(item, "id") is null ? "" : Identifier(item, "id");
            double minWidth = Number(item, "minWidth", 0, 16384) ?? 0;
            double maxWidth = Number(item, "maxWidth", 0, 16384) ?? double.PositiveInfinity;
            if (minWidth > maxWidth) throw Invalid("The width interval is empty");
            from = Math.Max(from, minWidth);
            to = Math.Min(to, maxWidth);
            if (kind == "Slot")
            {
                if (!KnownSlots.Contains(id) || !id.StartsWith(area + ".", StringComparison.Ordinal))
                    throw Invalid("Unknown or protected slot");
                if (!slotRanges.TryGetValue(id, out var ranges)) slotRanges[id] = ranges = [];
                if (ranges.Any(range => range.From <= to && from <= range.To))
                    throw Invalid("Overlapping widths for a native slot");
                ranges.Add((from, to));
            }
            else if (id.Contains('.')) throw Invalid("Custom element IDs may not use native slot prefixes");
            else if (id.Length > 0 && !ids.Add(id)) throw Invalid("Duplicate element identifier");
            if (item.Parent?.Name.LocalName != "Grid" && (item.Attribute("row") != null || item.Attribute("column") != null ||
                item.Attribute("rowSpan") != null || item.Attribute("columnSpan") != null))
                throw Invalid("Only grid children have cell coordinates");

            var rows = Tracks(item, "rows");
            var columns = Tracks(item, "columns");
            var children = item.Elements().Select(child => Read(child, depth + 1, from, to)).ToArray();
            foreach (var child in children)
            {
                if (child.Row + child.RowSpan > Math.Max(1, rows.Length) || child.Column + child.ColumnSpan > Math.Max(1, columns.Length))
                    throw Invalid("Grid cell is out of range");
            }

            var result = new SkinLayoutNode(kind, id)
            {
                Text = kind is "Button" or "Text" ? Label(item) : null,
                Command = kind == "Button" ? Choice(item, "command", "home", "database", "workshop", "settings")
                    ?? throw Invalid("Missing button command") : null,
                Template = Choice(item, "template", "native", "solid", "outline", "quiet", "bevel"),
                Anchor = Choice(item, "anchor", "topLeft", "topCenter", "topRight", "centerLeft", "center", "centerRight",
                    "bottomLeft", "bottomCenter", "bottomRight", "stretch"),
                X = Number(item, "x", -4096, 4096) ?? 0,
                Y = Number(item, "y", -4096, 4096) ?? 0,
                Width = Number(item, "width", 1, 8192),
                Height = Number(item, "height", 1, 8192),
                MinWidth = minWidth,
                MaxWidth = maxWidth,
                Order = Integer(item, "order", 0, 127),
                ZIndex = Integer(item, "zIndex", 0, 127) ?? 0,
                Row = Integer(item, "row", 0, 15) ?? 0,
                Column = Integer(item, "column", 0, 15) ?? 0,
                RowSpan = Integer(item, "rowSpan", 1, 16) ?? 1,
                ColumnSpan = Integer(item, "columnSpan", 1, 16) ?? 1,
                Margin = Insets(item), Horizontal = Choice(item, "orientation", "horizontal", "vertical") == "horizontal",
                Gap = Number(item, "gap", 0, 256) ?? 0,
                Rows = rows, Columns = columns, Children = children
            };
            return result;
        }
        var nodes = root.Elements().Select(node => Read(node, 1)).ToArray();
        if (nodes.Length == 0) throw Invalid("Empty layout");
        return nodes;
    }

    internal static IEnumerable<SkinLayoutStyle> MatchingStyles(IEnumerable<SkinLayoutStyle> rules,
        string target, bool dark, string state = "normal") =>
        rules.Where(rule => rule.Target == target && rule.State == state &&
            (rule.Mode == "any" || rule.Mode == (dark ? "dark" : "light")))
            .OrderBy(rule => rule.Mode == "any" ? 0 : 1);

    // The miniature in Settings and the active shell should make the same decision.
    // A translucent hover or an explicitly transparent selection still needs a marker.
    internal static bool HasSelectionSurface(IEnumerable<SkinLayoutStyle> rules, string target, bool dark, bool glass = false)
    {
        var fill = MatchingStyles(rules, target, dark, "selected")
            .LastOrDefault(rule => rule.Background is not null)?.Background;
        return fill is { Length: 7 } || (fill is { Length: 9 } &&
            byte.TryParse(fill.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var alpha) && alpha >= (glass ? 80 : 192));
    }

    internal static SkinLayoutStyle[] ParseStyles(string xml)
    {
        XElement root = Root(xml, "Styles");
        CheckAttributes(root, []);
        var rules = new List<SkinLayoutStyle>();
        var keys = new HashSet<(string, string, string)>();
        foreach (var item in root.Elements())
        {
            if (rules.Count >= 256 || item.Name.LocalName != "Style" || item.HasElements)
                throw Invalid("Invalid style list");
            CheckAttributes(item, ["target", "state", "mode", .. StyleKeys]);
            if (!StyleKeys.Any(key => item.Attribute(key) is not null)) throw Invalid("Empty style");
            var style = new SkinLayoutStyle(Identifier(item, "target"),
                Choice(item, "state", "normal", "selected", "focused", "hover", "pressed", "disabled") ?? "normal",
                Choice(item, "mode", "any", "light", "dark") ?? "any")
            {
                Template = Choice(item, "template", "native", "solid", "outline", "quiet", "bevel"),
                Background = Color(item, "background"), Foreground = Color(item, "foreground"),
                BorderColor = Color(item, "borderColor"), BorderThickness = Number(item, "borderThickness", 0, 12),
                FontSize = Number(item, "fontSize", 12, 96), CornerRadius = Number(item, "cornerRadius", 0, 48),
                Opacity = Number(item, "opacity", 0.35, 1), FontFamily = Attribute(item, "fontFamily"),
                FontAsset = Attribute(item, "fontAsset")
            };
            // Title bar selectors can style an existing surface but cannot move native commands.
            bool tool = style.Target is "titlebar.assistant" or "titlebar.console";
            bool caption = style.Target == "titlebar.caption";
            bool surface = style.Target == "titlebar.surface";
            bool tab = style.Target.StartsWith("navigation.", StringComparison.Ordinal);
            if (!tool && !caption && !surface && style.Target.Contains('.') && !KnownSlots.Contains(style.Target))
                throw Invalid("Unknown style target");
            if (style.State == "selected" && !tab) throw Invalid("Selected state requires a navigation tab");
            if (style.Template is not null && (!(tab || tool) || style.State != "normal"))
                throw Invalid("A title button template must be declared in its normal state");
            if (tool && (style.FontSize.HasValue || style.FontAsset is not null || style.FontFamily is not null ||
                style.Opacity.HasValue || style.BorderThickness is > 2))
                throw Invalid("Title bar icons retain their size and opacity");
            if (surface)
            {
                CheckAttributes(item, ["target", "state", "mode", "background", "borderColor", "borderThickness"]);
                if (style.State != "normal" || style.BorderThickness is > 2)
                    throw Invalid("Title surface accepts a single background and a thin bottom edge");
            }
            if (caption)
            {
                CheckAttributes(item, ["target", "state", "mode", "background", "foreground"]);
                if (style.State == "focused" || style.Background is { Length: not 7 } || style.Foreground is { Length: not 7 })
                    throw Invalid("Native caption buttons only support opaque state colors");
            }
            if (!keys.Add((style.Target, style.State, style.Mode))) throw Invalid("Duplicate style");
            if (style.FontAsset is string file)
            {
                if (!file.StartsWith("fonts/", StringComparison.Ordinal) ||
                    !file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ||
                    file.Length > 240 || file.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') ||
                        part.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))) ||
                    string.IsNullOrWhiteSpace(style.FontFamily) || style.FontFamily.Length > 80 ||
                    style.FontFamily.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')))
                    throw Invalid("Invalid embedded font");
            }
            else if (style.FontFamily is not (null or "Segoe UI" or "Segoe UI Variable" or "Microsoft YaHei UI" or "Consolas"))
                throw Invalid("Untrusted font name");
            rules.Add(style);
        }
        if (rules.Count == 0) throw Invalid("Empty stylesheet");
        return rules.ToArray();
    }

    private static XElement Root(string xml, string name)
    {
        if (xml is null || Encoding.UTF8.GetByteCount(xml) > MaxBytes) throw Invalid("XML size limit exceeded");
        try
        {
            using var source = new StringReader(xml);
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = MaxBytes,
                MaxCharactersFromEntities = 1024, IgnoreComments = true, IgnoreWhitespace = true
            });
            var doc = XDocument.Load(reader);
            if (doc.Root is not { } root || root.Name != name || doc.Declaration is { Version: not "1.0" } ||
                doc.Declaration?.Encoding is { } encoding && !encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase) ||
                doc.DescendantNodes().Any(node => node is not XElement))
                throw Invalid("Invalid XML document");
            return root;
        }
        catch (XmlException error) { throw new InvalidDataException("Invalid skin XML.", error); }
    }

    private static void CheckAttributes(XElement element, string[] allowed)
    {
        if (element.Name.NamespaceName.Length != 0 || element.Attributes().Any(attribute =>
            attribute.Name.NamespaceName.Length != 0 || attribute.IsNamespaceDeclaration ||
            !allowed.Contains(attribute.Name.LocalName, StringComparer.Ordinal)))
            throw Invalid("Unsupported XML namespace or attribute");
    }

    private static string? Attribute(XElement element, string key) => element.Attribute(key)?.Value;
    private static string Identifier(XElement element, string name)
    {
        string? value = Attribute(element, name);
        if (value is not { Length: >= 1 and <= 64 } || !char.IsAsciiLetter(value[0]) ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) throw Invalid("Invalid ID");
        return value;
    }

    private static string Label(XElement element)
    {
        string? value = Attribute(element, "text");
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 ||
            value.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            throw Invalid("Invalid label");
        return value;
    }

    private static string? Choice(XElement element, string key, params string[] allowed)
    {
        string? value = Attribute(element, key);
        if (value != null && !allowed.Contains(value, StringComparer.Ordinal)) throw Invalid("Unknown choice");
        return value;
    }

    private static string? Color(XElement element, string key)
    {
        string? value = Attribute(element, key);
        if (value != null && (value.Length is not (7 or 9) || value[0] != '#' || !value.AsSpan(1).ContainsOnlyHex()))
            throw Invalid("Invalid ARGB or RGB color");
        return value;
    }

    private static bool ContainsOnlyHex(this ReadOnlySpan<char> value)
    {
        foreach (char c in value) if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    private static double Scalar(string raw, double min, double max)
    {
        if (raw.Length > 24 || !double.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value < min || value > max)
            throw Invalid("Invalid measurement");
        return value;
    }
    private static double? Number(XElement element, string key, double min, double max) =>
        Attribute(element, key) is { } text ? Scalar(text, min, max) : null;

    private static int? Integer(XElement element, string key, int min, int max)
    {
        if (Attribute(element, key) is not { } text) return null;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw Invalid("Invalid integer");
        return value;
    }

    private static SkinInsets Insets(XElement item)
    {
        if (Attribute(item, "margin") is not { } text) return default;
        var values = text.Split(',', StringSplitOptions.TrimEntries).Select(v => Scalar(v, 0, 512)).ToArray();
        return values.Length switch
        {
            1 => new(values[0], values[0], values[0], values[0]),
            2 => new(values[0], values[1], values[0], values[1]),
            4 => new(values[0], values[1], values[2], values[3]),
            _ => throw Invalid("Invalid margin")
        };
    }

    private static SkinGridTrack[] Tracks(XElement item, string key)
    {
        if (Attribute(item, key) is not { } text) return [];
        var tracks = text.Split(',', StringSplitOptions.TrimEntries);
        if (tracks.Length > 16) throw Invalid("Too many grid tracks");
        return tracks.Select(raw => raw switch
        {
            "auto" or "Auto" => new SkinGridTrack(0, Auto: true),
            "*" => new SkinGridTrack(1, Stars: true),
            _ when raw.EndsWith('*') => new SkinGridTrack(Scalar(raw[..^1], 0.01, 100), Stars: true),
            _ => new SkinGridTrack(Scalar(raw, 1, 8192))
        }).ToArray();
    }

    private static InvalidDataException Invalid(string message) => new("Skin XML: " + message + ".");
}
