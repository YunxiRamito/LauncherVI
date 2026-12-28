using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // The general page shares its visual order with the controls registered in SettingsPane.
    private Control[] GeneralSettingsFocusStops() => _generalAppearanceFields
        .Where(control => control.IsEnabled && control.Visibility == Visibility.Visible)
        .Where(control => control != SettingsRailEditButton || SettingsRailPagesContainer.Visibility == Visibility.Visible)
        .Where(control => control.Parent != SettingsRailPagesGrid || SettingsRailPagesGrid.Visibility == Visibility.Visible)
        .ToArray();

    private static Control? FindGeneralHorizontalStop(Control focused, int direction) => null;

    private static Control? FindSettingsFocusStop(object? focused, IEnumerable<Control> stops)
    {
        var controls = stops as IReadOnlyCollection<Control> ?? stops.ToArray();
        for (var element = focused as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is Control control && controls.Contains(control))
                return control;
        return null;
    }
}
