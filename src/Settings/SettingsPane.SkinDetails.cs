using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private TextBlock? ScaleUnitLabel => ScaleValuePanel.Children.OfType<TextBlock>().FirstOrDefault();

    // Row labels and hints have explicit XAML brushes. Forward the author's ink to
    // these parts only, keeping the controls and their disabled states independent.
    private static SkinLayoutSlot DetailSlot(FrameworkElement face, TextBlock label, TextBlock? hint) =>
        new(face, face, Label: label, ApplyInk: (scope, ink) =>
        {
            if (hint != null) scope.Set(hint, TextBlock.ForegroundProperty, ink);
            if (face is Button button) SummaryChevron(button, scope, ink);
        });

    private static void SummaryChevron(Button button, SkinLayoutScope scope, Brush ink)
    {
        if (button.Content is Grid grid)
            foreach (var chevron in grid.Children.OfType<FontIcon>())
                scope.Set(chevron, IconElement.ForegroundProperty, ink);
    }

    internal void ApplySkinDetails(string preset, SkinLayoutScope scope)
    {
        if (!_isOpen || _highContrast || _selectedIndex >= _categories.Length || !IsSettingsDetail ||
            preset is not ("tiles" or "list")) return;
        var selected = _categories[_selectedIndex];
        if (selected != GeneralButton && selected != PersonalizationButton) return;

        bool list = preset == "list";
        var colors = SkinSettingsColors(list);
        var stroke = list ? new Thickness(0, 0, 0, 1) : new Thickness(1, 1, 1, 2);
        var fieldFill = Brush(LauncherPalette.Mix(colors.Surface.Color, colors.Hover.Color, .4));

        if (selected == PersonalizationButton)
        {
            Summary(BackgroundSummaryButton, BackgroundSummaryLabel, BackgroundSummaryText);
            Row(ThemeCard, ThemeComboBox, ThemeLabel, ThemeLockHint);
            Row(WindowStyleCard, WindowStyleComboBox, WindowStyleLabel, WindowStyleLockHint);
            Summary(AnimationSummaryButton, AnimationSummaryLabel, AnimationSummaryText);
            Row(ThemeKeySoundCard, ThemeKeySoundComboBox, ThemeKeySoundLabel, ThemeSoundDescription);
        }
        else
        {
            Row(LanguageCard, LanguageSelector, LanguageLabel, LanguageDescription);
            Row(SettingsRailCard, SettingsRailToggle, SettingsRailLabel, SettingsRailDescription);
            Row(WindowRatioCard, WindowRatioComboBox, WindowRatioLabel);
            Row(RememberWindowBoundsCard, RememberWindowBoundsToggle, RememberWindowBoundsLabel, RememberWindowBoundsDescription);
            Row(ScaleCard, UiScaleModeComboBox, ScaleLabel, ScaleUnitLabel);
            Row(TrayBehaviorCard, TrayCloseComboBox, TrayCloseLabel);
            Row(MemoryCleanupCard, MemoryCleanupToggle, MemoryCleanupLabel, MemoryCleanupDescription);
            Row(OneClickLaunchCard, OneClickLaunchToggle, OneClickLaunchLabel, OneClickLaunchDescription);
            FocusColors(UiScaleNumberBox);
            FocusColors(SettingsRailEditButton);
            scope.Set(SettingsRailPagesHeading, TextBlock.ForegroundProperty, colors.Text);
            scope.Set(SettingsRailEditChevron, IconElement.ForegroundProperty, colors.Accent);
        }

        void Row(Border row, Control field, TextBlock label, TextBlock? description = null)
        {
            scope.Set(row, Border.BackgroundProperty, colors.Surface);
            scope.Set(row, Border.BorderBrushProperty, colors.Edge);
            scope.Set(row, Border.BorderThicknessProperty, stroke);
            // The responsive layout owns the border's vertical padding and stacks the
            // field below its label on narrow windows. Only inset the inner content.
            if (row.Child is FrameworkElement body)
                scope.Set(body, FrameworkElement.MarginProperty, new Thickness(11, 0, 8, 0));
            scope.Set(label, TextBlock.ForegroundProperty, colors.Text);
            if (description != null) scope.Set(description, TextBlock.ForegroundProperty, colors.Secondary);
            FocusColors(field);
            if (field is ComboBox) Surface(field, "ComboBox", fieldFill);
        }

        void Summary(Button button, TextBlock label, TextBlock description)
        {
            FocusColors(button);
            Surface(button, "Button", colors.Surface);
            scope.Set(button, Control.PaddingProperty, new Thickness(12, 10, 12, 10));
            scope.Set(label, TextBlock.ForegroundProperty, colors.Text);
            scope.Set(description, TextBlock.ForegroundProperty, colors.Secondary);
            SummaryChevron(button, scope, colors.Accent);
        }

        void FocusColors(Control control)
        {
            scope.Set(control, Control.FocusVisualPrimaryBrushProperty, colors.Accent);
            scope.Set(control, Control.FocusVisualSecondaryBrushProperty, colors.Surface);
        }

        void Surface(Control control, string prefix, SolidColorBrush fill)
        {
            LauncherCornerStyle.SetSkinOverride(control, 0);
            scope.OnReset(() => LauncherCornerStyle.SetSkinOverride(control, null));
            scope.Set(control, Control.CornerRadiusProperty, new CornerRadius(0));
            scope.Set(control, Control.BackgroundProperty, fill);
            scope.Set(control, Control.ForegroundProperty, colors.Text);
            scope.Set(control, Control.BorderBrushProperty, colors.Edge);
            scope.Set(control, Control.BorderThicknessProperty, stroke);

            // Let WinUI own pointer, keyboard, disabled and popup behavior. Some controls
            // have local state brushes, others inherit them. Restore each case exactly.
            var states = control.Resources;
            void State(string suffix, SolidColorBrush brush)
            {
                string key = prefix + suffix;
                bool local = states.TryGetValue(key, out var previous);
                states[key] = brush;
                scope.OnReset(() =>
                {
                    if (!states.TryGetValue(key, out var current) || !Equals(current, brush)) return;
                    if (local) states[key] = previous;
                    else states.Remove(key);
                });
            }
            State("BackgroundPointerOver", colors.Hover);
            State("BackgroundPressed", colors.Pressed);
            State("ForegroundPointerOver", colors.Text);
            State("ForegroundPressed", colors.Text);
            State("BorderBrushPointerOver", colors.Accent);
            State("BorderBrushPressed", colors.Accent);
        }
    }
}
