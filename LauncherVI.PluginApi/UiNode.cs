namespace LauncherVI.Plugins;

/// <summary>
/// A tiny declarative UI tree.
///
/// Plugins never touch WinUI types: WinUI 3 cannot be loaded twice into one process, and
/// a plugin compiled against a different Windows App SDK build would break the launcher
/// at runtime. Describing the widget as data instead means a plugin is portable across
/// launcher builds, and a JSON-only plugin needs no compiler at all.
/// </summary>
public sealed class UiNode
{
    /// <summary>One of the names in <see cref="UiNodeKindName"/>.</summary>
    public string Kind { get; set; } = UiNodeKindName.Stack;

    /// <summary>Primary text or the binding token, depending on <see cref="Kind"/>.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Optional secondary text (captions, hints, select count/detail, menu-button subtitle).</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>Segoe Fluent icon glyph for <see cref="UiNodeKindName.Icon"/>, buttons, badges, or selects.</summary>
    public string Glyph { get; set; } = string.Empty;

    /// <summary>Font size in logical pixels; 0 keeps the renderer default.</summary>
    public double FontSize { get; set; }

    /// <summary><c>bold</c>, <c>semibold</c>, <c>normal</c>.</summary>
    public string Weight { get; set; } = string.Empty;

    /// <summary><c>text</c>, <c>muted</c>, <c>accent</c>, <c>danger</c>.</summary>
    public string Tone { get; set; } = string.Empty;

    /// <summary><c>horizontal</c> or <c>vertical</c> for stacks; ignored elsewhere.</summary>
    public string Orientation { get; set; } = string.Empty;

    /// <summary>Gap between children for stacks and rows.</summary>
    public double Spacing { get; set; }

    /// <summary>0–100 for <see cref="UiNodeKindName.Progress"/>, or pixel height for <see cref="UiNodeKindName.Spacer"/>.</summary>
    public double Value { get; set; }

    /// <summary>Command id raised when an interactive node (<c>button</c>, clickable <c>badge</c>) is activated.</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Optional argument passed alongside <see cref="Command"/> to <see cref="ICommandProviderV10"/> (v10).</summary>
    public string? Argument { get; set; }

    /// <summary>
    /// Visual style variant (v10):
    /// <see cref="UiBadgeVariants"/> for <see cref="UiNodeKindName.Badge"/>, or
    /// <see cref="UiButtonVariants"/> (<c>accent</c>/<c>subtle</c>) for <see cref="UiNodeKindName.Button"/>,
    /// or <see cref="UiHeroVariants"/> for media cards.
    /// </summary>
    public string Variant { get; set; } = string.Empty;

    /// <summary>Local path or allowlisted HTTPS URL for avatars. Media covers require an allowlisted HTTPS URL.</summary>
    public string ImageSource { get; set; } = string.Empty;

    /// <summary>Fallback initials / short text shown inside <see cref="UiNodeKindName.Avatar"/> (v10).</summary>
    public string FallbackText { get; set; } = string.Empty;

    /// <summary>Explicit width in DIP (e.g. avatar diameter; default 36 for <see cref="UiNodeKindName.Avatar"/>) (v10).</summary>
    public double Width { get; set; }

    /// <summary>Explicit height in DIP (e.g. avatar diameter; defaults to <see cref="Width"/> or 36 for avatar) (v10).</summary>
    public double Height { get; set; }

    /// <summary>Disables interactive nodes when <c>true</c> (v10).</summary>
    public bool Disabled { get; set; }

    /// <summary>Optional hover tooltip text (v10).</summary>
    public string Tooltip { get; set; } = string.Empty;

    /// <summary>Optional stable UI Automation identifier (v10).</summary>
    public string AutomationId { get; set; } = string.Empty;

    /// <summary>Flyout entries for <see cref="UiNodeKindName.MenuButton"/> and <see cref="UiNodeKindName.Select"/> (v10).</summary>
    public List<UiMenuItem> MenuItems { get; set; } = [];

    /// <summary>Bindings available to <c>{token}</c> placeholders in this node.</summary>
    public Dictionary<string, string> Bindings { get; set; } = [];

    public List<UiNode> Children { get; set; } = [];
}

