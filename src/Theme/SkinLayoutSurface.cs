using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

/// <summary>The author can arrange only children of this body layer. It has its own clipping and
/// stacking context below system dialogs and never participates in title-bar hit testing.</summary>
internal sealed class SkinLayoutSurface : Panel
{
    private readonly List<SkinLayoutNode> _nodes = [];
    private readonly RectangleGeometry _clip = new();
    private FrameworkElement? _launch;
    private Grid? _launchCell;

    internal SkinLayoutSurface() => Clip = _clip;

    internal Grid ReserveLaunch(FrameworkElement host)
    {
        // Let the authored grid/stack place a measuring cell. Keep the actual launch group
        // above sibling controls and outside its ancestors' clipping rectangles.
        _launch = host;
        Canvas.SetZIndex(host, 128);
        return _launchCell = new Grid { MinWidth = 192, MinHeight = 44, IsHitTestVisible = false };
    }

    internal void CompleteLayout()
    {
        if (_launch is not null) Children.Add(_launch);
    }

    internal void Add(SkinLayoutNode node, FrameworkElement child)
    {
        _nodes.Add(node);
        Children.Add(child);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // An overlay never increases the size of the native page, including during its initial measure.
        for (int i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            var limit = SkinLayoutBounds.Fit(node, availableSize.Width, availableSize.Height, availableSize.Width, availableSize.Height);
            Children[i].Measure(new Size(limit.Width, limit.Height));
        }
        _launch?.Measure(availableSize);
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _clip.Rect = new Rect(0, 0, finalSize.Width, finalSize.Height);
        for (int i = 0; i < _nodes.Count; i++)
        {
            var child = Children[i];
            var size = child.DesiredSize;
            var target = SkinLayoutBounds.Fit(_nodes[i], finalSize.Width, finalSize.Height, size.Width, size.Height);
            child.Arrange(new Rect(target.X, target.Y, target.Width, target.Height));
        }
        if (_launch is not null && _launchCell is not null)
        {
            var cell = _launchCell.TransformToVisual(this).TransformPoint(default);
            var target = SkinLayoutBounds.FitLaunch(finalSize.Width, finalSize.Height, cell.X, cell.Y,
                _launchCell.ActualWidth, _launchCell.ActualHeight);
            _launch.Arrange(new Rect(target.X, target.Y, target.Width, target.Height));
        }
        return finalSize;
    }
}

internal sealed record SkinLayoutSlot(FrameworkElement Element, FrameworkElement Face,
    bool Editable = true, TextBlock? Label = null, Action<SkinLayoutScope, Brush>? ApplyInk = null,
    Panel? SourcePanel = null, UIElement? VisibilityOwner = null);

/// <summary>Reverses only values installed by this layout. A later native state change wins.</summary>
internal sealed class SkinLayoutScope : IDisposable
{
    private readonly Stack<Action> _undo = new();
    private sealed class NativeSize(bool ownsWidth)
    {
        internal bool OwnsWidth { get; } = ownsWidth;
        internal double? Width;
        internal Thickness? Margin;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, NativeSize> Moved = new();

    // Keep the native breakpoint's *latest* values for a restore after the user resizes.
    internal static void NativeMargin(FrameworkElement element, Thickness margin)
    {
        if (Moved.TryGetValue(element, out var size)) size.Margin = margin;
        else element.Margin = margin;
    }

    internal static void NativeWidth(FrameworkElement element, double width)
    {
        if (Moved.TryGetValue(element, out var size) && size.OwnsWidth) size.Width = width;
        else element.Width = width;
    }

    internal void OnReset(Action action) => _undo.Push(action);

