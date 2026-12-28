using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

internal static class SkinLayoutStyles
{
    // Skin selectors can only address explicitly registered components, never arbitrary XAML names.
    internal static void Apply(LauncherThemePack pack, bool dark, IReadOnlyDictionary<string, SkinLayoutSlot> slots,
        SkinLayoutScope scope, string activePage, bool glassEnabled = false)
    {
        if (pack.Skin is not { } skin) return;
        string scheme = dark ? "dark" : "light";
        var fonts = new Dictionary<string, FontFamily>(StringComparer.Ordinal);
        foreach (var group in skin.ParsedStyles.Where(rule => rule.Mode == "any" || rule.Mode == scheme)
            .GroupBy(rule => rule.Target, StringComparer.Ordinal))
        {
            bool glass = skin.Appearance.Material == "glass" &&
                group.Key is "home.profile" or "home.repository" or "home.launch";
            // Each color is shared only within this slot and only while its theme is active.
            // Pointer activity must not allocate a new composition effect on every movement.
            Dictionary<string, Brush>? tints = null;
            Brush Background(string hex)
            {
                if (!glass) return BrushFor(hex);
                tints ??= new(StringComparer.Ordinal);
                if (tints.TryGetValue(hex, out var previous)) return previous;
                var color = BrushFor(hex).Color;
                return tints[hex] = color.A is 0 or 255 ? new SolidColorBrush(color) :
                    glassEnabled ? SkinGlass.Brush(color) : new SolidColorBrush(SkinGlass.Opaque(color));
            }
            if (!slots.TryGetValue(group.Key, out var slot)) continue;
            var rules = group.OrderBy(rule => rule.Mode == "any" ? 0 : 1)
                .Select(rule => (Rule: rule, Font: Font(rule))).ToArray();
            // Register once for the whole cascade. Resetting a hover/pressed value must leave
            // the base style protected from the window-wide corner sweep.
            var corner = rules.FirstOrDefault(entry => entry.Rule.CornerRadius.HasValue).Rule?.CornerRadius;
            if (corner.HasValue && slot.Face is Control or Border or Grid or StackPanel)
            {
                LauncherCornerStyle.SetSkinOverride(slot.Face, corner);
                scope.OnReset(() => LauncherCornerStyle.SetSkinOverride(slot.Face, null));
            }
            foreach (var entry in rules.Where(entry => entry.Rule.State == "normal"))
            {
                // Older Glass Orchard archives shipped a permanent highlight on the first tile.
                var rule = entry.Rule;
                if (pack.Id == "studio-layers" && group.Key == "settings.personalization" &&
                    rule.Background is "#151C6F54" or "#1598E2B8")
                    rule = rule with { Background = null };
                ApplyRule(slot, rule, entry.Font, scope, Background);
            }
            // Selection is a persistent layer. Transient states must return to the selected tab's
            // palette, even when only one or two properties are overridden by the author.
            if (group.Key == "navigation." + activePage)
                foreach (var entry in rules.Where(entry => entry.Rule.State == "selected"))
                    ApplyRule(slot, entry.Rule, entry.Font, scope, Background);
            if (slot.Face is not Control control || rules.All(entry => entry.Rule.State is "normal" or "selected")) continue;

            var interaction = new SkinLayoutScope();
            bool over = control is ButtonBase { IsPointerOver: true }, pressed = control is ButtonBase { IsPressed: true };
            (string State, bool Focused) previous = ("", false);
            void Refresh()
            {
                string next = !control.IsEnabled ? "disabled" : pressed ? "pressed" : over ? "hover" : "normal";
                bool focused = control.IsEnabled && control.FocusState == FocusState.Keyboard;
                if (previous == (next, focused)) return;
                previous = (next, focused);
                interaction.Dispose();
                if (focused) ApplyState("focused");
                if (next != "normal") ApplyState(next);
            }
            void ApplyState(string state)
            {
                foreach (var entry in rules)
                    if (entry.Rule.State == state) ApplyRule(slot, entry.Rule, entry.Font, interaction, Background);
            }
            void Enter(object sender, PointerRoutedEventArgs args) { over = true; Refresh(); }
            void Leave(object sender, PointerRoutedEventArgs args) { over = pressed = false; Refresh(); }
            control.PointerEntered += Enter;
            control.PointerExited += Leave;
            long enabled = control.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) =>
            {
                pressed = false;
                Refresh();
            });
            scope.OnReset(() =>
            {
                control.PointerEntered -= Enter;
                control.PointerExited -= Leave;
                control.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, enabled);
                interaction.Dispose();
            });
            if (rules.Any(entry => entry.Rule.State == "focused"))
            {
                long focus = control.RegisterPropertyChangedCallback(UIElement.FocusStateProperty, (_, _) => Refresh());
                scope.OnReset(() => control.UnregisterPropertyChangedCallback(UIElement.FocusStateProperty, focus));
            }
            if (control is ButtonBase button)
            {
                long token = button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, (_, _) =>
                {
                    pressed = button.IsPressed;
                    Refresh();
                });
                scope.OnReset(() => button.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, token));
            }
            else
            {
                var press = new PointerEventHandler((_, _) => { pressed = true; Refresh(); });
                var release = new PointerEventHandler((_, _) => { pressed = false; Refresh(); });
                control.AddHandler(UIElement.PointerPressedEvent, press, true);
                control.AddHandler(UIElement.PointerReleasedEvent, release, true);
                control.PointerCaptureLost += release;
                control.PointerCanceled += release;
                scope.OnReset(() =>
                {
                    control.RemoveHandler(UIElement.PointerPressedEvent, press);
                    control.RemoveHandler(UIElement.PointerReleasedEvent, release);
                    control.PointerCaptureLost -= release;
                    control.PointerCanceled -= release;
                });
            }
            Refresh();
        }

        FontFamily? Font(SkinLayoutStyle rule)
        {
            if (rule.FontFamily is not { } name) return null;
            string key = rule.FontAsset + "#" + name;
            if (fonts.TryGetValue(key, out var existing)) return existing;
            if (ResolveFont(pack, rule) is not { } font) return null;
            return fonts[key] = font;
        }
    }

    internal static FontFamily? ResolveFont(LauncherThemePack pack, SkinLayoutStyle rule)
    {
        if (rule.FontFamily is not { } name || pack.Skin is not { } skin) return null;
        if (rule.FontAsset is { } asset)
        {
            if (!skin.Assets.Contains(asset, StringComparer.Ordinal)) return null;
            string path = LauncherSkinValidation.ResolveResourcePath(pack.RootPath, asset);
            name = new Uri(path, UriKind.Absolute).AbsoluteUri + "#" + name;
        }
        return new FontFamily(name + ", Segoe UI, Microsoft YaHei UI");
    }

    internal static SolidColorBrush BrushFor(string hex)
    {
        uint value = uint.Parse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return new SolidColorBrush(Color.FromArgb(hex.Length == 9 ? (byte)(value >> 24) : (byte)255,
            (byte)(value >> 16), (byte)(value >> 8), (byte)value));
    }

    private static void ApplyRule(SkinLayoutSlot slot, SkinLayoutStyle rule, FontFamily? font, SkinLayoutScope scope,
        Func<string, Brush> backgroundBrush)
    {
        var face = slot.Face;
        bool navigation = rule.Target.StartsWith("navigation.", StringComparison.Ordinal);
        var ink = rule.Foreground is { } color ? BrushFor(color) : null;
        void Surface(DependencyProperty background, DependencyProperty borderBrush, DependencyProperty borderThickness,
            DependencyProperty radius)
        {
            if (rule.Background is { } fill) scope.Set(face, background, backgroundBrush(fill));
            if (rule.BorderColor is { } line) scope.Set(face, borderBrush, BrushFor(line));
            if (rule.BorderThickness is double thickness)
                scope.Set(face, borderThickness, new Thickness(navigation ? Math.Min(thickness, 2) : thickness));
            if (rule.CornerRadius is double corner) scope.Set(face, radius, new CornerRadius(corner));
        }
        void Typography(FrameworkElement text, DependencyProperty foreground, DependencyProperty size, DependencyProperty family)
        {
            if (ink is not null) scope.Set(text, foreground, ink);
            // The shell measures translated labels in the author's font and owns responsive sizing.
            if (font is not null) scope.Set(text, family, font);
            if (!navigation && rule.FontSize is double value) scope.Set(text, size, value);
        }
        switch (face)
        {
            case Control:
                Surface(Control.BackgroundProperty, Control.BorderBrushProperty, Control.BorderThicknessProperty, Control.CornerRadiusProperty);
                Typography(face, Control.ForegroundProperty, Control.FontSizeProperty, Control.FontFamilyProperty);
                break;
            case Border:
                Surface(Border.BackgroundProperty, Border.BorderBrushProperty, Border.BorderThicknessProperty, Border.CornerRadiusProperty);
                break;
            case Grid:
                Surface(Panel.BackgroundProperty, Grid.BorderBrushProperty, Grid.BorderThicknessProperty, Grid.CornerRadiusProperty);
                break;
            case StackPanel:
                Surface(Panel.BackgroundProperty, StackPanel.BorderBrushProperty, StackPanel.BorderThicknessProperty, StackPanel.CornerRadiusProperty);
                break;
            case Panel when rule.Background is { } panelFill:
                scope.Set(face, Panel.BackgroundProperty, BrushFor(panelFill));
                break;
            case TextBlock:
                Typography(face, TextBlock.ForegroundProperty, TextBlock.FontSizeProperty, TextBlock.FontFamilyProperty);
                break;
        }
        if (slot.Label is { } label)
            Typography(label, TextBlock.ForegroundProperty, TextBlock.FontSizeProperty, TextBlock.FontFamilyProperty);
        if (ink is not null) slot.ApplyInk?.Invoke(scope, ink);
        if (rule.Opacity is double opacity && !navigation)
            scope.Set(face, UIElement.OpacityProperty, opacity);
    }
}
