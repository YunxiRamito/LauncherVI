using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

// ContentDialog is hosted in its own popup. Point the template resources at the
// pane's mutable brushes, so changing the launcher accent also updates open controls.
internal static class AiDialogPalette
{
    internal static void Apply(ContentDialog dialog, ResourceDictionary palette, bool drawer, bool highContrast,
        ElementTheme theme)
    {
        dialog.RequestedTheme = theme;
        if (highContrast) return;

        SolidColorBrush Color(string key) => (SolidColorBrush)palette[(drawer ? "Ai" : "Pane") + key + "Brush"];
        var surface = Color("Surface");
        var line = Color("Line");
        var text = Color("Text");
        var accent = Color(drawer ? "AccentStrong" : "Accent");
        var onAccent = drawer ? Color("AccentText") : new SolidColorBrush(LauncherDialogTheme.ContrastOn(accent.Color));
        var soft = Color("AccentSoft");
        var onSoft = Color("OnAccentSoft");
        dialog.Background = surface;
        dialog.Foreground = text;
        dialog.BorderBrush = line;
        dialog.BorderThickness = new Thickness(1);
        dialog.CornerRadius = new CornerRadius(LauncherDialogTheme.RoundedFromResources() ? 10 : 0);
        if (dialog.Title is string title)
            dialog.Title = new TextBlock
            {
                Text = title, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = drawer ? Color("Title") : text, TextWrapping = TextWrapping.Wrap
            };

        var r = dialog.Resources;
        r["ContentDialogBackground"] = surface;
        r["ContentDialogTopOverlay"] = Color("Card");
        r["ContentDialogContentForegroundBrush"] = text;
        r["ContentDialogBorderBrush"] = line;
        r["ContentDialogSeparatorBorderBrush"] = line;
        r["TextFillColorPrimaryBrush"] = text;
        r["TextFillColorSecondaryBrush"] = Color("Muted");
        r["TextControlBorderBrushFocused"] = accent;
        r["TextControlSelectionHighlightColor"] = accent;
        r["ComboBoxItemPillFillBrush"] = accent;
        r["ComboBoxItemBackgroundSelected"] = soft;
        r["ComboBoxItemForegroundSelected"] = onSoft;
        r["ComboBoxDropDownBackground"] = surface;
        r["ComboBoxDropDownBorderBrush"] = line;
        r["ButtonBackgroundPointerOver"] = soft;
        r["ButtonForegroundPointerOver"] = onSoft;
        r["ButtonForeground"] = text;
        r["ButtonBorderBrush"] = line;
        foreach (string state in new[] { "", "PointerOver", "Pressed" })
        {
            r["AccentButtonBackground" + state] = accent;
            r["AccentButtonForeground" + state] = onAccent;
            r["ToggleSwitchFillOn" + state] = accent;
            r["ToggleSwitchStrokeOn" + state] = accent;
            r["ToggleSwitchKnobFillOn" + state] = onAccent;
            r["CheckBoxCheckBackgroundFillChecked" + state] = accent;
            r["CheckBoxCheckBackgroundStrokeChecked" + state] = accent;
            r["CheckBoxCheckGlyphForegroundChecked" + state] = onAccent;
        }
    }
}

public sealed partial class AiChatDrawerPane
{
    private ElementTheme _dialogTheme = ElementTheme.Default;
    private ContentDialog? _visibleAiDialog;

    private async Task<ContentDialogResult> ShowAiDialogAsync(ContentDialog dialog)
    {
        if (_visibleAiDialog is not null) return ContentDialogResult.None;
        AiDialogPalette.Apply(dialog, Resources, true, _highContrast, _dialogTheme);
        _visibleAiDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { _visibleAiDialog = null; }
    }
}
