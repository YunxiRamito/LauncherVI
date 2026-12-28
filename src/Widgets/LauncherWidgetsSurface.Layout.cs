using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LauncherVI;

internal sealed partial class LauncherWidgetsSurface
{
    // Only the leaderboard participates in home.widgets. Its natural-size frame
    // keeps the editor's transform separate from the card's press/hold animation.
    private readonly Border _playabilityFrame = new();
    internal FrameworkElement SkinWidgetFrame => _playabilityFrame;
    internal FrameworkElement SkinWidgetFace => _playabilityCard;
    internal bool HasManualWidgetPosition =>
        _settings.Positions.TryGetValue(PlayabilityCardKey, out var saved) && saved.Custom;
    internal event Action? SkinWidgetPositionChanged;
    private bool _draggingPlayability;
    private Grid? _widgetAnchor;
    private Point? _widgetTarget;

    // The XML layout measures an inert cell. Neither the stage nor a plugin view
    // moves into the skin layer. All native pointer routing stays on the card.
    internal Grid AttachWidgetAnchor(SkinLayoutNode node, FrameworkElement host, SkinLayoutScope scope)
    {
        var size = new Border { IsHitTestVisible = false };
        var cell = new Grid { IsHitTestVisible = false, Children = { size } };
        _widgetAnchor = cell;
        void SizeCell()
        {
            cell.Visibility = _settings.EnablePlayability && !HasManualWidgetPosition
                ? Visibility.Visible : Visibility.Collapsed;
            size.Width = _playabilityCard.Width is > 0 and < double.PositiveInfinity
                ? _playabilityCard.Width : 266;
            size.Height = _playabilityCard.ActualHeight > 0 ? _playabilityCard.ActualHeight : 148;
        }

        // A sibling in an authored stack can move this cell without changing
        // its size. Compare the result before writing back into the native canvas.
        void Arranged(object? sender, object args)
        {
            if (_widgetAnchor != cell || _draggingPlayability || !cell.IsLoaded || !host.IsLoaded ||
                !_playabilityFrame.IsLoaded || cell.Visibility != Visibility.Visible || HasManualWidgetPosition ||
                cell.XamlRoot != host.XamlRoot || ActualWidth <= 0 || ActualHeight <= 0 ||
                _playabilityCard.ActualWidth <= 0 || _playabilityCard.ActualHeight <= 0) return;
            // Stop at the content host so the surface's entrance animation does
            // not feed back into the persisted/native coordinates.
            Point origin;
            try { origin = cell.TransformToVisual(host).TransformPoint(default); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                // A newly installed plugin can detach the stage during the same layout pass.
                return;
            }
            if (!double.IsFinite(origin.X) || !double.IsFinite(origin.Y)) return;
            double dx = cell.ActualWidth - _playabilityCard.ActualWidth;
            double dy = cell.ActualHeight - _playabilityCard.ActualHeight;
            Point next = new(origin.X + (node.Anchor switch
            {
                "topRight" or "centerRight" or "bottomRight" => dx,
                "topCenter" or "center" or "bottomCenter" => dx / 2,
                _ => 0
            }), origin.Y + (node.Anchor switch
            {
                "bottomLeft" or "bottomCenter" or "bottomRight" => dy,
                "centerLeft" or "center" or "centerRight" => dy / 2,
                _ => 0
            }));
            _widgetTarget = next;
            if (PlaceCard(_playabilityFrame, ClampPosition(_playabilityCard, next.X, next.Y)))
            {
                CardBoundsChanged?.Invoke();
                SkinWidgetPositionChanged?.Invoke();
            }
        }

        void SizeChanged(object sender, SizeChangedEventArgs args) => SizeCell();
        scope.OnReset(() =>
        {
            cell.LayoutUpdated -= Arranged;
            _playabilityCard.SizeChanged -= SizeChanged;
            SkinWidgetPositionChanged -= SizeCell;
            if (_widgetAnchor != cell) return;
            _widgetAnchor = null;
            _widgetTarget = null;
            if (!_draggingPlayability && !HasManualWidgetPosition)
            {
                PlaceCard(_playabilityFrame, ClampPosition(_playabilityCard, OuterPaddingX, OuterPaddingTop));
                CardBoundsChanged?.Invoke();
            }
        });
        cell.LayoutUpdated += Arranged;
        _playabilityCard.SizeChanged += SizeChanged;
        SkinWidgetPositionChanged += SizeCell;
        SizeCell();
        return cell;
    }

    internal Rect SkinWidgetBounds(FrameworkElement page)
    {
        double height = _playabilityFrame.ActualHeight;
        double bottom = Math.Min(ActualHeight - 10, MaxTopForCard(ActualHeight, height) + height);
        return _stage.TransformToVisual(page).TransformBounds(
            new Rect(12, 10, Math.Max(0, ActualWidth - 24), Math.Max(0, bottom - 10)));
    }

    private static bool PlaceCard(Border frame, Point target)
    {
        bool changed = false;
        double left = Canvas.GetLeft(frame), top = Canvas.GetTop(frame);
        if (!double.IsFinite(left) || Math.Abs(left - target.X) > .01)
        {
            Canvas.SetLeft(frame, target.X);
            changed = true;
        }
        if (!double.IsFinite(top) || Math.Abs(top - target.Y) > .01)
        {
            Canvas.SetTop(frame, target.Y);
            changed = true;
        }
        return changed;
    }
}
