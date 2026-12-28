using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private sealed class SkinGesture(uint pointer, SkinEditorSlot target, Point start, bool resize)
    {
        internal readonly uint Pointer = pointer;
        internal readonly SkinEditorSlot Target = target;
        internal readonly SkinFrame StartFrame = target.Current;
        internal readonly Point Start = start;
        internal readonly bool Resize = resize;
        internal SkinFrame[]? Obstacles;
        internal SkinEditorPlacement? Preview;
    }

    private SkinGesture? _skinGesture;

    private void SkinEditorWheel(object sender, PointerRoutedEventArgs args)
    {
        if (_skinEditorPage is not { } page || _skinGesture != null || RequiredUpdateBlocking) return;
        // The edit canvas owns pointer input. Forward scrolling only to a
        // viewport that contains an approved slot, never to an underlying button.
        foreach (var viewer in page.Viewers)
        {
            if (!viewer.IsLoaded || viewer.Visibility != Visibility.Visible || viewer.ScrollableHeight <= 0) continue;
            var point = args.GetCurrentPoint(viewer);
            if (point.Properties.IsHorizontalMouseWheel || point.Position.X < 0 || point.Position.Y < 0 ||
                point.Position.X > viewer.ActualWidth || point.Position.Y > viewer.ActualHeight) continue;
            args.Handled = ScrollSkinEditor(viewer, -point.Properties.MouseWheelDelta * (48d / 120));
            if (args.Handled) return;
        }
    }

    private static bool ScrollSkinEditor(ScrollViewer viewer, double distance)
    {
        double next = Math.Clamp(viewer.VerticalOffset + distance, 0, viewer.ScrollableHeight);
        return next != viewer.VerticalOffset && viewer.ChangeView(null, next, null, disableAnimation: true);
    }

    private void SkinEditorPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_skinEditorOverlay is not { } overlay || _skinEditorPage is not { } page ||
            _skinGesture is not null || RequiredUpdateBlocking || !page.Root.IsLoaded) return;
        args.Handled = true;
        var local = args.GetCurrentPoint(overlay.Canvas);
        if (!local.Properties.IsLeftButtonPressed) return;
        var point = args.GetCurrentPoint(page.Root).Position;
        var selected = SelectedSkinSlot();
        bool grip = selected is not null && overlay.Handle.Usable &&
            overlay.Handle.Contains(local.Position.X, local.Position.Y);
        var hit = grip ? selected : page.Visible.LastOrDefault(s => s.Current.Contains(point.X, point.Y));
        if (hit is null) return;
        overlay.Picker.SelectedIndex = page.Visible.IndexOf(hit);
        overlay.Picker.Focus(FocusState.Programmatic);
        if (overlay.Canvas.CapturePointer(args.Pointer))
            _skinGesture = new SkinGesture(args.Pointer.PointerId, hit, point, grip);
    }

    private void SkinEditorMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_skinGesture is not { } drag || drag.Pointer != args.Pointer.PointerId ||
            _skinEditorPage is not { } page || !page.Root.IsLoaded) return;
        args.Handled = true;
        if (RequiredUpdateBlocking) { CancelSkinGesture(); return; }
        var point = args.GetCurrentPoint(page.Root).Position;
        var frame = drag.StartFrame;
        double dx = point.X - drag.Start.X, dy = point.Y - drag.Start.Y;
        double scale = frame.Width / drag.Target.Source.Width;
        if (drag.Resize)
        {
            // Project the grip motion onto the component's diagonal. The aspect
            // ratio stays fixed so text and built-in icons never stretch.
            var source = drag.Target.Source;
            scale += (dx * source.Width + dy * source.Height) /
                (source.Width * source.Width + source.Height * source.Height);
            dx = dy = 0;
        }
        if (!TryEditSkinSlot(drag.Target, frame.X + dx, frame.Y + dy, scale,
                snap: !drag.Resize && !SkinKeyDown(VirtualKey.Shift), out var preview))
            return;
        drag.Preview = preview;
        PaintSkinEditor(preview);
    }

    private void SkinEditorReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_skinGesture is not { } drag || drag.Pointer != args.Pointer.PointerId) return;
        args.Handled = true;
        _skinGesture = null;
        _skinEditorOverlay?.Canvas.ReleasePointerCapture(args.Pointer);
        if (drag.Preview is { } value && !RequiredUpdateBlocking)
            StoreSkinPlacement(drag.Target, value);
        else if (_skinEditorPage is { } page)
            MeasureSkinEditor(page);
    }

    private void SkinEditorCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_skinGesture?.Pointer != args.Pointer.PointerId) return;
        CancelSkinGesture();
    }

    private void CancelSkinGesture(bool remeasure = true)
    {
        if (_skinGesture is null) return;
        _skinGesture = null;
        _skinEditorOverlay?.Canvas.ReleasePointerCaptures();
        if (remeasure && _skinEditorPage is { } page && !_closed) MeasureSkinEditor(page);
    }

    private bool TryEditSkinSlot(SkinEditorSlot slot, double x, double y, double scale,
        bool snap, out SkinEditorPlacement result)
    {
        result = default;
        if (_skinEditorPage is not { } page || !page.Visible.Contains(slot)) return false;
        var peers = _skinGesture?.Obstacles;
        if (peers is null)
        {
            peers = page.Visible.Where(s => s != slot).Select(s => s.Current).Concat(page.Reserved).ToArray();
            if (_skinGesture is not null) _skinGesture.Obstacles = peers;
        }
        return SkinEditorGeometry.Place(slot.Source, slot.Area, x, y, scale, peers, snap, out result, slot.Viewport) &&
            TryShowSkinPlacement(slot, result);
    }

    private void StoreSkinPlacement(SkinEditorSlot slot, SkinEditorPlacement value)
    {
        if (_skinEditorPage is not { } page || _skinEditorOverlay is not { } overlay ||
            _skinEditorDraft is not { } draft) return;
        if (!draft.Set(new SkinEditorKey(page.Scope, slot.Id), value.Offset))
        {
            MeasureSkinEditor(page);
            overlay.Hint.Text = _text.Get("skinEditSaveFailed");
            return;
        }
        PaintSkinEditor();
    }

    private void StepSkinEditor(int dx, int dy, double zoom)
    {
        if (_skinGesture != null || SelectedSkinSlot() is not { } slot) return;
        var current = slot.Current;
        double scale = Math.Round(current.Width / slot.Source.Width + zoom, 5);
        if (TryEditSkinSlot(slot, current.X + dx, current.Y + dy, scale, snap: false, out var result))
            StoreSkinPlacement(slot, result);
    }

    private void SkinEditorHistory(bool redo)
    {
        CancelSkinGesture(remeasure: false);
        if (_skinEditorDraft is not { } draft || _skinEditorPage is not { } page) return;
        if (redo) draft.Redo();
        else draft.Undo();
        MeasureSkinEditor(page);
    }

    private static bool SkinKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void SkinEditorKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || RequiredUpdateBlocking || args.KeyStatus.IsMenuKeyDown ||
            _skinEditorOverlay is not { } overlay || overlay.Picker.IsDropDownOpen) return;
        bool shift = SkinKeyDown(VirtualKey.Shift);
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            if (_skinGesture != null) CancelSkinGesture();
            else CloseSkinEditor();
            return;
        }
        if (_skinGesture is not null) return;
        if (SkinKeyDown(VirtualKey.Control))
        {
            if (args.Key is VirtualKey.Z or VirtualKey.Y)
            {
                args.Handled = true;
                SkinEditorHistory(args.Key == VirtualKey.Y || shift);
            }
            else if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                CommitSkinEditor();
            }
            return;
        }
        int step = shift ? 1 : 8;
        switch (args.Key)
        {
            case VirtualKey.PageUp:
            case VirtualKey.PageDown:
                var viewer = SelectedSkinSlot()?.Viewer ??
                    _skinEditorPage?.Viewers.FirstOrDefault(v => v.IsLoaded && v.ScrollableHeight > 0);
                if (viewer is null) return;
                ScrollSkinEditor(viewer, viewer.ViewportHeight * (args.Key == VirtualKey.PageUp ? -.85 : .85));
                break;
            case VirtualKey.Left: StepSkinEditor(-step, 0, 0); break;
            case VirtualKey.Up: StepSkinEditor(0, -step, 0); break;
            case VirtualKey.Right: StepSkinEditor(step, 0, 0); break;
            case VirtualKey.Down: StepSkinEditor(0, step, 0); break;
            case VirtualKey.Add: StepSkinEditor(0, 0, .05); break;
            case VirtualKey.Subtract: StepSkinEditor(0, 0, -.05); break;
            default: return;
        }
        args.Handled = true;
    }
}
