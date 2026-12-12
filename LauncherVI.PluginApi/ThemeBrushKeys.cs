namespace LauncherVI.Plugins;

/// <summary>
/// Palette keys a surface may resolve through <see cref="ISurfaceContext.Brush"/>.
///
/// Kept in its own file with no WinUI types so the console checks can link it — the declaration
/// side (ISurfaceProvider) needs WinUI, the key names do not.
/// </summary>
public static class ThemeBrushKeys
{
    public const string Surface = "SurfaceBrush";
    public const string Line = "LineBrush";
    public const string Text = "TextBrush";
    public const string Muted = "MutedBrush";
    public const string Accent = "AccentBrush";
    public const string Soft = "BadgeBrush";
    public const string SoftText = "BadgeLabelBrush";
    public const string Greeting = "GreetingAccentBrush";

    /// <summary>Destructive / error accent, used by <see cref="UiNodeTones.Danger"/>.</summary>
    public const string Danger = "DangerBrush";

    public static readonly string[] All =
        [Surface, Line, Text, Muted, Accent, Soft, SoftText, Greeting, Danger];
}
