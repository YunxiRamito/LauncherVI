using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

/// <summary>
/// One widget another plugin contributes to the home canvas.
///
/// The canvas is itself a plugin, so it cannot see the host's private registries. The
/// host hands it these contributions instead, and the canvas decides how to draw them.
/// </summary>
public sealed class HostWidgetContribution
{
    /// <summary>Plugin that owns the widget (<c>launcher.builtin</c> for host widgets).</summary>
    public string PluginId { get; set; } = string.Empty;

    /// <summary>Absolute installation directory supplied by the host for local widget images (v10).</summary>
    public string PluginDirectory { get; set; } = string.Empty;

    public string WidgetId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Glyph { get; set; } = "\uE8A5";

    public double PreferredWidth { get; set; } = 260;

    public double PreferredHeight { get; set; } = 96;

    /// <summary>When <c>true</c> (v10), the surface skips the default icon + title header.</summary>
    public bool HideHeader { get; set; }

    /// <summary>Optional built-in view factory. Keep Render as the fallback and data source.</summary>
    public Func<IWidgetView>? CreateView { get; set; }

    /// <summary>Declarative body, when the contributing plugin provided one.</summary>
    public UiNode? Body { get; set; }

    /// <summary>Code body, when the contributing plugin renders dynamically.</summary>
    public Func<IWidgetContext, UiNode?>? Render { get; set; }

    /// <summary>Invokes a declared command on the contributing plugin when a button node is clicked.</summary>
    public Action<string>? ExecuteCommand { get; set; }

    /// <summary>
    /// Invokes a parameterized command (v10) on the contributing plugin.
    /// Callers fall back to <see cref="ExecuteCommand"/> when this is null.
    /// </summary>
    public Action<string, string?>? ExecuteCommandWithArgument { get; set; }
}

/// <summary>
/// A shell element (greeting text, account block, action dock) the canvas plugin may
/// reposition. The host owns these elements; the plugin only moves them.
/// </summary>
public sealed class HostMovableElement
{
    public string Id { get; set; } = string.Empty;

    /// <summary>The live element. Only ever touch it on the UI thread.</summary>
    public FrameworkElement? Element { get; set; }

    /// <summary>Applies an offset in stage pixels, relative to the element's layout position.</summary>
    public Action<double, double>? Move { get; set; }
}