    // Called only after the launch dock has moved. A rejected slot keeps its native alignment.
    internal void AlignLaunchMessages(SkinLayoutNode node, TextBlock hint, Button taskWarning, Button installWarning)
    {
        if (node.Anchor != "center") return;
        Set(hint, TextBlock.TextAlignmentProperty, TextAlignment.Center);
        Set(taskWarning, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        Set(installWarning, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
    }

    internal void Set(DependencyObject target, DependencyProperty property, object value)
    {
        object original = SkinLiquidLens.Underlying(target.ReadLocalValue(property));
        if (Equals(original, value)) return;
        // Don't overwrite a binding. It cannot be rebuilt by writing back its evaluated value.
        if (original != DependencyProperty.UnsetValue && original is not null &&
            !value.GetType().IsInstanceOfType(original) && !(value is Brush && original is Brush)) return;
        target.SetValue(property, value);
        OnReset(() =>
        {
            if (!Equals(SkinLiquidLens.Underlying(target.ReadLocalValue(property)), value)) return;
            if (original == DependencyProperty.UnsetValue) target.ClearValue(property);
            else target.SetValue(property, original);
        });
    }

    internal void Reorder(Panel parent, Func<UIElement, int?> ordinal)
    {
        var before = parent.Children.ToArray();
        var after = SkinLayoutBounds.Order(before, ordinal);
        if (before.SequenceEqual(after)) return;
        void Place(UIElement[] target)
        {
            for (int i = 0; i < target.Length; i++)
            {
                int current = parent.Children.IndexOf(target[i]);
                if (current < 0 || current == i) continue;
                parent.Children.RemoveAt(current);
                parent.Children.Insert(Math.Min(i, parent.Children.Count), target[i]);
            }
        }
        OnReset(() => Place(before));
        Place(after);
    }

    // Move the existing component as a unit so all its automation IDs, validation, handlers,
    // dynamic state, focus targets and native safety checks survive both adoption and restoration.
    internal Grid? Move(SkinLayoutSlot slot, Grid destination, SkinLayoutNode node)
    {
        var element = slot.Element;
        // A ScrollViewer can own the content before WinUI connects its visual tree.
        // Only use a host-supplied panel, and verify membership before moving anything.
        if (Moved.TryGetValue(element, out _) || (element.Parent ?? slot.SourcePanel) is not Panel parent ||
            (slot.SourcePanel is { } source && source != parent)) return null;
        int index = parent.Children.IndexOf(element);
        if (index < 0) return null;
        var holder = new Grid();
        // Preserve visibility inherited from the original tree. For example, a moved
        // settings category must leave the page while search results take its place.
        var ancestors = new List<UIElement>();
        for (DependencyObject? current = parent; current is not null && current != destination;
            current = VisualTreeHelper.GetParent(current) ?? (current as FrameworkElement)?.Parent)
        {
            if (current is UIElement visual) ancestors.Add(visual);
        }
        if (slot.VisibilityOwner is { } owner && !ancestors.Contains(owner))
            ancestors.Add(owner);
        void SyncVisibility(DependencyObject? sender, DependencyProperty? property) =>
            holder.Visibility = ancestors.All(item => item.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        foreach (var ancestor in ancestors)
        {
            long token = ancestor.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, SyncVisibility);
            OnReset(() => ancestor.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token));
        }
        SyncVisibility(null, null);
        parent.Children.RemoveAt(index);
        OnReset(() =>
        {
            holder.Children.Remove(element);
            if (element.Parent is null) parent.Children.Insert(Math.Min(index, parent.Children.Count), element);
        });
        // Respect the native size unless an explicit skin size or stretch was requested.
        var native = new NativeSize(node.Width.HasValue || node.Anchor == "stretch");
        Moved.Add(element, native);
        OnReset(() =>
        {
            Moved.Remove(element);
            if (native.Width.HasValue) element.Width = native.Width.Value;
            if (native.Margin.HasValue) element.Margin = native.Margin.Value;
        });
        if (native.OwnsWidth) Set(element, FrameworkElement.WidthProperty, double.NaN);
        if (node.Height.HasValue || node.Anchor == "stretch") Set(element, FrameworkElement.HeightProperty, double.NaN);
        Set(element, FrameworkElement.MarginProperty, new Thickness(0));
        Set(element, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        Set(element, FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        holder.Children.Add(element);
        return holder;
    }

    public void Dispose()
    {
        while (_undo.TryPop(out var action))
        {
            try { action(); }
            catch (Exception error)
            {
                // A child can have been unloaded independently during shutdown. Keep restoring siblings.
                Engine.LauncherLog.Write("theme", $"Layout restoration: {error.GetType().Name}");
            }
        }
    }
}
