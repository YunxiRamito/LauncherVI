using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private SkinLayoutScope? _pluginWidgetSkin;

    internal void SetPluginSkin(string style, double? cornerRadius)
    {
        if (PluginsControl.UpdatePluginSkin(style, cornerRadius)) ApplyPluginWidgetSkin();
    }

    private void ApplyPluginWidgetSkin()
    {
        _pluginWidgetSkin?.Dispose();
        _pluginWidgetSkin = PluginsControl.BeginPluginSkin(WidgetsSettingsContent);
        if (_pluginWidgetSkin is not { } scope) return;
        foreach (var card in new[] { WidgetsLayoutCard, BuiltInWidgetsCard, PluginWidgetsCard })
            PluginsControl.StylePluginCard(card, scope);
        foreach (var row in PluginWidgetsList.Children.OfType<Border>())
            PluginsControl.StylePluginCard(row, scope, nested: true);
        foreach (var control in new Control[] { WidgetsLockLayoutToggle, WidgetsResetLayoutButton, WidgetDanmakuToggle,
                     WidgetDanmakuSettingsButton, WidgetPlayabilityToggle, WidgetFpsToggle, WidgetGpuOverrideBox })
            PluginsControl.StylePluginControl(control, scope);
        foreach (var toggle in _pluginWidgetToggles) PluginsControl.StylePluginControl(toggle, scope);
    }
}

public sealed partial class PluginsPane
{
    private (string Style, double? Radius) _pluginSkin = ("native", null);
    private SkinLayoutScope? _pluginPageSkin;
    private event Action? EditorSkinChanged;
    private readonly SolidColorBrush _panelFill = new(), _fieldFill = new(), _hoverFill = new(), _pressFill = new();
    private readonly SolidColorBrush _switchFill = new(), _switchInk = new();

    internal bool UpdatePluginSkin(string style, double? radius)
    {
        if (_accessibility.HighContrast) (style, radius) = ("native", null);
        if (_pluginSkin == (style, radius)) return false;
        _pluginSkin = (style, radius);
        UpdatePluginSkinColors();
        ApplyPluginPageSkin();
        EditorSkinChanged?.Invoke();
        return true;
    }

    private void UpdatePluginSkinColors()
    {
        if (_pluginSkin.Style == "native") return;
        var card = _cardBrush.Color;
        _panelFill.Color = _pluginSkin.Style == "glass" ? LauncherPalette.WithAlpha(card, 222) : card;
        _fieldFill.Color = LauncherPalette.Mix(card, _textBrush.Color, _pluginSkin.Style == "bevel" ? .10 : .055);
        _hoverFill.Color = LauncherPalette.Mix(card, _accentBrush.Color, .13);
        _pressFill.Color = LauncherPalette.Mix(card, _accentBrush.Color, .21);
        _switchFill.Color = DialogTheme.ControlAccent;
        _switchInk.Color = DialogTheme.OnAccent;
    }

    private void ApplyPluginPageSkin()
    {
        _pluginPageSkin?.Dispose();
        _pluginPageSkin = BeginPluginSkin(this);
        if (_pluginPageSkin is not { } scope) return;
        StylePluginCard(PluginListFrame, scope);
        StylePluginCard(PermissionsCard, scope);
        foreach (var control in new Control[] { InstallButton, BrowsePluginsButton, OpenFolderButton, PolicyToggle,
                     AllowModsToggle, AllowThemeToggle, AllowStorageToggle })
            StylePluginControl(control, scope);
        foreach (var control in _focusStops) StylePluginControl(control, scope);
    }

    // Flyouts and the danmaku editor live outside the page. Keep only live
    // editors subscribed and leave their text, selection and focus untouched.
    private void TrackPluginEditor(StackPanel editor)
    {
        SkinLayoutScope? previous = null;
        (string Style, double? Radius)? applied = null;
        void Paint()
        {
            if (applied is { } current && current == _pluginSkin) return;
            applied = _pluginSkin;
            previous?.Dispose();
            previous = BeginPluginSkin(editor);
            if (previous is not { } scope) return;
            foreach (var item in editor.Children)
            {
                if (item is Button action) StylePluginControl(action, scope);
                if (item is StackPanel row)
                    foreach (var field in row.Children.OfType<Control>()) StylePluginControl(field, scope);
            }
        }
        // Populate template resources before the first measure. A queued
        // dialog can still load after a change of theme.
        Paint();
        editor.Loaded += (_, _) =>
        {
            EditorSkinChanged -= Paint;
            EditorSkinChanged += Paint;
            Paint();
        };
        editor.Unloaded += (_, _) =>
        {
            EditorSkinChanged -= Paint;
            previous?.Dispose();
            previous = null;
            applied = null;
        };
    }

