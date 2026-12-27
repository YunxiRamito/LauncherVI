using System.Runtime.InteropServices;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;
using Colors = Microsoft.UI.Colors;

namespace LauncherVI;

internal sealed partial class LauncherWidgetsSurface
{
    private ControlTemplate? _bevelButton, _flatButton;
    private FontFamily? _widgetFont;
    private PluginSkin? _pluginSkin;
    private bool _pluginRepaintQueued;

    private readonly record struct PluginSkinKey(CardPaint? Paint, ControlTemplate? Bevel,
        ControlTemplate? Flat, FontFamily? Font, Color Command, Color Danger);

    private void RefreshPluginSkin()
    {
        var paint = _podiumPaint;
        var font = _isHighContrast() ? null : _widgetFont;
        if (paint is null && font is null)
        {
            if (_pluginSkin is null) return;
            _pluginSkin = null;
        }
        else
        {
            Color Source(string key, Color fallback) => (ResolveUiToneBrush(key) as SolidColorBrush)?.Color ?? fallback;
            var key = new PluginSkinKey(paint, _bevelButton, _flatButton, font,
                Source(ThemeBrushKeys.Accent, paint?.Accent.Color ?? default),
                Source(ThemeBrushKeys.Danger, paint?.Text.Color ?? default));
            if (_pluginSkin?.Key == key) return;
            _pluginSkin = new PluginSkin(key);
        }

        // The shell normally follows SetSkinStyle with RefreshContent. Coalesce
        // that with palette-only changes, without calling any plugin Render twice.
        if (_pluginRepaintQueued || _pluginCards.Count == 0 || !IsLoaded) return;
        _pluginRepaintQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _pluginRepaintQueued = false;
            if (!IsLoaded) return;
            bool changed = false;
            foreach (var entry in _pluginCards.Values)
            {
                if (entry.Presentation is not { } old || old.Skin == _pluginSkin) continue;
                ReleasePresentation(entry);
                RenderDeclarativeCard(entry, old.Node);
                changed = true;
            }
            if (changed) ApplyResponsiveLayout();
        });
    }

    // UiNodeRenderer also owns the commands inside a flyout, outside the card's
    // visual tree. Invalidate those callbacks before replacing or unloading it.
    private sealed class WidgetPresentation(UiNode? node, PluginSkin? skin)
    {
        internal UiNode? Node { get; } = node;
        internal PluginSkin? Skin { get; } = skin;
        internal Action<string, string?>? Command;
        private FlyoutBase? _popup;
        private bool _released;

        internal void Invoke(string id, string? value) => Command?.Invoke(id, value);

        internal void Prepare(FlyoutBase popup, Action<FlyoutBase>? prepare)
        {
            if (_released) return;
            _popup = popup;
            prepare?.Invoke(popup);
        }

        internal void Release()
        {
            _released = true;
            Command = null;
            try { _popup?.Hide(); }
            catch (Exception e) when (e is COMException or InvalidOperationException) { }
            _popup = null;
        }
    }

    private static void ReleasePresentation(PluginCardEntry entry)
    {
        if (entry.Presentation is not { } old) return;
        entry.Presentation = null;
        old.Release();
        entry.Body.Children.Clear();
        if (old.Skin?.Paint is null) return;
        LauncherCornerStyle.SetSkinOverride(entry.Card, null);
        entry.Card.BorderThickness = new Thickness(1);
        ApplyCardCorners(entry.Card);
    }

    private sealed class PluginSkin
    {
        internal readonly PluginSkinKey Key;
        internal CardPaint? Paint => Key.Paint;
        private readonly SolidColorBrush? _soft, _command, _commandInk, _danger;

        internal PluginSkin(PluginSkinKey key)
        {
            Key = key;
            if (key.Paint is not { } paint) return;
            var plate = paint.Background.Color;
            var text = paint.Text.Color;
            _danger = new SolidColorBrush(LauncherPalette.ReadableAccent(key.Danger, plate, text));
            var fill = LauncherPalette.WithAlpha(key.Command, 255);
            _command = new SolidColorBrush(fill);
            _commandInk = new SolidColorBrush(
                LauncherPalette.Contrast(Colors.Black, fill) >= LauncherPalette.Contrast(Colors.White, fill)
                    ? Colors.Black : Colors.White);

            // Tint the control face only while all semantic inks remain legible.
            // Glass is a single acrylic card with ordinary, translucent children.
            for (int alpha = 24; alpha >= 0; alpha -= 4)
            {
                var face = LauncherPalette.Mix(plate, text, alpha / 255d);
                if (alpha > 0 && (LauncherPalette.Contrast(text, face) < 4.5 ||
                    LauncherPalette.Contrast(paint.Accent.Color, face) < 4.5 ||
                    LauncherPalette.Contrast(paint.Muted.Color, face) < 4.5 ||
                    LauncherPalette.Contrast(_danger.Color, face) < 4.5)) continue;
                _soft = new SolidColorBrush(paint.Theme.Policy.Style == "glass"
                    ? LauncherPalette.WithAlpha(text, (byte)alpha) : face);
                break;
            }
        }

        internal Brush? Tone(string key) => Paint is not { } paint ? null : key switch
        {
            ThemeBrushKeys.Surface => paint.Background,
            ThemeBrushKeys.Text or ThemeBrushKeys.SoftText => paint.Text,
            ThemeBrushKeys.Muted => paint.Muted,
            ThemeBrushKeys.Accent or ThemeBrushKeys.Greeting => paint.Accent,
            ThemeBrushKeys.Soft => _soft,
            ThemeBrushKeys.Line => paint.Divider,
            ThemeBrushKeys.Danger => _danger,
            _ => null
        };

        // The renderer calls this hook for the initial tree AND every search
        // result list. Visit only its authored children, never a control template
        // or a plugin's own IWidgetView. Preserve glyph fonts and branded art.
        internal void Apply(DependencyObject node, Brush? commandInk = null)
        {
            if (node is TextBlock label)
            {
                if (commandInk is not null) label.Foreground = commandInk;
                if (Key.Font is { } font && label.ReadLocalValue(TextBlock.FontFamilyProperty) == DependencyProperty.UnsetValue)
                    label.FontFamily = font;
                return;
            }
            if (node is FontIcon icon)
            {
                if (commandInk is not null) icon.Foreground = commandInk;
                return;
            }
            // The empty-search label is inserted directly under the scroll
            // viewer without another renderer pass, so let it inherit here.
            if (node is Control control && control is Button or TextBox or ScrollViewer && Key.Font is { } family &&
                control.ReadLocalValue(Control.FontFamilyProperty) == DependencyProperty.UnsetValue)
                control.FontFamily = family;

            if (Paint is { } paint)
            {
                var policy = paint.Theme.Policy;
                switch (node)
                {
                    case Button button:
                        var template = policy.BevelButton(button.BorderThickness.Left > 0) ? Key.Bevel : Key.Flat;
                        if (template is not null && button.Template != template) button.Template = template;
                        SetCorner(button, Control.CornerRadiusProperty, policy.Radius(HomeCorners.Control));
                        if (button.Background == paint.Accent || button.Background == _command)
                        {
                            button.Background = _command;
                            button.Foreground = commandInk = _commandInk;
                        }
                        break;
                    case TextBox search:
                        SetCorner(search, Control.CornerRadiusProperty, policy.Radius(HomeCorners.Control));
                        search.Background = _soft;
                        search.Foreground = paint.Text;
                        search.PlaceholderForeground = paint.Muted;
                        search.Resources["TextControlBorderBrushFocused"] = paint.Accent;
                        break;
                    case ProgressBar bar:
                        bar.Background = paint.Divider;
                        SetCorner(bar, Control.CornerRadiusProperty, Math.Min(1.5, policy.Radius(HomeCorners.Control)));
                        break;
                    case Border border when border.ReadLocalValue(Border.CornerRadiusProperty) is CornerRadius design:
                        double radius = policy.Radius(design.TopLeft);
                        if (design.TopLeft == HomeCorners.Badge && border.Child is StackPanel) radius = Math.Min(3, radius);
                        SetCorner(border, Border.CornerRadiusProperty, radius);
                        break;
                    case Grid grid when grid.ReadLocalValue(Grid.CornerRadiusProperty) is CornerRadius design:
                        SetCorner(grid, Grid.CornerRadiusProperty, policy.Radius(design.TopLeft));
                        break;
                }
            }

            switch (node)
            {
                case Panel panel:
                    foreach (var child in panel.Children) Apply(child, commandInk);
                    break;
                case Border { Child: { } child }:
                    Apply(child, commandInk);
                    break;
                case ContentControl { Content: UIElement content }:
                    Apply(content, commandInk);
                    break;
            }
        }

        private static void SetCorner(DependencyObject target, DependencyProperty property, double value)
        {
            LauncherCornerStyle.SetSkinOverride(target, value);
            target.SetValue(property, new CornerRadius(value));
        }
    }
}
