namespace LauncherVI.Plugins;

/// <summary>
/// The tone names a declarative node may carry, and what palette brush each one means.
///
/// Before this existed the tone vocabulary was implicit: <c>UiNodeRenderer</c> accepted any
/// string and the host mapped it with its own list — including a <c>danger</c> that pointed at
/// <c>RepositoryNewBadgeBrush</c>, a key that appeared in neither the contract's brush table nor
/// the host's overridable set. Now the contract owns the vocabulary and the mapping; a host only
/// resolves a <see cref="ThemeBrushKeys"/> name to a brush.
/// </summary>
public static class UiNodeTones
{
    public const string Text = "text";
    public const string Muted = "muted";
    public const string Accent = "accent";
    public const string Danger = "danger";
    public const string Line = "line";
    public const string Soft = "soft";

    public static readonly string[] All = [Text, Muted, Accent, Danger, Line, Soft];

    /// <summary>Maps a tone name to the palette brush it means. Unknown tones read as normal text.</summary>
    public static string PaletteKey(string? tone) => (tone ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Muted => ThemeBrushKeys.Muted,
        Accent => ThemeBrushKeys.Accent,
        Danger => ThemeBrushKeys.Danger,
        Line => ThemeBrushKeys.Line,
        Soft => ThemeBrushKeys.Soft,
        _ => ThemeBrushKeys.Text,
    };
}
