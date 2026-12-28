using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ApplyGlassSurfaces(string area, LauncherThemePack pack, SkinLayoutScope scope)
    {
        Brush Material() => GlassEnabled ? SkinGlass.Brush(_shellPalette.Surface) :
            new SolidColorBrush(SkinGlass.Opaque(_shellPalette.Surface));
        if (area == "settings" && PreferencesPane.IsSettingsOverview)
            PreferencesPane.ApplyOverviewGlass(Material(), scope);

        // Share one backdrop across the four tabs. The detached navigation has its
        // own full strip and must leave the Win32 title-bar drag regions untouched.
        if (DetachedNavigation) return;
        var backdrop = new Border
        {
            Background = Material(),
            BorderBrush = SkinGlass.Edge(),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(Math.Min(24, _skinPolicy.Radius ?? 18)),
            Margin = new Thickness(-3, 4, -3, 4),
            IsHitTestVisible = false
        };
        LauncherCornerStyle.Exclude(backdrop);
        AutomationProperties.SetAccessibilityView(backdrop, AccessibilityView.Raw);
        ShellNav.Children.Insert(0, backdrop);
        scope.OnReset(() => ShellNav.Children.Remove(backdrop));
        if (GlassEnabled)
            SkinLiquidLens.Attach(backdrop, SkinBackdropHost, pack, _palette.IsDark, scope, CurrentSkinPageKey);
        if (ShellMotion) SkinMotionEffects.FadeInArtwork(backdrop);
    }

    private Border? _skinPortrait;

    private void ApplyProfileSkin(SkinLayoutScope scope)
    {
        string style = EffectiveWidgetStyle;
        if (style == "native") return;
        ApplySkinButtonSurface(GreetingAvatarButton, scope, bevel: style == "bevel");
        var ink = new SolidColorBrush(_shellPalette.Text);
        scope.Set(GreetingAvatarButton, Control.BackgroundProperty,
            GlassEnabled ? SkinGlass.Brush(_shellPalette.Surface) : new SolidColorBrush(_shellPalette.Surface));
        scope.Set(GreetingAvatarButton, Control.BorderBrushProperty, new SolidColorBrush(_shellPalette.Line));
        scope.Set(GreetingAvatarButton, Control.BorderThicknessProperty, new Thickness(1));
        scope.Set(GreetingAvatarButton, Control.ForegroundProperty, ink);
        SetProfileInk(scope, ink);

        // Keep the native picture as the size source, including the compact window
        // breakpoint. This overlay renders only the current account, never a copy
        // exposed to the skin's script, and has no independent focus or hit target.
        if (WantsGlass || style is not ("flat" or "bevel")) return;
        var tile = new Border
        {
            CornerRadius = new CornerRadius(Math.Min(8, _skinPolicy.Radius ?? 0)),
            IsHitTestVisible = false
        };
        LauncherCornerStyle.Exclude(tile);
        AutomationProperties.SetAccessibilityView(tile, AccessibilityView.Raw);
        scope.Set(GreetingAvatar, UIElement.OpacityProperty, 0d);
        ProfilePortrait.Children.Add(tile);
        _skinPortrait = tile;
        scope.OnReset(() =>
        {
            _skinPortrait = null;
            ProfilePortrait.Children.Remove(tile);
        });
        UpdateSkinPortrait();
    }

    private void UpdateSkinPortrait()
    {
        if (_skinPortrait is not { } tile) return;
        if (GreetingAvatar.ProfilePicture is { } image)
        {
            tile.Child = null;
            tile.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
            return;
        }

        tile.Background = new SolidColorBrush(LauncherPalette.Mix(_shellPalette.Surface, _shellPalette.Text, .12));
        var ink = new SolidColorBrush(_shellPalette.Text);
        tile.Child = string.IsNullOrWhiteSpace(GreetingAvatar.Initials)
            ? new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Glyph = "\uE77B", Foreground = ink, FontSize = 18
            }
            : new TextBlock
            {
                Text = GreetingAvatar.Initials, Foreground = ink, FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
    }
}