    // Set state brushes once per owned surface. Native templates keep their
    // input behavior, disabled states and animations. Confirmation dialogs are
    // separate roots and never receive this dictionary.
    internal SkinLayoutScope? BeginPluginSkin(FrameworkElement root)
    {
        if (_pluginSkin == ("native", null)) return null;
        var scope = new SkinLayoutScope();
        if (_pluginSkin.Style == "native") return scope;
        // WinUI can return an inherited or null value for a missing local entry.
        // Reassigning that value during Loaded invalidates the resource dictionary.
        // Mount a private layer instead, leaving every existing resource untouched.
        var resources = new ResourceDictionary();
        void Set(string key, Brush value) => resources[key] = value;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            Set("ToggleSwitchFillOn" + state, _switchFill);
            Set("ToggleSwitchStrokeOn" + state, _switchFill);
            Set("ToggleSwitchKnobFillOn" + state, _switchInk);
            Set("ToggleSwitchKnobFillOff" + state, _mutedBrush);
        }
        foreach (string prefix in new[] { "Button", "ComboBox", "TextControl" })
        {
            Set(prefix + "BackgroundPointerOver", _hoverFill);
            Set(prefix + "BorderBrushPointerOver", _accentBrush);
            Set(prefix + "ForegroundPointerOver", _textBrush);
            if (prefix == "TextControl") continue;
            Set(prefix + "BackgroundPressed", _pressFill);
            Set(prefix + "BorderBrushPressed", _accentBrush);
            Set(prefix + "ForegroundPressed", _textBrush);
        }
        Set("TextControlBackgroundFocused", _cardBrush);
        Set("TextControlForegroundFocused", _textBrush);
        Set("TextControlBorderBrushFocused", _accentBrush);
        var layers = root.Resources.MergedDictionaries;
        layers.Add(resources);
        scope.OnReset(() => layers.Remove(resources));
        return scope;
    }

    private void PluginCorners(DependencyObject target, DependencyProperty property, SkinLayoutScope scope)
    {
        double? radius = _pluginSkin.Radius ?? (_pluginSkin.Style is "flat" or "bevel" ? 0d : null);
        if (radius is null) return;
        LauncherCornerStyle.SetSkinOverride(target, radius);
        scope.OnReset(() => LauncherCornerStyle.SetSkinOverride(target, null));
        scope.Set(target, property, new CornerRadius(radius.Value));
    }

    internal void StylePluginCard(Border card, SkinLayoutScope scope, bool nested = false)
    {
        PluginCorners(card, Border.CornerRadiusProperty, scope);
        if (_pluginSkin.Style == "native") return;
        if (!nested) scope.Set(card, Border.BackgroundProperty, _panelFill);
        scope.Set(card, Border.BorderBrushProperty, _lineBrush);
        scope.Set(card, Border.BorderThicknessProperty, nested || _pluginSkin.Style == "flat"
            ? new Thickness(0, 0, 0, 1) : new Thickness(1, 1, 1, _pluginSkin.Style == "bevel" ? 3 : 1));
    }

    internal void StylePluginControl(Control control, SkinLayoutScope scope)
    {
        // The native switch owns its moving knob and track geometry.
        if (control is not ToggleSwitch) PluginCorners(control, Control.CornerRadiusProperty, scope);
        if (_pluginSkin.Style == "native") return;
        scope.Set(control, Control.FocusVisualPrimaryBrushProperty, _accentBrush);
        scope.Set(control, Control.FocusVisualSecondaryBrushProperty, _cardBrush);
        if (control is ToggleSwitch || control == PolicyToggle) return;
        bool emphasis = control is Button && (control.Background == _softBrush || control.Foreground == _accentBrush);
        if (!emphasis)
        {
            scope.Set(control, Control.BackgroundProperty, _fieldFill);
            scope.Set(control, Control.ForegroundProperty, _textBrush);
        }
        scope.Set(control, Control.BorderBrushProperty, emphasis ? _accentBrush : _lineBrush);
        scope.Set(control, Control.BorderThicknessProperty, _pluginSkin.Style switch
        {
            "bevel" => new Thickness(1, 1, 1, 3),
            "flat" => new Thickness(0, 0, 0, 1),
            _ => new Thickness(1)
        });
    }
}