/// <summary>
/// Optional media card styles. The root stack's first child is the header and the rest are
/// bottom-aligned. Height is the minimum card height. ImageSource is an optional media cover.
/// </summary>
public static class UiHeroVariants
{
    public const string Cover = "hero";
    public const string Headline = "hero-headline";
    public const string Glass = "hero-glass";
    public const string Accent = "hero-accent";
    public const string More = "hero-more";
    public const string Account = "hero-account";
    public const string Select = "hero-select";
    public const string Vip = "hero-vip";
}

/// <summary>
/// One entry inside a <see cref="UiNodeKindName.MenuButton"/> or <see cref="UiNodeKindName.Select"/>
/// flyout (contract v10).
/// </summary>
public sealed class UiMenuItem
{
    public string Text { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    public string BadgeText { get; set; } = string.Empty;

    /// <summary>Badge variant from <see cref="UiBadgeVariants"/> when <see cref="BadgeText"/> is non-empty.</summary>
    public string BadgeVariant { get; set; } = string.Empty;

    /// <summary>
    /// Optional official badge image source (local cached PNG or allowlisted HTTPS URL, e.g. NetEase VIP icon).
    /// Rendered at compact height (~16 DIP) with <see cref="BadgeText"/> + <see cref="BadgeVariant"/> as instant fallback
    /// and HighContrast representation (v10).
    /// </summary>
    public string BadgeImageSource { get; set; } = string.Empty;

    public string Glyph { get; set; } = string.Empty;

    /// <summary>Optional mini circular avatar source (local path or allowlisted HTTPS URL).</summary>
    public string ImageSource { get; set; } = string.Empty;

    /// <summary>Fallback initials shown inside the mini avatar when <see cref="ImageSource"/> is absent or loading.</summary>
    public string FallbackText { get; set; } = string.Empty;

    public string Command { get; set; } = string.Empty;

    public string? Argument { get; set; }

    /// <summary>Optional secondary action button rendered on the right edge (e.g. delete account).</summary>
    public string SecondaryCommand { get; set; } = string.Empty;

    public string? SecondaryArgument { get; set; }

    /// <summary>Segoe Fluent glyph for the secondary action button (defaults to <c>\uE74D</c> Delete).</summary>
    public string SecondaryGlyph { get; set; } = string.Empty;

    public string SecondaryTooltip { get; set; } = string.Empty;

    /// <summary>Displays a checkmark when <c>true</c>.</summary>
    public bool IsChecked { get; set; }

    /// <summary>Renders as a horizontal separator line when <c>true</c>.</summary>
    public bool IsDivider { get; set; }

    /// <summary>Disables activation when <c>true</c>.</summary>
    public bool IsDisabled { get; set; }

    /// <summary>Renders as a non-interactive muted section heading when <c>true</c>.</summary>
    public bool IsGroupHeader { get; set; }
}

/// <summary>The node kinds the host renderer understands.</summary>
public static class UiNodeKindName
{
    public const string Stack = "stack";
    public const string Row = "row";
    public const string Text = "text";
    public const string Icon = "icon";
    public const string Avatar = "avatar";
    public const string Badge = "badge";
    public const string Progress = "progress";
    public const string Button = "button";
    public const string MenuButton = "menu-button";
    public const string Select = "select";
    public const string Divider = "divider";
    public const string Spacer = "spacer";

    public static readonly string[] All =
        [Stack, Row, Text, Icon, Avatar, Badge, Progress, Button, MenuButton, Select, Divider, Spacer];
}

/// <summary>Supported visual variants for <see cref="UiNodeKindName.Badge"/> and <see cref="UiMenuItem.BadgeVariant"/> (v10).</summary>
public static class UiBadgeVariants
{
    public const string VipCvip = "vip-cvip";
    public const string VipSvip = "vip-svip";
    public const string VipPackage = "vip-package";
    public const string VipExpired = "vip-expired";
    public const string Accent = "accent";
    public const string Muted = "muted";
    public const string Subtle = "subtle";
    public const string Hotkey = "hotkey";

    public static readonly string[] All =
        [VipCvip, VipSvip, VipPackage, VipExpired, Accent, Muted, Subtle, Hotkey];
}

/// <summary>Supported visual variants for <see cref="UiNodeKindName.Button"/> (v10).</summary>
public static class UiButtonVariants
{
    public const string Subtle = "subtle";
    public const string Accent = "accent";

    public static readonly string[] All = [Subtle, Accent];
}
