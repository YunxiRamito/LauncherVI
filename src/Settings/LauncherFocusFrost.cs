using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Replaces WinUI's thick rectangular keyboard focus border with a whole-button
/// frosted-glass Acrylic blur highlight (falling back to system focus visuals in High Contrast).
/// </summary>
internal sealed class LauncherFocusFrost
{
    private sealed class FrostEntry
    {
        public required Button Button { get; init; }
        public required Grid Wrapper { get; init; }
        public required ContentPresenter ContentHost { get; init; }
        public required Border FrostLayer { get; init; }
        public required SolidColorBrush FrostTint { get; init; }
        public required SolidColorBrush FrostBorderBrush { get; init; }
        public required bool IsPrimaryAccent { get; init; }
        public SolidColorBrush? FocusBorderBrush { get; set; }
        public Brush? OriginalBorderBrush { get; set; }
        public bool HasLocalOriginalBorderBrush { get; set; }
        public long ContentCallbackToken { get; set; }
        public long CornerRadiusCallbackToken { get; set; }
        public long BorderThicknessCallbackToken { get; set; }
        public bool IsRewrapping { get; set; }
        public Storyboard? OpacityStoryboard { get; set; }
        public bool IsKeyboardFocused { get; set; }
        public bool IsPinnedHighlight { get; set; }
        public bool IsActive => IsKeyboardFocused || IsPinnedHighlight;
    }

    private readonly List<FrostEntry> _entries = new();
    private readonly ConditionalWeakTable<Button, FrostEntry> _lookup = new();
    private LauncherPalette _palette;
    private bool _hasPalette;
    private bool _highContrast;
    private bool _reduceMotion;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;

    private static bool HasLocalOrStyledValue(FrameworkElement element, DependencyProperty property)
    {
        if (element.ReadLocalValue(property) != DependencyProperty.UnsetValue)
            return true;

        for (var style = element.Style; style is not null; style = style.BasedOn)
        {
            foreach (var setterBase in style.Setters)
            {
                if (setterBase is Setter setter && ReferenceEquals(setter.Property, property))
                    return true;
            }
        }
        return false;
    }

    private static bool HasBorder(Thickness border) =>
        border.Left > 0 || border.Top > 0 || border.Right > 0 || border.Bottom > 0;

    /// <summary>
    /// Computes the concentric inner corner radius for a FrostLayer laid out inside a Button's
    /// ContentPresenter border (<c>R_inner = max(0, R_outer - BorderThickness)</c>) so the frosted
    /// fill stays flush against the button border at every corner with no gap or corner clipping.
    /// </summary>
    internal static CornerRadius InnerCornerRadius(CornerRadius outer, Thickness border) => new(
        Math.Max(0, outer.TopLeft - Math.Max(border.Left, border.Top)),
        Math.Max(0, outer.TopRight - Math.Max(border.Right, border.Top)),
        Math.Max(0, outer.BottomRight - Math.Max(border.Right, border.Bottom)),
        Math.Max(0, outer.BottomLeft - Math.Max(border.Left, border.Bottom)));

    private static void SyncEntryGeometry(FrostEntry entry)
    {
        var corner = InnerCornerRadius(entry.Button.CornerRadius, entry.Button.BorderThickness);
        if (entry.FrostLayer.CornerRadius != corner)
            entry.FrostLayer.CornerRadius = corner;
        // Bordered buttons already draw their own outer rounded border; adding a second inner border
        // on FrostLayer creates a bright seam/double-border gap between the outer stroke and fill.
        var border = HasBorder(entry.Button.BorderThickness)
            ? new Thickness(0)
            : new Thickness(entry.IsPrimaryAccent ? 1.5 : 1);
        if (entry.FrostLayer.BorderThickness != border)
            entry.FrostLayer.BorderThickness = border;
    }

    private static void SaveOriginalBorderBrush(FrostEntry entry)
    {
        object local = entry.Button.ReadLocalValue(Control.BorderBrushProperty);
        entry.HasLocalOriginalBorderBrush = local != DependencyProperty.UnsetValue;
        entry.OriginalBorderBrush = entry.HasLocalOriginalBorderBrush ? local as Brush : null;
    }

