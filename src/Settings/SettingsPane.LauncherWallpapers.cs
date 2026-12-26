using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private sealed record LauncherWallpaperTile(AppearanceMaterial? Material, Button Button, TextBlock Label,
        Grid Preview, Viewbox Desktop, Border Sample, Border Check, RepositoryHorizon? City);

    private readonly List<LauncherWallpaperTile> _launcherWallpaperTiles = [];

    private static readonly AppearanceMaterial?[] LauncherMaterials =
        [null, AppearanceMaterial.Mica, AppearanceMaterial.MicaAlt, AppearanceMaterial.AcrylicThin,
            AppearanceMaterial.AcrylicBase, AppearanceMaterial.Solid];

    private string LauncherMaterialName(AppearanceMaterial? material) =>
        _text(material is null ? "backgroundCity" : "appearance" + material);

    private void UpdateLauncherWallpaperTiles()
    {
        if (_launcherWallpaperTiles.Count == 0)
        {
            foreach (var material in LauncherMaterials)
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
            bool selected = !_appearance.HasWallpaper &&
                (speed ? tile.Material == AppearanceMaterial.Solid : tile.Material == ActiveLauncherMaterial);
            tile.Button.IsEnabled = !speed || tile.Material == AppearanceMaterial.Solid;
            tile.Button.Background = (Brush)Resources["TransparentBrush"];
            tile.Button.BorderBrush = (Brush)Resources[selected ? "AccentBrush" : "LineBrush"];
            tile.Button.BorderThickness = new Thickness(selected ? 2 : 1);
            tile.Button.Padding = new Thickness(selected ? 4 : 5);
            tile.Label.Foreground = (Brush)Resources[!tile.Button.IsEnabled ? "MutedBrush" :
                "TextBrush"];
            tile.Preview.Opacity = tile.Button.IsEnabled || _highContrast ? 1 : 0.45;
            tile.Label.Text = LauncherMaterialName(tile.Material);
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

    private double ThreeColumnWallpaperWidth => 3 * 176 + 2 * LauncherWallpaperTiles.ColumnSpacing;

    private void ArrangeLauncherWallpaperTiles(double width)
    {
        int columns = width >= ThreeColumnWallpaperWidth ? 3 : 2;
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

    private LauncherWallpaperTile CreateLauncherWallpaperTile(AppearanceMaterial? material)
    {
        // The 160 × 90 desktop sets the height from the available width.
        var preview = new Grid();
        var desktop = (Viewbox)((DataTemplate)Resources["MaterialDesktop"]).LoadContent();
        var sample = (Border)((DataTemplate)Resources["MaterialWindow"]).LoadContent();
        RepositoryHorizon? city = null;
        if (material is null && sample.Child is Grid miniWindow)
        {
            // Keep the horizon's own 1440 × 840 canvas out of the tile's desired size.
            city = new RepositoryHorizon();
            var scene = new Canvas { Children = { city } };
            scene.SizeChanged += (_, args) =>
            {
                city.Width = args.NewSize.Width;
                city.Height = args.NewSize.Height;
            };
            Grid.SetColumnSpan(scene, 2);
            miniWindow.Children.Insert(0, scene);
        }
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
        preview.Children.Add(desktop);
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
        AutomationProperties.SetAutomationId(button, "LauncherWallpaper_" + (material?.ToString() ?? "City"));
        button.Click += (_, _) =>
        {
            if (BackgroundDialogOpen && _backgroundSource == BackgroundSource.Launcher && button.IsEnabled &&
                (_appearance.HasWallpaper || ActiveLauncherMaterial != material))
                ApplyLauncherWallpaper(material);
        };
        _focusFrost.Attach(button);
        if (!_reduceMotion)
            LauncherButtonMotion.AttachFade(button);
        return new LauncherWallpaperTile(material, button, label, preview, desktop, sample, check, city);
    }

    // Illustrative swatches only. Never create extra system backdrops or live acrylic brushes.
    private void UpdateLauncherMaterialSample(LauncherWallpaperTile tile)
    {
        tile.Desktop.Opacity = _highContrast ? 0 : 1;
        if (tile.City is not null) tile.City.Opacity = tile.Desktop.Opacity;
        tile.Preview.Background = (Brush)Resources["CardBrush"];
        if (_highContrast)
        {
            tile.Sample.Background = (Brush)Resources["SurfaceBrush"];
            tile.Sample.BorderBrush = (Brush)Resources["TextBrush"];
            return;
        }

        if (tile.City is { } city)
        {
            var light = _appearance.Theme == AppearanceTheme.Light;
            if (!Equals(city.Tag, light))
            {
                city.PaintCity(_appearance.Theme);
                city.Tag = light;
            }
        }
        var surface = LauncherPalette.WithAlpha(((SolidColorBrush)Resources["SurfaceBrush"]).Color, 255);
        var sky = Color.FromArgb(255, 116, 128, 208);
        var sunset = Color.FromArgb(255, 190, 128, 178);
        tile.Sample.BorderBrush = new SolidColorBrush(Color.FromArgb(112, 255, 255, 255));
        tile.Sample.Background = tile.Material switch
        {
            AppearanceMaterial.Mica => MicaSample(surface, sky, 0.24),
            AppearanceMaterial.MicaAlt => MicaSample(surface, sunset, 0.44),
            AppearanceMaterial.AcrylicThin => new SolidColorBrush(LauncherPalette.WithAlpha(surface, 78)),
            AppearanceMaterial.AcrylicBase => new SolidColorBrush(LauncherPalette.WithAlpha(surface, 168)),
            _ => new SolidColorBrush(surface),
        };

        static LinearGradientBrush MicaSample(Color surface, Color tint, double amount) => new()
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(0.85, 1),
            GradientStops =
            {
                new GradientStop { Offset = 0, Color = LauncherPalette.Mix(surface, tint, amount) },
                new GradientStop { Offset = 1, Color = LauncherPalette.Mix(surface, tint, amount * 0.35) },
            },
        };
    }
}
