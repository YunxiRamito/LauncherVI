using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Browsing a source must not change the active background.
    private enum BackgroundSource { Launcher, Workshop, Custom }
    private BackgroundSource _backgroundSource;
    private bool _backgroundOpen;
    private double _personalizationOffset;
    private bool IsWallpaperLibraryVisible => _backgroundOpen && _isOpen && !_isClosing &&
        _backgroundSource == BackgroundSource.Workshop && PersonalizationScrollViewer.Visibility == Visibility.Visible;

    private BackgroundSource ActiveSource => _appearance.WallpaperMode switch
    {
        "we" => BackgroundSource.Workshop,
        "custom" => BackgroundSource.Custom,
        _ => BackgroundSource.Launcher
    };

    private void ApplyBackgroundLabels()
    {
        BackgroundSummaryLabel.Text = _text("background");
        LauncherSourceButton.Content = _text("backgroundLauncher");
        WeSourceButton.Content = _text("backgroundWe");
        CustomSourceButton.Content = _text("backgroundCustom");
        MaterialComboBox.PlaceholderText = _text("backgroundChoose");
        RefreshBackgroundSummary();
    }

    private void RefreshBackgroundSummary()
    {
        if (BackgroundSummaryButton is null) return;
        var title = _appearance.WallpaperMode switch
        {
            "custom" => _text("backgroundCustom"),
            "we" => _text("backgroundWe"),
            "material" => _text("appearance" + _appearance.Material),
            _ => _text("backgroundCity")
        };
        if (_appearance.HasWallpaper && !string.IsNullOrWhiteSpace(_appearance.WallpaperTitle))
            title += " · " + _appearance.WallpaperTitle;
        BackgroundSummaryText.Text = title;
        AutomationProperties.SetName(BackgroundSummaryButton, _text("background") + " · " + title);
        if (_backgroundOpen) RefreshBackgroundPage();
    }

    private string BackgroundHeading => NavigationLabel(_selectedIndex) + " / " + _text("background");

    private void RefreshBackgroundPage()
    {
        CategoryHeading.Text = BackgroundHeading;
        void Source(Button tab, StackPanel panel, BackgroundSource source)
        {
            bool active = source == _backgroundSource;
            panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            tab.Background = (Brush)Resources[active ? "AccentSoftBrush" : "SurfaceBrush"];
            tab.Foreground = (Brush)Resources[active ? "OnAccentSoftBrush" : "TextBrush"];
            tab.BorderBrush = (Brush)Resources[active ? "AccentBrush" : "LineBrush"];
            AutomationProperties.SetName(tab, (string)tab.Content);
            AutomationProperties.SetItemStatus(tab, active ? _text("backgroundSelected") : string.Empty);
        }
        Source(LauncherSourceButton, LauncherSourcePanel, BackgroundSource.Launcher);
        Source(WeSourceButton, WeSourcePanel, BackgroundSource.Workshop);
        Source(CustomSourceButton, CustomSourcePanel, BackgroundSource.Custom);
        WallpaperAdjustPanel.Visibility = _appearance.HasWallpaper && _backgroundSource == ActiveSource
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BackgroundSummaryButton_Click(object sender, RoutedEventArgs args)
    {
        EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        ChangeSettingsPage(true, () => ShowBackgroundSource(ActiveSource, focus: true), enteringDetail: true);
    }

    private void BackgroundSource_Click(object sender, RoutedEventArgs args)
    {
        var source = ReferenceEquals(sender, WeSourceButton) ? BackgroundSource.Workshop :
            ReferenceEquals(sender, CustomSourceButton) ? BackgroundSource.Custom : BackgroundSource.Launcher;
        if (source != _backgroundSource)
            ChangeSettingsPage(true, () => ShowBackgroundSource(source, focus: true),
                enteringDetail: (int)source > (int)_backgroundSource);
    }

    private void ShowBackgroundSource(BackgroundSource source, bool focus)
    {
        if (!_backgroundOpen) _personalizationOffset = PersonalizationScrollViewer.VerticalOffset;
        if (!_backgroundOpen || source != _backgroundSource)
            SetWallpaperStatus(string.Empty);
        _backgroundOpen = true;
        _backgroundSource = source;
        PersonalizationMainPanel.Visibility = Visibility.Collapsed;
        BackgroundDetailPanel.Visibility = Visibility.Visible;
        RefreshBackgroundPage();
        if (IsWallpaperLibraryVisible) EnterWallpaperLibrary();
        PersonalizationScrollViewer.UpdateLayout();
        PersonalizationScrollViewer.ChangeView(null, 0, null, true);
        if (focus)
            FocusControl(source == BackgroundSource.Workshop ? WeSourceButton :
                source == BackgroundSource.Custom ? CustomSourceButton : LauncherSourceButton);
    }

    private void CloseBackgroundPage(bool returnFocus = false)
    {
        if (!_backgroundOpen) return;
        _backgroundOpen = false;
        BackgroundDetailPanel.Visibility = Visibility.Collapsed;
        PersonalizationMainPanel.Visibility = Visibility.Visible;
        CategoryHeading.Text = NavigationLabel(_selectedIndex);
        if (!returnFocus) return;
        PersonalizationScrollViewer.UpdateLayout();
        PersonalizationScrollViewer.ChangeView(null, _personalizationOffset, null, true);
        FocusControl(BackgroundSummaryButton);
    }

    private void MaterialComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || GetTag(MaterialComboBox) is not string tag) return;
        bool city = tag == "city";
        var material = _appearance.Material;
        if (!city && !Enum.TryParse(tag, true, out material)) return;
        Commit(_appearance with
        {
            WallpaperMode = city ? "none" : "material", Material = material,
            WallpaperSource = null, WallpaperKind = null, WallpaperTitle = null,
            AccentMode = "wallpaper", LauncherAccentId = null
        });
    }
}
