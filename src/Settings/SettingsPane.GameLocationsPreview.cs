using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    /// <summary>
    /// Focus order for the general page: interface language selector, left quick-access rail,
    /// window ratio, remember window bounds, interface scale, tray close behavior,
    /// pre-launch memory cleanup, and one-click launch.
    /// 顺序必须与 SettingsPane.xaml 中 GeneralSettingsContent 的视觉顺序一致。
    /// </summary>
    private Control[] GeneralSettingsFocusStops()
    {
        var controls = new List<Control> { LanguageSelector, SettingsRailToggle };
        if (SettingsRailPagesContainer.Visibility == Visibility.Visible)
        {
            controls.Add(SettingsRailEditButton);
            if (SettingsRailPagesGrid.Visibility == Visibility.Visible)
                controls.AddRange(SettingsRailPageCheckBoxes());
        }
        controls.AddRange([WindowRatioComboBox, RememberWindowBoundsToggle, UiScaleModeComboBox, UiScaleNumberBox,
            TrayCloseComboBox, MemoryCleanupToggle, OneClickLaunchToggle]);
        return controls.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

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
