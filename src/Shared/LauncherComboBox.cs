using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace LauncherVI;

/// <summary>Keep wheel gestures for scrolling, even when the picker has focus.</summary>
public sealed partial class LauncherComboBox : ComboBox
{
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        // ComboBox's default handler changes the selection. Leave the event
        // unhandled so it can bubble to the surrounding ScrollViewer.
    }
}
