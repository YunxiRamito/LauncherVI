using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private sealed record DialRow(int Category, string Title, string Glyph);
    private readonly List<DialRow> _dialRows = [];
    private int DialIndex
    {
        get
        {
            for (int i = 0; i < _dialRows.Count; i++)
                if (_dialRows[i].Category == _selectedIndex) return i;
            return -1;
        }
    }
    // During exit the dial still paints but no longer owns input.
    private bool DialOpen => DialHost.Visibility == Visibility.Visible && DialHost.IsHitTestVisible;
    private bool DialAvailable => IsOpenAndActive && IsSettingsDetail && !HasDetailCategories;
    private bool CanUseDial => DialAvailable && !HasOpenTransientPopup &&
        (_categories[_selectedIndex] != LaunchParamsButton ||
            (!LaunchParamsControl.IsCapturingKeybind && LaunchParamsControl.OpenComboBox == null)) &&
        (_categories[_selectedIndex] != AiIntegrationButton || AiIntegrationControl.OpenComboBox == null);
    private Button? DialFocusStop => DialOpen && _dialKeys.Count > CenterKey ? _dialKeys[CenterKey].Button :
        DialEdge.Visibility == Visibility.Visible ? DialEdge : null;
    private DispatcherQueueTimer? _dialHide;
    private bool _dialHover;
    private Pointer? _dialPointer;
    private Point _dialStart;
    private double _dialDragOrigin;
    private int _dialPressed = -1, _dialWheel;
    private bool _dialDragging, _dialNavigating;
    private bool _dialWarmupQueued, _waitForDialExit;

    private void SyncCategoryDial()
    {
        DialEdge.Visibility = DialAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (!DialAvailable)
        {
            _waitForDialExit = false;
            HideDial(immediate: true);
            DialGutter.Margin = default;
            return;
        }
        if (_dialNavigating) return;
        AutomationProperties.SetName(DialEdge, _text("settingsDial"));
        AutomationProperties.SetHelpText(DialEdge, _text("settingsDialHelp"));
        if (!DialOpen)
        {
            // Build the nine reusable buttons after entering a detail page,
            // off the first pointer-enter path. No effect or frame loop while idle.
            if (_dialKeys.Count == 0 && !_dialWarmupQueued)
                _dialWarmupQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    _dialWarmupQueued = false;
                    if (IsLoaded && DialAvailable && !DialOpen) EnsureDialKeys();
                });
            return;
        }
        ResetDialInput();
        SetCategoryRows();
        if (DialIndex < 0) HideDial();
        else
        {
            LayoutCategoryDial();
            DialGutter.Width = _dial.ExtraGutter(ContentArea.Margin.Left);
            RefreshDialPixelGrid();
        }
    }

    private void SetCategoryRows()
    {
        _dialRows.Clear();
        // Visual order differs from the stable protocol identifiers.
        foreach (var entry in _overviewEntries)
        {
            if (entry.Button.Visibility != Visibility.Visible || !entry.Button.IsEnabled) continue;
            int index = Array.IndexOf(_categories, entry.Button);
            _dialRows.Add(new(index, NavigationLabel(index), entry.Icon.Glyph));
        }
    }

    private void ShowDial(bool keyboard)
    {
        if (!CanUseDial) return;
        _dialHide?.Stop();
        if (!DialOpen)
        {
            SetCategoryRows();
            if (DialIndex < 0) return;
            _waitForDialExit = false;
            DialEdge.IsTabStop = false;
            var pose = CaptureDialPose();
            DialHost.IsHitTestVisible = true;
            DialHost.Visibility = Visibility.Visible;
            LayoutCategoryDial();
            AnimateDialChange(pose);
        }
        if (keyboard) DialFocusStop?.Focus(FocusState.Keyboard);
    }

    private void HideDial(bool immediate = false)
    {
        _dialHide?.Stop();
        if (!DialOpen)
        {
            if (immediate) StopDialAnimations();
            return;
        }
        var pose = CaptureDialPose();
        CancelDialDrag();
        _dialWheel = 0;
        StopDialTurn();
        _dialHover = false;
        if (_dialKeys.Any(k => k.Button.FocusState != FocusState.Unfocused))
            BackButton.Focus(FocusState.Programmatic);
        DialHost.IsHitTestVisible = false;
        if (_dialKeys.Count > CenterKey) _dialKeys[CenterKey].Button.IsTabStop = false;
        _dialHide?.Stop();
        DialEdge.IsTabStop = true;
        _dialRows.Clear();
        if (immediate || !DialAvailable || !IsLoaded)
        {
            StopDialAnimations();
            DialGutter.Width = 0;
            RefreshDialPixelGrid();
        }
        else AnimateDialChange(pose);
    }

    private void DialEdge_Entered(object sender, PointerRoutedEventArgs args)
    {
        if (_waitForDialExit || args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
        ShowDial(keyboard: false);
    }

    private void DialEdge_Click(object sender, RoutedEventArgs args) => ShowDial(keyboard: true);

    private void Dial_RightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        var position = args.GetPosition(DialEdge);
        if (TryDismissDial(args.PointerDeviceType, position)) args.Handled = true;
    }

    private bool TryDismissDial(Microsoft.UI.Input.PointerDeviceType device, Point position)
    {
        if (device != Microsoft.UI.Input.PointerDeviceType.Mouse || !CanUseDial || !DialOpen) return false;
        // Collapsing the dial can expose its hot strip under a stationary pointer.
        _waitForDialExit = _dialPointer == null && position.X >= 0 && position.X < DialEdge.ActualWidth;
        return DismissDial();
    }

    private void Dial_Entered(object sender, PointerRoutedEventArgs args)
    {
        _dialHover = true;
        _dialHide?.Stop();
    }

    private void Dial_Exited(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, DialHost)) _dialHover = false;
        else _waitForDialExit = false;
        _dialWheel = 0;
        ScheduleDialHide();
    }

    private void ScheduleDialHide()
    {
        if (!DialOpen || _dialPointer != null) return;
        if (_dialHide is null)
        {
            _dialHide = DispatcherQueue.CreateTimer();
            _dialHide.IsRepeating = false;
            _dialHide.Interval = TimeSpan.FromMilliseconds(280);
            _dialHide.Tick += (_, _) =>
            {
                if (!DialOpen || _dialHover || DialEdge.IsPointerOver || _dialPointer != null ||
                    DialFocusStop?.FocusState == FocusState.Keyboard) return;
                HideDial();
            };
        }
        _dialHide.Stop();
        _dialHide.Start();
    }

    private bool DismissDial()
    {
        if (!DialOpen) return false;
        if (_dialPointer != null) CancelDialDrag();
        else HideDial();
        return true;
    }

    private void ActivateDialRow(int index, FocusState focus)
    {
        if (!DialOpen || !CanUseDial || (uint)index >= (uint)_dialRows.Count) return;
        if (_dialRows[index].Category == _selectedIndex)
        {
            HideDial();
            if (focus == FocusState.Keyboard) FocusControl(BackButton);
            return;
        }
        NavigateDial((int)SettingsDialLayout.Distance(index - DialIndex, _dialRows.Count), focus);
    }

    private void NavigateDial(int steps, FocusState focus)
    {
        if (!DialOpen || !CanUseDial || _dialPointer != null || DialIndex < 0) return;
        int next = SettingsDialLayout.Wrap(DialIndex + steps, _dialRows.Count);
        double from = SettingsDialLayout.Distance(_dialOffset - steps, _dialRows.Count);
        if (next != DialIndex)
        {
            int category = _dialRows[next].Category;
            if (!_categories[category].IsEnabled || _categories[category].Visibility != Visibility.Visible) return;
            // Keep the currently visible positions during the page switch.
            // SettleDial below is the sole writer of the new visual offset.
            _dialNavigating = true;
            try { OpenCategoryPage(category); }
            finally { _dialNavigating = false; }
            if (!DialOpen || _selectedIndex != category) return;
            if (focus == FocusState.Pointer) NotificationSoundRequested?.Invoke(this, "select");
        }
        SettleDial(from);
        DialFocusStop?.Focus(focus);
    }

    private void Dial_Wheel(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(DialHost);
        if (TryDialWheel(point.Position, point.Properties.MouseWheelDelta, point.Properties.IsHorizontalMouseWheel))
            args.Handled = true;
    }

    private bool TryDialWheel(Point position, int delta, bool horizontal)
    {
        if (horizontal || delta == 0 || !DialOpen || _dialPointer != null ||
            !DialClip.Rect.Contains(position) || !CanUseDial) return false;
        int steps = SettingsDialLayout.WheelSteps(ref _dialWheel, delta);
        if (steps != 0) NavigateDial(steps, FocusState.Pointer);
        return true;
    }

    private void Dial_Pressed(object sender, PointerRoutedEventArgs args)
    {
        if (!DialOpen || !CanUseDial || _dialPointer != null) return;
        var point = args.GetCurrentPoint(CategoryDial);
        if (!point.Properties.IsPrimary || !point.Properties.IsLeftButtonPressed ||
            !CategoryDial.CapturePointer(args.Pointer)) return;
        args.Handled = true;
        _dialPointer = args.Pointer;
        _dialStart = point.Position;
        _dialWheel = 0;
        _dialPressed = _dialKeys.FirstOrDefault(k => ReferenceEquals(k.Button.Content, sender))?.Index ?? -1;
        StopDialTurn();
        _dialDragOrigin = _dialOffset;
        PaintDialPress();
    }

    private void Dial_Moved(object sender, PointerRoutedEventArgs args)
    {
        if (_dialPointer?.PointerId != args.Pointer.PointerId) return;
        args.Handled = true;
        PreviewDialDrag(args.GetCurrentPoint(CategoryDial).Position);
    }

    private void PreviewDialDrag(Point point)
    {
        double dy = _dialStart.Y - point.Y;
        if (!_dialDragging && Math.Abs(dy) < 5 && Math.Abs(point.X - _dialStart.X) < 5) return;
        if (!_dialDragging)
        {
            _dialDragging = true;
            PaintDialPress();
        }
        DrawDial(_dialDragOrigin + dy / _dial.Pitch);
    }

    private void Dial_Released(object sender, PointerRoutedEventArgs args)
    {
        if (_dialPointer?.PointerId != args.Pointer.PointerId) return;
        args.Handled = true;
        FinishDialDrag(args.GetCurrentPoint(CategoryDial).Position);
    }

    private void FinishDialDrag(Point position)
    {
        if (!CanUseDial)
        {
            CancelDialDrag();
            return;
        }
        PreviewDialDrag(position);
        int index = _dialPressed;
        bool drag = _dialDragging;
        int steps = SettingsDialLayout.Snap(_dialOffset);
        ReleaseDialPointer();
        if (drag) NavigateDial(steps, FocusState.Pointer);
        else if (index >= 0) ActivateDialRow(index, FocusState.Pointer);
        else DrawDial(0);
        ScheduleDialHide();
    }

    private void Dial_Canceled(object sender, PointerRoutedEventArgs args)
    {
        if (_dialPointer?.PointerId == args.Pointer.PointerId) CancelDialDrag();
    }

    private void ReleaseDialPointer()
    {
        var pointer = _dialPointer;
        _dialPointer = null;
        _dialPressed = -1;
        _dialDragging = false;
        PaintDialPress();
        if (pointer != null) CategoryDial.ReleasePointerCapture(pointer);
    }

    private void CancelDialDrag()
    {
        if (_dialPointer == null) return;
        ReleaseDialPointer();
        DrawDial(0);
        ScheduleDialHide();
    }

    private void ResetDialInput()
    {
        _dialWheel = 0;
        CancelDialDrag();
        _dialHide?.Stop();
        StopDialAnimations();
    }

    private bool HandleDialKey(object? focused, VirtualKey key)
    {
        if (ReferenceEquals(focused, DialEdge) && key is VirtualKey.Right or VirtualKey.Enter or VirtualKey.Space)
        {
            ShowDial(keyboard: true);
            return true;
        }
        if (!DialOpen || !ReferenceEquals(focused, DialFocusStop)) return false;
        switch (key)
        {
            case VirtualKey.Up: case VirtualKey.Down:
                NavigateDial(key == VirtualKey.Up ? -1 : 1, FocusState.Keyboard);
                break;
            case VirtualKey.Escape: case VirtualKey.Back: case VirtualKey.Left:
            case VirtualKey.Right: case VirtualKey.Enter: case VirtualKey.Space:
                DismissDial();
                if (!DialOpen) FocusControl(BackButton);
                break;
            default: return false;
        }
        return true;
    }
}
