namespace LauncherVI;

// No XAML or media dependencies here. A profile only describes how to play a transition.
// Each surface owns its own cancellation and the user's five choices never write into a pack.
internal enum SkinMotionPreset { Native, None, Fade, Slide, Classic, Layers, Coast, Blocks }

internal readonly record struct SkinMotionSpec(
    int EnterMs, int ExitMs, double X, double Y, double Scale, double PressScale,
    float X1, float Y1, float X2, float Y2);

internal static class SkinMotionPolicy
{
    internal static SkinMotionPreset Resolve(bool enabled, string? choice, string? recommendation, string? packId)
    {
        if (!enabled) return SkinMotionPreset.None;
        bool follow = choice is null or "" or "theme";
        return (follow ? recommendation : choice) switch
        {
            "none" => SkinMotionPreset.None,
            "fade" => SkinMotionPreset.Fade,
            "slide" => SkinMotionPreset.Slide,
            "classic" => SkinMotionPreset.Classic,
            "layers" => SkinMotionPreset.Layers,
            "coast" => SkinMotionPreset.Coast,
            "blocks" => SkinMotionPreset.Blocks,
            null or "" when follow => packId switch
            {
                "iv-classic" => SkinMotionPreset.Classic,
                "v-classic" or "v-new-classic" or "v-legacy-classic" or "ol-classic" => SkinMotionPreset.Layers,
                "vi-classic" => SkinMotionPreset.Coast,
                "minecraft-loading" => SkinMotionPreset.Blocks,
                _ => SkinMotionPreset.Native
            },
            _ => SkinMotionPreset.Native
        };
    }

    // The media belongs to the active pack. Explicit launcher presets must also work
    // with no installed pack and must not start a previously selected pack's video.
    internal static bool UseMedia(string? choice, string? recommendation, bool canAnimate, bool hasMedia) =>
        canAnimate && hasMedia && choice is (null or "" or "theme") && recommendation is not ("none" or "native");

    // Only an actual intro overrides the native wordmark. Wallpaper sources and
    // the motion family inferred from a legacy pack ID are not intro choices.
    internal static bool UseWordmark(string? choice, string? recommendation, bool canAnimate,
        bool useIntroMedia, bool protocol, bool probe) =>
        !useIntroMedia && !protocol && !probe &&
        Resolve(canAnimate, choice, recommendation, packId: null) == SkinMotionPreset.Native;

    // X/Y are fractions of a surface-specific travel distance. Overlays and controls
    // use the same timing family but smaller travel and no overshoot into adjacent controls.
    internal static SkinMotionSpec Spec(SkinMotionPreset preset) => preset switch
    {
        SkinMotionPreset.None => new(0, 0, 0, 0, 1, 1, 0, 0, 1, 1),
        SkinMotionPreset.Fade => new(167, 110, 0, 0, 1, 1, .17f, .76f, .28f, 1),
        SkinMotionPreset.Slide => new(250, 167, .72, 0, 1, .977, .10f, .90f, .20f, 1),
        SkinMotionPreset.Classic => new(167, 100, -.35, 0, 1, .958, .12f, .82f, .17f, 1),
        SkinMotionPreset.Layers => new(260, 170, .92, -.08, .978, .976, .19f, .89f, .21f, 1),
        SkinMotionPreset.Coast => new(300, 190, .12, .37, .987, .984, .23f, .80f, .19f, 1),
        SkinMotionPreset.Blocks => new(180, 116, 0, .20, .966, .948, .12f, .68f, .20f, 1),
        _ => new(320, 210, 1, 0, 1, 1, .18f, .82f, .22f, 1)
    };

    // Only equivalent events are aliases. A missing asset must remain quiet rather
    // than accidentally playing a generic click for a warning or an error.
    internal static (string? Alias, string? Legacy, string? Extracted) SoundAliases(string action) => action switch
    {
        "click" => ("selected", null, "vi-02-click"),
        "selected" => ("click", null, "vi-02-click"),
        "select" => ("move-setting", null, "vi-01-select"),
        "progress" => ("sliderDrag", "seek-drag", "vi-03-seek-drag"),
        "sliderDrag" or "sliderRelease" => ("progress", "seek-drag", "vi-03-seek-drag"),
        "back" => (null, null, "vi-04-back"),
        "toggleOn" or "toggleOff" => ("toggle", null, "vi-05-toggle"),
        "toggle" => ("toggleOn", "toggleOff", "vi-05-toggle"),
        _ => default
    };

    internal static bool IsSlider(string action) => action is "progress" or "sliderDrag" or "sliderRelease";
}

// Runs on the UI thread before resolving the sound provider or touching the filesystem.
// A final release is a separate event even when a drag was just played.
internal sealed class SliderSoundGate
{
    private long? _lastDrag;

    internal bool Allow(string action, long now)
    {
        if (action is not ("sliderDrag" or "progress")) return true;
        if (_lastDrag is long previous && now - previous < 120) return false;
        _lastDrag = now;
        return true;
    }
}
