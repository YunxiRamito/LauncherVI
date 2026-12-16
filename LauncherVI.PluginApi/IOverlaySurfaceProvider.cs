using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

/// <summary>
/// A plugin that draws <em>on top of</em> the launcher instead of taking over its home stage.
///
/// <see cref="ISurfaceProvider"/> has exactly one slot: whoever gets it owns the home stage.
/// Anything ambient — a danmaku layer, a recording indicator, a HUD — must not compete for
/// that slot, and must not push the canvas plugin out of it. Overlays are additive: several
/// may be mounted at once, they never participate in the home layout, and the host may hide
/// them (window minimised, a settings panel opened) without asking the plugin to rebuild.
///
/// The returned element is owned by the plugin: build it once, keep it, update it yourself.
/// </summary>
public interface IOverlaySurfaceProvider
{
    /// <summary>
    /// Build (or return the already built) overlay root. Called once on the UI thread.
    /// Returning null means the plugin contributes no overlay right now.
    /// </summary>
    FrameworkElement? CreateOverlay(IOverlayContext context);
}

/// <summary>What an overlay plugin may ask of the launcher while building and running.</summary>
public interface IOverlayContext
{
    /// <summary>Resolves palette brushes so the overlay matches the launcher theme.</summary>
    Brush Brush(string key);

    /// <summary>Launcher language code (<c>zh-CN</c>, <c>en</c>, …).</summary>
    string Language { get; }

    /// <summary>Resolves a launcher UI string, so an overlay speaks the same language.</summary>
    string Text(string key);

    /// <summary>Read-only launcher data.</summary>
    ILauncherInfo Launcher { get; }

    /// <summary>This plugin's private settings.</summary>
    IPluginSettings Settings { get; }

    IPluginLog Log { get; }

    /// <summary>Writes the overlay's own files next to the launcher's own settings.</summary>
    string DataDirectory { get; }

    /// <summary>Current overlay area, in DIPs. Changes are announced through <see cref="GeometryChanged"/>.</summary>
    double Width { get; }

    double Height { get; }

    /// <summary>
    /// Right-aligned control-panel anchor in overlay DIPs (left/right edges match the
    /// repository picker / launch column, top edge is the top of ControlPanel). Empty
    /// (<c>Width &lt;= 0</c>) when the host has not measured it yet.
    /// </summary>
    Windows.Foundation.Rect AnchorRect => default;

    /// <summary>
    /// Live window state (foreground / minimised), shared by every plugin in this window.
    /// This is the same state the launcher uses for its own pause logic, not a guess based
    /// on <c>Visibility</c> — <c>Visibility</c> also goes false while the window is being
    /// shown for the first time, which is not minimisation.
    /// </summary>
    IHostWindowState Window { get; }

    /// <summary>Raised on the UI thread whenever <see cref="Width"/> / <see cref="Height"/> change.</summary>
    event EventHandler<OverlayGeometryChangedEventArgs>? GeometryChanged;

    /// <summary>
    /// Let the overlay receive pointer input. Default is <c>false</c> (clicks pass through to
    /// the launcher). Turn it on only when the overlay really has controls to press, and turn
    /// it back off when they go away: a hit-testable full-window overlay swallows the shell.
    /// </summary>
    void SetHitTestVisible(bool visible);

    /// <summary>
    /// Ask the host to collapse/restore this overlay (the host also does this itself when the
    /// window is minimised or a settings panel is open). The plugin keeps its element; only
    /// visibility changes.
    /// </summary>
    void SetOverlayVisible(bool visible);

    /// <summary>
    /// Ask the host to play a themed UI sound (e.g. <c>"selected"</c>, <c>"select"</c>,
    /// <c>"back"</c>, <c>"toggle"</c>, <c>"progress"</c>). No-op when key sounds are off.
    /// </summary>
    void PlaySound(string actionId) { }
}

/// <summary>
/// Optional widget placement supplied by an overlay host. Check for this interface
/// on <see cref="IOverlayContext"/> and keep the default placement if it is absent.
/// Read properties and request changes on the UI thread.
/// </summary>
public interface IWidgetOverlayLayout
{
    /// <summary>True if the widget cannot be moved or reset by this overlay.</summary>
    bool LayoutLocked { get; }

    /// <summary>Saved horizontal and vertical ratios in [0, 1], or null for default placement.</summary>
    Windows.Foundation.Point? WidgetPosition { get; }

    /// <summary>Allowed placement rectangle in overlay DIPs. Empty until measured.</summary>
    Windows.Foundation.Rect WidgetBounds { get; }

    /// <summary>Available column while dragging, before committing the new horizontal ratio.</summary>
    Windows.Foundation.Rect WidgetBoundsAt(double xRatio) => WidgetBounds;

    /// <summary>Raised on the UI thread when the lock, position or available bounds change.</summary>
    event EventHandler? WidgetLayoutChanged;

    /// <summary>Requests a relative placement after dragging. Ignored while locked.</summary>
    void SaveWidgetPosition(double xRatio, double yRatio);

    /// <summary>Requests default placement. Ignored while locked.</summary>
    void ResetWidgetPosition();
}

/// <summary>New overlay area, in DIPs.</summary>
public sealed class OverlayGeometryChangedEventArgs : EventArgs
{
    public double Width { get; init; }

    public double Height { get; init; }

    /// <summary>DIP-to-physical-pixel ratio of the window, for plugins that need sharp text.</summary>
    public double RasterScale { get; init; }

    /// <summary>Right-aligned control-panel anchor in overlay DIPs, or empty when unavailable.</summary>
    public Windows.Foundation.Rect AnchorRect { get; init; }
}

/// <summary>
/// Window foreground / minimisation state, answered by the launcher's own window logic, plus
/// the one thing a plugin may say back to the window: a notice the player will actually see.
///
/// A plugin that renders continuously (or streams data) uses this to pause work while the
/// window is minimised; the events fire on the UI thread. Promises to the player used to end
/// in the log file only, so a plugin that noticed a problem had no way to say so.
/// </summary>
public interface IHostWindowState
{
    /// <summary>True when the launcher window is the foreground window (not merely visible).</summary>
    bool IsActive { get; }

    /// <summary>True when the launcher window is minimised.</summary>
    bool IsMinimized { get; }

    event EventHandler<bool>? ActiveChanged;

    event EventHandler<bool>? MinimizedChanged;

    /// <summary>
    /// Shows the launcher's notice window. Title and detail are plain text; the window's look
    /// and lifetime stay the launcher's own, so it cannot outlive the process or be styled into
    /// something the player does not recognise.
    /// </summary>
    void ShowNotice(string title, string detail);
}