    private static void RestoreOriginalBorderBrush(FrostEntry entry)
    {
        if (entry.FocusBorderBrush is null || !ReferenceEquals(entry.Button.BorderBrush, entry.FocusBorderBrush))
            return;

        if (entry.HasLocalOriginalBorderBrush)
            entry.Button.BorderBrush = entry.OriginalBorderBrush;
        else
            entry.Button.ClearValue(Control.BorderBrushProperty);
    }

    private static readonly ConditionalWeakTable<Grid, ContentPresenter> ContentHosts = new();

    // Layout changes must inset only the label. The hover presenter and
    // selected/keyboard layer always occupy the same button bounds.
    internal static void SetContentPadding(Button button, Thickness padding, HorizontalAlignment? alignment = null)
    {
        // Inactive sections are collapsed and their visual Parent is not
        // guaranteed to exist during a layout pass. Use the wrapper identity.
        if (button.Content is Grid wrapper && ContentHosts.TryGetValue(wrapper, out var host))
        {
            button.Padding = new Thickness(0);
            host.Padding = padding;
            if (alignment.HasValue) host.HorizontalContentAlignment = alignment.Value;
        }
        else
        {
            button.Padding = padding;
            if (alignment.HasValue) button.HorizontalContentAlignment = alignment.Value;
        }
    }

    internal void Attach(Button button, bool isPrimaryAccent = false)
    {
        if (_lookup.TryGetValue(button, out _))
            return;

        var originalContent = button.Content;
        var originalPadding = HasLocalOrStyledValue(button, Control.PaddingProperty)
            ? button.Padding
            : new Thickness(12, 6, 12, 6);
        var originalHAlign = HasLocalOrStyledValue(button, Control.HorizontalContentAlignmentProperty)
            ? button.HorizontalContentAlignment
            : HorizontalAlignment.Center;
        var originalVAlign = HasLocalOrStyledValue(button, Control.VerticalContentAlignmentProperty)
            ? button.VerticalContentAlignment
            : VerticalAlignment.Center;

        var frostTint = new SolidColorBrush(ColorHelper.FromArgb(isPrimaryAccent ? (byte)52 : (byte)86, 214, 43, 108));
        var frostBorderBrush = new SolidColorBrush(ColorHelper.FromArgb(110, 255, 255, 255));

        var frostLayer = new Border
        {
            Background = frostTint,
            BorderThickness = HasBorder(button.BorderThickness)
                ? new Thickness(0)
                : new Thickness(isPrimaryAccent ? 1.5 : 1),
            BorderBrush = frostBorderBrush,
            CornerRadius = InnerCornerRadius(button.CornerRadius, button.BorderThickness),
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        // FrostLayer derives its concentric inner radius from the parent Button; exclude it from
        // LauncherCornerStyle.Sweep so Root.Loaded / panel sweeps never stomp it back to a stale literal.
        LauncherCornerStyle.Exclude(frostLayer);

        var contentHost = new ContentPresenter
        {
            Content = originalContent,
            Padding = originalPadding,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = originalHAlign,
            VerticalContentAlignment = originalVAlign
        };

        var wrapper = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        wrapper.Children.Add(frostLayer);
        wrapper.Children.Add(contentHost);
        ContentHosts.Add(wrapper, contentHost);

        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Content = wrapper;
        button.UseSystemFocusVisuals = _highContrast;

        var entry = new FrostEntry
        {
            Button = button,
            Wrapper = wrapper,
            ContentHost = contentHost,
            FrostLayer = frostLayer,
            FrostTint = frostTint,
            FrostBorderBrush = frostBorderBrush,
            IsPrimaryAccent = isPrimaryAccent,
        };

        // Keep localized/dynamic button.Content updates wrapped inside ContentHost so padding,
        // centering, and the frosted focus layer stay intact whenever callers assign button.Content.
        entry.ContentCallbackToken = button.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) =>
        {
            if (entry.IsRewrapping || ReferenceEquals(button.Content, entry.Wrapper))
                return;

            entry.IsRewrapping = true;
            try
            {
                var updatedContent = button.Content;
                button.Content = entry.Wrapper;
                entry.ContentHost.Content = updatedContent;
            }
            finally
            {
                entry.IsRewrapping = false;
            }
        });

