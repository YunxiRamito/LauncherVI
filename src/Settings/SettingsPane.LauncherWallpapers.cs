using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private sealed record LauncherWallpaperTile(AppearanceMaterial Material, Button Button, TextBlock Label,
        Grid Preview, Border Sample, Border Check);

    private readonly List<LauncherWallpaperTile> _launcherWallpaperTiles = [];

    private void UpdateLauncherWallpaperTiles()
    {
        if (_launcherWallpaperTiles.Count == 0)
        {
            foreach (var material in new[] { AppearanceMaterial.Mica, AppearanceMaterial.MicaAlt,
                         AppearanceMaterial.AcrylicThin, AppearanceMaterial.AcrylicBase, AppearanceMaterial.Solid })
            {
                var tile = CreateLauncherWallpaperTile(material);
                _launcherWallpaperTiles.Add(tile);
                LauncherWallpaperTiles.Children.Add(tile.Button);
            }
            LauncherWallpaperTiles.SizeChanged += (_, args) => ArrangeLauncherWallpaperTiles(args.NewSize.Width);
            ArrangeLauncherWallpaperTiles(LauncherWallpaperTiles.ActualWidth);
        }

        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        bool speed = _appearance.MotionEffects == AppearanceMotionEffects.Speed;
        foreach (var tile in _launcherWallpaperTiles)
        {
            bool selected = !_appearance.HasWallpaper && _appearance.EffectiveMaterial == tile.Material;
            tile.Button.IsEnabled = !speed || tile.Material == AppearanceMaterial.Solid;
            tile.Button.Background = (Brush)Resources[selected ? "AccentSoftBrush" : "SurfaceBrush"];
            tile.Label.Foreground = (Brush)Resources[!tile.Button.IsEnabled ? "MutedBrush" :
                selected ? "OnAccentSoftBrush" : "TextBrush"];
            tile.Preview.Opacity = tile.Button.IsEnabled || _highContrast ? 1 : 0.45;
            tile.Label.Text = _text("appearance" + tile.Material);
            tile.Check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(tile.Button, tile.Label.Text);
            AutomationProperties.SetHelpText(tile.Button, _text("backgroundUseLauncher"));
            AutomationProperties.SetItemStatus(tile.Button, selected ? _text("updatesSelected") : string.Empty);
            LauncherCornerStyle.Apply(tile.Button, Control.CornerRadiusProperty, new CornerRadius(6), rounded);
            LauncherCornerStyle.Apply(tile.Preview, Grid.CornerRadiusProperty, new CornerRadius(4), rounded);
            LauncherCornerStyle.Apply(tile.Sample, Border.CornerRadiusProperty, new CornerRadius(4), rounded);
            LauncherCornerStyle.Apply(tile.Check, Border.CornerRadiusProperty, new CornerRadius(4), rounded);
            UpdateLauncherMaterialSample(tile);
        }
    }

    private IEnumerable<Control> LauncherWallpaperFocusStops() =>
        _launcherWallpaperTiles.Where(tile => tile.Button.IsEnabled).Select(tile => tile.Button);

    private void ArrangeLauncherWallpaperTiles(double width)
    {
        int columns = width >= 476 ? 3 : 2;
        if (LauncherWallpaperTiles.ColumnDefinitions.Count == columns)
            return;
        LauncherWallpaperTiles.ColumnDefinitions.Clear();
        LauncherWallpaperTiles.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            LauncherWallpaperTiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < _launcherWallpaperTiles.Count; i++)
        {
            if (i % columns == 0)
                LauncherWallpaperTiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_launcherWallpaperTiles[i].Button, i / columns);
            Grid.SetColumn(_launcherWallpaperTiles[i].Button, i % columns);
        }
    }

    private LauncherWallpaperTile CreateLauncherWallpaperTile(AppearanceMaterial material)
    {
        var preview = new Grid { Height = 68 };
        var sample = new Border
        {
            Margin = new Thickness(14, 13, 14, 13),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Resources["LineBrush"],
        };
        var check = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(5),
            Padding = new Thickness(4),
            Background = (Brush)ContentArea.Resources["DetailAccent"],
            Child = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Glyph = "\uE73E", FontSize = 12,
                Foreground = (Brush)ContentArea.Resources["DetailOnAccent"],
            },
        };
        preview.Children.Add(sample);
        preview.Children.Add(check);
        var label = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 0) };
        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(preview);
        content.Children.Add(label);
        var button = new Button
        {
            Content = content, MinWidth = 0, Padding = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top,
            BorderBrush = (Brush)Resources["LineBrush"], BorderThickness = new Thickness(1),
        };
        AutomationProperties.SetAutomationId(button, "LauncherWallpaper_" + material);
        button.Click += (_, _) =>
        {
            if (_backgroundPageOpen && _backgroundSource == BackgroundSource.Launcher && button.IsEnabled &&
                (_appearance.HasWallpaper || _appearance.Material != material))
                ApplyLauncherWallpaper(material);
        };
        _focusFrost.Attach(button);
        if (!_reduceMotion)
            LauncherButtonMotion.AttachFade(button);
        return new LauncherWallpaperTile(material, button, label, preview, sample, check);
    }

    // Simulate the material over a shared palette swatch. No live acrylic or additional backdrop controllers.
    private void UpdateLauncherMaterialSample(LauncherWallpaperTile tile)
    {
        var surface = (SolidColorBrush)Resources["SurfaceBrush"];
        var accent = (SolidColorBrush)Resources["AccentBrush"];
        if (_highContrast || tile.Material == AppearanceMaterial.Solid)
        {
            tile.Preview.Background = (Brush)Resources["CardBrush"];
            tile.Sample.Background = surface;
            return;
        }

        if (tile.Preview.Background is not LinearGradientBrush gradient)
        {
            gradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            foreach (double offset in new[] { 0d, 0.52, 1d })
                gradient.GradientStops.Add(new GradientStop { Offset = offset });
            tile.Preview.Background = gradient;
            tile.Sample.Background = new SolidColorBrush();
        }
        gradient.GradientStops[0].Color = accent.Color;
        gradient.GradientStops[1].Color = ((SolidColorBrush)Resources["AccentSoftBrush"]).Color;
        gradient.GradientStops[2].Color = ((SolidColorBrush)Resources["MutedBrush"]).Color;
        var tint = tile.Material switch
        {
            AppearanceMaterial.Mica => LauncherPalette.Mix(surface.Color, accent.Color, 0.08),
            AppearanceMaterial.MicaAlt => LauncherPalette.Mix(surface.Color, accent.Color, 0.24),
            AppearanceMaterial.AcrylicThin => LauncherPalette.WithAlpha(surface.Color, 86),
            _ => LauncherPalette.WithAlpha(surface.Color, 178),
        };
        ((SolidColorBrush)tile.Sample.Background).Color = tint;
    }
}
