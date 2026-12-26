using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    /// <summary>
    /// Focus order for the general page: interface language selector, dashboard card toggles,
    /// left quick-access rail, tray close behavior, window ratio, remember window bounds,
    /// pre-launch memory cleanup, one-click launch and interface scale.
    /// 顺序必须与 SettingsPane.xaml 中 GeneralSettingsContent 的视觉顺序一致。
    /// </summary>
    private Control[] GeneralSettingsFocusStops()
    {
        Control[] controls = [LanguageSelector,
            SettingsRailToggle, .. SettingsRailPageCheckBoxes(),
            TrayCloseComboBox, WindowRatioComboBox, RememberWindowBoundsToggle,
            MemoryCleanupToggle, OneClickLaunchToggle, UiScaleModeComboBox, UiScaleNumberBox];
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
