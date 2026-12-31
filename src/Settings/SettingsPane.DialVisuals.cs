using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Seven visible positions and one buffer at each end.
    private const int CenterKey = 4;
    private sealed record DialKey(Button Button, FontIcon Icon, TextBlock Label, Ellipse Disc, TranslateTransform Move)
    {
        internal int Index = -1;
        internal double LabelHeight;
    }

    private readonly List<DialKey> _dialKeys = [];
    private SettingsDialLayout _dial;
    private double _dialOffset, _dialFrom;
    private long? _dialMotionStart;
    private Storyboard? _dialTransition;
    private readonly List<(Rectangle Mark, CompositeTransform Move)> _dialTicks = [];

    private void EnsureDialKeys()
    {
        while (_dialKeys.Count < CenterKey * 2 + 1) AddDialKey();
    }

    private void AddDialKey()
    {
        var move = new TranslateTransform();
        var icon = new FontIcon { FontFamily = _overviewEntries[0].Icon.FontFamily };
        var disc = new Ellipse();
        var label = new TextBlock
        {
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(label, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = SettingsDialLayout.LabelGap };
        stack.Children.Add(new Grid { Children = { disc, icon } });
        stack.Children.Add(label);
        var face = new Grid { Background = (Brush)Resources["TransparentBrush"], Children = { stack } };
        var button = new Button
        {
            Template = (ControlTemplate)Resources["DialButtonTemplate"], Content = face, Visibility = Visibility.Collapsed,
            Padding = new Thickness(0), RenderTransform = move, UseSystemFocusVisuals = true,
            FocusVisualPrimaryBrush = (Brush)Resources["TextBrush"],
            FocusVisualSecondaryBrush = (Brush)Resources["SurfaceBrush"]
        };
        var key = new DialKey(button, icon, label, disc, move);
        label.SizeChanged += (_, args) =>
        {
            double height = args.NewSize.Height;
            if (height <= 0 || height == key.LabelHeight) return;
            key.LabelHeight = height;
            if (DialOpen && key.Index >= 0) DrawDialTicks();
        };
        // Intercept the press in the button content, before ButtonBase takes
        // capture. The stationary canvas owns the full drag, even off the keys.
        face.PointerPressed += Dial_Pressed;
        button.PointerEntered += (_, _) => UpdateDialHover(key);
        button.PointerExited += (_, _) => UpdateDialHover(key);
        button.Click += (_, _) => ActivateDialRow(key.Index, FocusState.Keyboard);
        _dialKeys.Add(key);
        CategoryDial.Children.Add(button);
    }

    private SettingsDialLayout MeasureCategoryDial() =>
        SettingsDialLayout.Measure(ActualWidth, ActualHeight, _launcherText?.Language is "en" or "ja");

    private void LayoutCategoryDial()
    {
        bool longLabels = _launcherText?.Language is "en" or "ja";
        var layout = MeasureCategoryDial();
        if (layout != _dial) ResetDialInput();
        _dial = layout;
        CategoryDial.Width = layout.Width;
        CategoryDial.Height = layout.Height;
        DialClip.Rect = new Rect(0, 0, layout.Width, layout.Height);
        EnsureDialKeys();
        for (int i = 0; i < _dialKeys.Count; i++)
        {
            var key = _dialKeys[i];
            key.Button.Height = Math.Max(0, layout.Pitch - 4);
            key.Button.Width = layout.CellWidth;
            key.Button.IsTabStop = i == CenterKey;
            key.Disc.Width = key.Disc.Height = longLabels ? 28 : 32;
            key.Label.FontSize = longLabels ? 12 : i == CenterKey ? 14 : 13;
            key.Label.MaxLines = layout.Pitch < 64 ? 1 : 2;
            key.Label.LineHeight = longLabels ? 16 : 19;
            key.Label.FontWeight = i == CenterKey ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            key.Icon.FontSize = i == CenterKey ? 18 : 17;
        }
        // A bounded pool of unit rectangles. Dragging updates transforms only.
        int count = 2 * layout.TickRadius + 1;
        while (_dialTicks.Count < count)
        {
            var move = new CompositeTransform();
            var mark = new Rectangle
            {
                Width = 1, Height = 1.25, RenderTransform = move, Fill = (Brush)Resources["AccentStrongBrush"]
            };
            _dialTicks.Add((mark, move));
            DialScale.Children.Add(mark);
        }
        for (int i = count; i < _dialTicks.Count; i++) _dialTicks[i].Mark.Opacity = 0;
        UpdateDialFeather();
        DrawDial(0, refresh: true);
    }

    private void UpdateDialHover(DialKey key)
    {
        PaintDialKey(key);
        if (_dialTop == null || _dialBottom == null) return;
        // Restore fine type as soon as the pointer reaches a softened item.
        _dialTop.Opacity = _dialKeys[CenterKey - _dial.Sides].Button.IsPointerOver ? 0 : 1;
        _dialBottom.Opacity = _dialKeys[CenterKey + _dial.Sides].Button.IsPointerOver ? 0 : 1;
    }

    private void PaintDialKey(DialKey key)
    {
        bool active = key.Button.IsTabStop;
        bool hover = key.Button.IsPointerOver && !_dialDragging;
        bool pressed = _dialPressed >= 0 && key.Index == _dialPressed && !_dialDragging;
        key.Disc.Fill = (Brush)Resources[active ? "AccentBrush" :
            pressed ? "CategoryPressedBrush" : hover ? "CategoryHoverBrush" : "TransparentBrush"];
        key.Disc.Opacity = pressed && !_highContrast ? .75 : 1;
        key.Icon.Foreground = active ? (Brush)ContentArea.Resources["DetailOnAccent"]
            : (Brush)Resources[(hover || pressed) && _highContrast ? "OnAccentSoftBrush" : "CategoryTextBrush"];
        key.Label.Foreground = (Brush)Resources[active || hover ? "TextBrush" : "CategoryTextBrush"];
    }

    private void PaintDialPress()
    {
        foreach (var key in _dialKeys)
            if (key.Index >= 0) PaintDialKey(key);
    }

    private void BindDialKey(DialKey key, int index)
    {
        var row = _dialRows[index];
        key.Index = index;
        key.Icon.Glyph = row.Glyph;
        key.Label.Text = row.Title;
        AutomationProperties.SetAutomationId(key.Button, "SettingsDial" + _categories[row.Category].Name);
        AutomationProperties.SetName(key.Button, row.Title);
        AutomationProperties.SetHelpText(key.Button, _text("settingsDialHelp"));
        AutomationProperties.SetItemStatus(key.Button, key.Button.IsTabStop ? _text("updatesSelected") : "");
        AutomationProperties.SetPositionInSet(key.Button, index + 1);
        AutomationProperties.SetSizeOfSet(key.Button, _dialRows.Count);
        ToolTipService.SetToolTip(key.Button, row.Title);
        PaintDialKey(key);
    }

    private void DrawDialTicks()
    {
        double fraction = _dialOffset - SettingsDialLayout.Snap(_dialOffset);
        for (int slot = -_dial.TickRadius; slot <= _dial.TickRadius; slot++)
        {
            var (mark, move) = _dialTicks[slot + _dial.TickRadius];
            int row = CenterKey + (slot >> 2);
            var tick = _dial.Tick(slot, fraction, _dialKeys[row].LabelHeight,
                _dialKeys[Math.Min(row + 1, _dialKeys.Count - 1)].LabelHeight);
            mark.Opacity = tick.Alpha;
            if (tick.Alpha == 0) continue;
            move.TranslateX = tick.X;
            move.TranslateY = tick.Y - .625;
            move.ScaleX = tick.Length;
        }
    }

    private void DrawDial(double offset, bool refresh = false)
    {
        int current = DialIndex, count = _dialRows.Count;
        if (!DialOpen || current < 0 || _dialKeys.Count == 0) return;
        _dialOffset = offset;
        int step = SettingsDialLayout.Snap(offset);
        double fraction = offset - step;
        if (!refresh) ReuseDialKeys(SettingsDialLayout.Wrap(current + step, count));
        DrawDialTicks();
        for (int i = 0; i < _dialKeys.Count; i++)
        {
            int slot = i - CenterKey;
            var key = _dialKeys[i];
            double distance = slot - fraction;
            double edge = _dial.Sides + 1 - Math.Abs(distance);
            if (edge <= 0 || slot < -(count - 1) / 2 || slot > count / 2)
            {
                if (key.Index != -1) key.Button.Visibility = Visibility.Collapsed;
                key.Index = -1;
                continue;
            }
            int index = SettingsDialLayout.Wrap(current + step + slot, count);
            if (refresh || key.Index != index) BindDialKey(key, index);
            var (x, y) = _dial.Position(distance);
            key.Move.X = x - _dial.CellWidth / 2;
            key.Move.Y = y - (_dial.Pitch - 4) / 2;
            key.Button.Opacity = _highContrast ? 1 : Math.Min(edge, 1) * (1 - .035 * Math.Abs(distance));
            if (key.Button.Visibility != Visibility.Visible) key.Button.Visibility = Visibility.Visible;
        }
    }

    private void ReuseDialKeys(int next)
    {
        // On a one-step turn only the entering row and the two rows crossing
        // the keyboard stop need new captions, tooltips and automation metadata.
        var center = _dialKeys[CenterKey];
        if (center.Index == next) return;
        int delta = _dialKeys[CenterKey + 1].Index == next ? 1 :
            _dialKeys[CenterKey - 1].Index == next ? -1 : 0;
        if (delta == 0) return;
        int start = delta > 0 ? 0 : _dialKeys.Count - 1;
        var recycled = _dialKeys[start];
        _dialKeys.RemoveAt(start);
        _dialKeys.Insert(_dialKeys.Count - start, recycled);
        _dialKeys[CenterKey - delta] = _dialKeys[CenterKey];
        _dialKeys[CenterKey] = center;
    }

    private readonly record struct DialPose(double Gutter, double? Slide, double Opacity);

    // Cache the mapping for the transition. Only the spacer's trailing margin
    // changes per frame, with no visual-tree walk or idle rendering handler.
    private double _dialPixelsPerDip, _dialOriginPixels;
    private long? _dialWidthToken;

    private void ContentArea_SizeChanged(object sender, SizeChangedEventArgs args) => RefreshDialPixelGrid();

    private void RefreshDialPixelGrid()
    {
        if (!DialAvailable || XamlRoot is not { Content: { } root } xaml || ActualWidth <= 0 ||
            MeasureCategoryDial().ExtraGutter(ContentArea.Margin.Left) == 0)
        {
            _dialPixelsPerDip = 0;
            DialGutter.Margin = default;
            return;
        }
        // Measure the pane outside the temporary zoom used when opening a page.
        var bounds = TransformToVisual(root).TransformBounds(new Rect(0, 0, ActualWidth, 1));
        _dialPixelsPerDip = bounds.Width * xaml.RasterizationScale / ActualWidth;
        _dialOriginPixels = bounds.X * xaml.RasterizationScale + ContentArea.Margin.Left * _dialPixelsPerDip;
        SnapDialGutter();
    }

    private void SnapDialGutter()
    {
        double correction = SettingsDialLayout.PixelCorrection(DialGutter.Width, _dialOriginPixels, _dialPixelsPerDip);
        DialGutter.Margin = new Thickness(0, 0, correction, 0);
    }

    private DialPose CaptureDialPose() => new(DialGutter.Width,
        DialHost.Visibility == Visibility.Visible ? DialSlide.X : null, DialHost.Opacity);

    private void AnimateDialChange(DialPose from)
    {
        CancelDialTransition();
        double target = DialOpen ? _dial.ExtraGutter(ContentArea.Margin.Left) : 0;
        DialGutter.Width = target;
        RefreshDialPixelGrid();
        if (SuppressSettingsMotion) { FinishDialExit(); return; }
        bool opening = DialOpen;
        var curve = SkinMotionPolicy.Spec(SkinMotionPreset.Native) with
        {
            EnterMs = 185, ExitMs = 170,
            X1 = opening ? .20f : .32f, Y1 = opening ? .68f : .08f,
            X2 = opening ? .28f : .30f, Y2 = 1
        };
        int ms = opening ? curve.EnterMs : curve.ExitMs;
        double away = -Math.Max(24, _dial.Width - DialEdge.Width);
        var story = _dialTransition = new Storyboard();
        // Only the spacer needs a layout animation. The form keeps its native
        // pixel scale and the command column stays anchored to the right.
        if (from.Gutter != target)
        {
            _dialWidthToken = DialGutter.RegisterPropertyChangedCallback(WidthProperty, (_, _) => SnapDialGutter());
            SkinMotionEffects.Tween(story, DialGutter, "Width", from.Gutter, target, ms, curve,
                enableDependentAnimation: true);
        }
        SkinMotionEffects.Tween(story, DialSlide, "X", from.Slide ?? away, opening ? 0 : away, ms, curve);
        SkinMotionEffects.Tween(story, DialHost, "Opacity", from.Slide.HasValue ? from.Opacity : .50,
            opening ? 1 : 0, ms, curve);
        story.Completed += DialTransitionCompleted;
        story.Begin();
    }

    private void DialTransitionCompleted(object? sender, object args)
    {
        if (!ReferenceEquals(sender, _dialTransition)) return;
        FinishDialExit();
        CancelDialTransition();
    }

    private void CancelDialTransition()
    {
        if (_dialTransition is not { } story) return;
        _dialTransition = null;
        story.Completed -= DialTransitionCompleted;
        story.Stop();
        if (_dialWidthToken is long token)
        {
            DialGutter.UnregisterPropertyChangedCallback(WidthProperty, token);
            _dialWidthToken = null;
        }
    }

    private void FinishDialExit()
    {
        if (DialOpen) return;
        DialHost.Visibility = Visibility.Collapsed;
        ReleaseDialFeather();
    }

    private void SettleDial(double from)
    {
        StopDialTurn();
        if (SuppressSettingsMotion || Math.Abs(from) < .01)
        {
            DrawDial(0);
            return;
        }
        _dialFrom = Math.Clamp(from, -_dial.Sides, _dial.Sides);
        DrawDial(_dialFrom);
        _dialMotionStart = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += DialFrame;
    }

    private void DialFrame(object? sender, object args)
    {
        if (_dialMotionStart is not long start) return;
        double remaining = 1 - Stopwatch.GetElapsedTime(start).TotalMilliseconds / 167;
        if (remaining <= 0 || SuppressSettingsMotion || !IsOpenAndActive)
        {
            StopDialTurn();
            DrawDial(0);
        }
        else DrawDial(_dialFrom * remaining * remaining * remaining);
    }

    private void StopDialAnimations()
    {
        CancelDialTransition();
        FinishDialExit();
        StopDialTurn();
        if (_dialOffset != 0) DrawDial(0);
    }

    private void StopDialTurn()
    {
        if (_dialMotionStart == null) return;
        _dialMotionStart = null;
        CompositionTarget.Rendering -= DialFrame;
    }
}