        entry.CornerRadiusCallbackToken = button.RegisterPropertyChangedCallback(
            Control.CornerRadiusProperty, (_, _) => SyncEntryGeometry(entry));
        entry.BorderThicknessCallbackToken = button.RegisterPropertyChangedCallback(
            Control.BorderThicknessProperty, (_, _) => SyncEntryGeometry(entry));

        _entries.Add(entry);
        _lookup.Add(button, entry);

        button.GotFocus += (_, _) =>
        {
            // Only bloom the frosted glass focus pill on keyboard focus (never on stray pointer clicks).
            entry.IsKeyboardFocused = button.FocusState == FocusState.Keyboard;
            ApplyEntryState(entry, animate: true);
        };
        button.LostFocus += (_, _) =>
        {
            entry.IsKeyboardFocused = false;
            ApplyEntryState(entry, animate: true);
        };

        if (_hasPalette)
            ApplyEntryPalette(entry);
    }

    internal void Detach(Button button)
    {
        if (!_lookup.TryGetValue(button, out var entry))
            return;

        entry.OpacityStoryboard?.Stop();
        RestoreOriginalBorderBrush(entry);
        if (entry.ContentCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(ContentControl.ContentProperty, entry.ContentCallbackToken);
            entry.ContentCallbackToken = 0;
        }
        if (entry.CornerRadiusCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(Control.CornerRadiusProperty, entry.CornerRadiusCallbackToken);
            entry.CornerRadiusCallbackToken = 0;
        }
        if (entry.BorderThicknessCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(Control.BorderThicknessProperty, entry.BorderThicknessCallbackToken);
            entry.BorderThicknessCallbackToken = 0;
        }
        _lookup.Remove(button);
        _entries.Remove(entry);
    }

    internal void SetPinnedHighlight(Button button, bool pinned)
    {
        if (!_lookup.TryGetValue(button, out var entry) || entry.IsPinnedHighlight == pinned)
            return;

        entry.IsPinnedHighlight = pinned;
        ApplyEntryState(entry, animate: true);
    }

    internal void SyncCornerRadius(Button button)
    {
        if (_lookup.TryGetValue(button, out var entry))
            SyncEntryGeometry(entry);
    }

    internal void SyncAllCornerRadii()
    {
        foreach (var entry in _entries)
            SyncEntryGeometry(entry);
    }

    internal void UpdateTheme(LauncherPalette palette, bool highContrast, bool reduceMotion)
    {
        _palette = palette;
        _hasPalette = true;
        _highContrast = highContrast;
        _reduceMotion = reduceMotion;

        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            ApplyEntryPalette(entry);
            ApplyEntryState(entry, animate: false);
        }
    }

    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        if (_motionEffects == effects)
            return;

        _motionEffects = effects;
        if (!_hasPalette)
            return;
        foreach (var entry in _entries)
            ApplyEntryPalette(entry);
    }

    private void ApplyEntryPalette(FrostEntry entry)
    {
        entry.Button.UseSystemFocusVisuals = _highContrast;
        SyncEntryGeometry(entry);

        if (_highContrast)
        {
            RestoreOriginalBorderBrush(entry);
            entry.FrostLayer.Opacity = 0;
            entry.FrostLayer.Visibility = Visibility.Collapsed;
            return;
        }

        Color focusBorderColor = entry.IsPrimaryAccent && _palette.IsDark
            ? LauncherPalette.Mix(_palette.Accent, Colors.White, 0.30)
            : _palette.AccentStrong;
        entry.FocusBorderBrush ??= new SolidColorBrush();
        if (entry.FocusBorderBrush.Color != focusBorderColor)
            entry.FocusBorderBrush.Color = focusBorderColor;

        // 焦点层使用原地改色的半透明实色，避免在 <Viewbox> 内对 AcrylicBrush 做 Opacity 动画
        // 触发 DirectComposition 层混合伪影，同时保留 LaunchButton 原本的垂直渐变底色。
        if (entry.IsPrimaryAccent)
        {
            byte veilAlpha = _motionEffects == AppearanceMotionEffects.Speed
                ? (_palette.IsDark ? (byte)40 : (byte)34)
                : (_palette.IsDark ? (byte)52 : (byte)44);
            Color tintColor = LauncherPalette.WithAlpha(Colors.White, veilAlpha);
            if (entry.FrostTint.Color != tintColor)
                entry.FrostTint.Color = tintColor;
            Color borderColor = LauncherPalette.WithAlpha(Colors.White, _palette.IsDark ? (byte)165 : (byte)195);
            if (entry.FrostBorderBrush.Color != borderColor)
                entry.FrostBorderBrush.Color = borderColor;
        }
        else
        {
            Color baseTint = _palette.IsDark
                ? LauncherPalette.Mix(_palette.Surface, _palette.Accent, 0.34)
                : LauncherPalette.Mix(_palette.Surface, _palette.Accent, 0.26);
            byte tintAlpha = _motionEffects == AppearanceMotionEffects.Speed
                ? (_palette.IsDark ? (byte)112 : (byte)92)
                : (_palette.IsDark ? (byte)124 : (byte)102);
            Color tintColor = LauncherPalette.WithAlpha(baseTint, tintAlpha);
            if (entry.FrostTint.Color != tintColor)
                entry.FrostTint.Color = tintColor;
            Color borderColor = LauncherPalette.WithAlpha(_palette.AccentStrong, _palette.IsDark ? (byte)115 : (byte)95);
            if (entry.FrostBorderBrush.Color != borderColor)
                entry.FrostBorderBrush.Color = borderColor;
        }
    }

    private void ApplyEntryState(FrostEntry entry, bool animate)
    {
        if (_highContrast)
        {
            entry.OpacityStoryboard?.Stop();
            entry.OpacityStoryboard = null;
            entry.FrostLayer.Opacity = 0;
            entry.FrostLayer.Visibility = Visibility.Collapsed;
            RestoreOriginalBorderBrush(entry);
            return;
        }

        bool active = entry.IsActive;
        SyncEntryGeometry(entry);
        if (HasBorder(entry.Button.BorderThickness) && entry.FocusBorderBrush is not null)
        {
            if (active)
            {
                if (!ReferenceEquals(entry.Button.BorderBrush, entry.FocusBorderBrush))
                    SaveOriginalBorderBrush(entry);
                entry.Button.BorderBrush = entry.FocusBorderBrush;
            }
            else
            {
                RestoreOriginalBorderBrush(entry);
            }
        }
        else
        {
            RestoreOriginalBorderBrush(entry);
        }

        double targetOpacity = active ? 1.0 : 0.0;
        // Stop 会把动画属性打回基础值，先快照当前不透明度避免中途打断回弹。
        double currentOpacity = entry.FrostLayer.Opacity;
        entry.OpacityStoryboard?.Stop();
        entry.OpacityStoryboard = null;
        entry.FrostLayer.Opacity = currentOpacity;

        if (!animate || _reduceMotion || !entry.FrostLayer.IsLoaded)
        {
            entry.FrostLayer.Opacity = targetOpacity;
            entry.FrostLayer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (!active && entry.FrostLayer.Visibility == Visibility.Collapsed)
        {
            entry.FrostLayer.Opacity = 0;
            return;
        }

        if (active)
            entry.FrostLayer.Visibility = Visibility.Visible;

        var animation = new DoubleAnimation
        {
            From = currentOpacity,
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(active ? 185 : 150),
            EasingFunction = new CubicEase { EasingMode = active ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        Storyboard.SetTarget(animation, entry.FrostLayer);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        entry.OpacityStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(entry.OpacityStoryboard, storyboard))
                return;
            entry.FrostLayer.Opacity = targetOpacity;
            if (!active)
                entry.FrostLayer.Visibility = Visibility.Collapsed;
            entry.OpacityStoryboard = null;
            storyboard.Stop();
        };
        storyboard.Begin();
    }
}
