using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private string _skinHomeLayout = "native";
    private bool CenteredHome => !OnLaunchPage && _skinHomeLayout == "centered";
    private bool LeftHome => !OnLaunchPage && _skinHomeLayout is "left" or "compact";
    // A separate profile row needs room for the native title, widget and chat editor
    // as well as the repository and action rows. Never move the user's widgets to fit it.
    private bool NeedsCompactCenter => ScaledContent.Height > 0 &&
        AvailableHomeHeight < 392 + HomeHintRow.Height.Value;

    private double AvailableHomeHeight =>
        _visiblePage == ShellPage.Home && LauncherAnnouncementBar.Visibility == Visibility.Visible
            ? Math.Max(0, ScaledContent.Height - LauncherAnnouncementBar.ActualHeight - LauncherAnnouncementBar.Margin.Top)
            : ScaledContent.Height;

    // Arrange the real native groups. Their progress, save, permission and task actions can
    // appear at any time, so the command stack must stay in the dock's Auto rows.
    private void ApplySkinHomeLayout(string layout, bool compactCenter, SkinLayoutScope scope)
    {
        if (layout == "native")
        {
            if (WantsGlass) AddHomeShade("glass", scope);
            return;
        }
        _skinHomeLayout = compactCenter ? "compact" : layout;
        scope.OnReset(() =>
        {
            _skinHomeLayout = "native";
            SkinLayoutScope.NativeMargin(HomeProfile, new Thickness(0));
            if (!_closed) UpdateLayoutWidth(ScaledContent.Width);
        });

        if (CenteredHome)
        {
            var profileRow = new RowDefinition { Height = GridLength.Auto };
            BottomDock.RowDefinitions.Add(profileRow);
            scope.OnReset(() => BottomDock.RowDefinitions.Remove(profileRow));
            scope.Set(HomeProfile, Grid.RowProperty, 2);
            scope.Set(HomeProfile, Grid.ColumnProperty, 0);
            scope.Set(HomeProfile, Grid.ColumnSpanProperty, 2);
            scope.Set(ControlPanel, Grid.ColumnSpanProperty, 2);
            foreach (var item in new FrameworkElement[] { ControlPanel, GreetingPanel, RepositoryIdentity, HomeMenu })
                scope.Set(item, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        }

        AddHomeShade(layout, scope);
        UpdateLayoutWidth(ScaledContent.Width);
    }

    // The reading surface belongs to home content and survives a paused background.
    private void AddHomeShade(string layout, SkinLayoutScope scope)
    {
        var shade = HomeShade(layout, _shellPalette.Background);
        var surface = new Border { Background = shade, IsHitTestVisible = false };
        Grid.SetRow(surface, 1);
        HomeForeground.Children.Insert(0, surface);
        scope.OnReset(() => HomeForeground.Children.Remove(surface));
        if (ShellMotion) SkinMotionEffects.FadeInArtwork(surface);
    }

    internal static LinearGradientBrush HomeShade(string layout, Windows.UI.Color background)
    {
        var shade = new LinearGradientBrush { StartPoint = new(0, 0),
            EndPoint = layout == "left" ? new(1, 0) : new(0, 1) };
        void Stop(double offset, byte opacity) => shade.GradientStops.Add(new GradientStop
        {
            Offset = offset, Color = LauncherPalette.WithAlpha(background, opacity)
        });
        if (layout == "glass")
        {
            shade.StartPoint = new(0, 1);
            shade.EndPoint = new(.36, .04);
            Stop(0, 198);
            Stop(.38, 131);
            Stop(.82, 0);
        }
        else if (layout == "left")
        {
            Stop(0, 241);
            Stop(.32, 220);
            Stop(.65, 0);
        }
        else
        {
            Stop(0, 0);
            Stop(.54, 84);
            Stop(1, 30);
        }
        return shade;
    }

    private void ApplySkinHomeControls(string layout, SkinLayoutScope scope)
    {
        if (layout == "native" && !WantsGlass) return;
        // Warning text remains controlled by the launcher. Give it a legible backing even
        // on a white photograph, without letting a theme hide or replace the warning.
        var fill = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background, 240));
        var ink = new SolidColorBrush(_shellPalette.Text);
        var edge = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Text, 118));
        if (WantsGlass)
        {
            ApplySkinButtonSurface(InstallWarningButton, scope);
            scope.Set(InstallWarningButton, Control.BorderBrushProperty, SkinGlass.Edge());
            scope.Set(InstallWarningButton, Control.BorderThicknessProperty, new Thickness(1));
        }
        scope.Set(InstallWarningButton, Control.BackgroundProperty, GlassEnabled
            ? SkinGlass.Brush(LauncherPalette.WithAlpha(_shellPalette.Background, 132)) : fill);
        scope.Set(InstallWarningButton, Control.ForegroundProperty, ink);
        scope.Set(InstallWarningButton, Control.PaddingProperty, new Thickness(7, 0, 7, 0));
        scope.Set(RepositoryPicker, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        foreach (var button in new[] { SavePickerButton, TaskWarningButton, ParamsButton, HomeGraphics, HomeRepository, HomeSaves })
        {
            ApplySkinButtonSurface(button, scope, bevel: layout == "centered");
            scope.Set(button, Control.BackgroundProperty, GlassEnabled && button == ParamsButton
                ? SkinGlass.Brush(_shellPalette.Surface) : fill);
            scope.Set(button, Control.ForegroundProperty, ink);
            scope.Set(button, Control.BorderBrushProperty, edge);
            scope.Set(button, Control.BorderThicknessProperty, new Thickness(1));
        }
        scope.Set(ParamsGlyph, IconElement.ForegroundProperty, ink);
    }
}
