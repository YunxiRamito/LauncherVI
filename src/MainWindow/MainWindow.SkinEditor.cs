using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly SkinEditorStore _skinLayoutStore = new();
    private SkinEditorModel? _skinEditorDraft;
    private SkinEditorPage? _skinEditorPage;
    private string? _skinEditorSelection;
    private bool _skinEditorMeasureQueued;
    private bool _skinEditorAnchorQueued;
    private SkinEditorOverlay? _skinEditorOverlay;
    private bool SkinEditorOpen => _skinEditorOverlay is not null;

    private static string SkinEditorPath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
        const string name = "skin-layouts.json";
        return !string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory)
            ? Path.Combine(directory, name) : LauncherSettingsPaths.Current(name);
    }

    private sealed class SkinEditorPage(SkinEditorScope scope, FrameworkElement root, List<SkinEditorSlot> slots)
    {
        internal SkinEditorScope Scope = scope;
        internal readonly FrameworkElement Root = root;
        internal readonly List<SkinEditorSlot> Slots = slots;
        internal readonly List<SkinEditorSlot> Visible = new();
        internal readonly List<SkinFrame> Reserved = new();
        internal readonly HashSet<ScrollViewer> Viewers = new();
        internal Microsoft.UI.Xaml.Media.Animation.Storyboard? Motion;
        internal bool FocusOnReady;
    }

    private sealed class SkinEditorSlot(string id, FrameworkElement element, bool editable = true,
        LauncherWidgetsSurface? widget = null)
    {
        internal readonly string Id = id;
        internal readonly FrameworkElement Element = element;
        internal SkinFrame Source, Area, Viewport, Current;
        internal ScrollViewer? Viewer;
        internal long VisibilityToken;
        internal bool IsAdjusted => _transform is not null;
        private CompositeTransform? _transform;
        private Transform? _applied;
        private TranslateTransform? _nativeOffset;

        internal void Restore()
        {
            if (_transform is null) return;
            // The host can replace a transform mid-transition. Do not remove one
            // installed by another feature or clear the control's original style.
            bool owned = ReferenceEquals(Element.RenderTransform, _applied);
            if (_applied is TransformGroup group) group.Children.Clear();
            if (owned)
            {
                if (_nativeOffset != null) Element.RenderTransform = _nativeOffset;
                else Element.ClearValue(UIElement.RenderTransformProperty);
            }
            _transform = null;
            _applied = _nativeOffset = null;
        }

        internal bool Measure(FrameworkElement page, SkinFrame viewport)
        {
            Source = default;
            Viewer = null;
            if (!Element.IsLoaded || Element.XamlRoot is null || Element.XamlRoot != page.XamlRoot ||
                Element.ActualWidth < 1 || Element.ActualHeight < 1)
                return false;

            var area = viewport;
            for (DependencyObject? ancestor = Element; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            {
                if (ancestor is not FrameworkElement item) continue;
                if (item.Visibility != Visibility.Visible) return false;
                if (item != Element && item is ScrollViewer viewer) Viewer ??= viewer;
                if (item != Element && (item is ScrollViewer || item.Clip is not null))
                    area = area.Intersect(Bounds(item, page));
            }
            if (widget is not null)
            {
                var safe = widget.SkinWidgetBounds(page);
                area = area.Intersect(new SkinFrame(safe.X, safe.Y, safe.Width, safe.Height));
            }
            Viewport = Area = area;
            // Saved offsets belong to the scrollable document. The viewport clips the
            // editor handles, but must not clamp controls as they scroll past an edge.
            if (Viewer is { ScrollableHeight: > 0, ViewportHeight: > 0 } scroller)
            {
                var bounds = Bounds(scroller, page);
                double scale = bounds.Height / scroller.ViewportHeight;
                Area = area with
                {
                    Y = bounds.Y - scroller.VerticalOffset * scale,
                    Height = scroller.ExtentHeight * scale
                };
            }
            Source = Current = Bounds(Element, page);
            if (!editable || widget?.HasManualWidgetPosition == true ||
                !Area.Usable || !Source.Usable || !Area.Covers(Source) ||
                Element.Projection != null || Element.Transform3D != null) return false;
            // The home title has a dedicated entrance offset. Keep that same
            // transform alive so its storyboard and our placement remain independent.
            if (Id == "home.title" && Element.RenderTransform is TranslateTransform) return true;
            return Element.ReadLocalValue(UIElement.RenderTransformProperty) == DependencyProperty.UnsetValue &&
                (Element.RenderTransform == null || Element.RenderTransform is MatrixTransform { Matrix.IsIdentity: true });
        }

        internal static SkinFrame Bounds(FrameworkElement item, FrameworkElement relative)
        {
            var rect = item.TransformToVisual(relative).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
            return new SkinFrame(rect.X, rect.Y, rect.Width, rect.Height);
        }

        internal void Present(SkinEditorPlacement placement)
        {
            if (placement.Offset == SkinEditorOffset.Identity)
            {
                Restore();
                Current = Source;
                return;
            }
            var scale = placement.Offset.Scale;
            var origin = Element.RenderTransformOrigin;
            var transform = _transform ?? new CompositeTransform();
            // The page can sit inside a Viewbox. Map the screen delta back to
            // this element's own units, keeping the authored transform origin.
            transform.TranslateX = Element.ActualWidth *
                ((placement.Frame.X - Source.X) / Source.Width + (scale - 1) * origin.X);
            transform.TranslateY = Element.ActualHeight *
                ((placement.Frame.Y - Source.Y) / Source.Height + (scale - 1) * origin.Y);
            transform.ScaleX = transform.ScaleY = scale;
            if (_transform is null)
            {
                Transform applied = transform;
                if (Id == "home.title" && Element.RenderTransform is TranslateTransform native)
                {
                    applied = new TransformGroup { Children = { transform, native } };
                    _nativeOffset = native;
                }
                Element.RenderTransform = applied;
                _applied = applied;
                _transform = transform;
            }
            Current = placement.Frame;
        }
    }

    // Called by the layout host only for approved, non-nested content slots.
    // Navigation chrome, launch confirmations and emergency-update UI never enter this list.
    private void ApplySkinEditorPresentation(string themeId, int layoutVersion, string page,
        FrameworkElement pageRoot, IReadOnlyDictionary<string, FrameworkElement> slots)
    {
        if (_closed) return;
        if (_skinEditorPage != null) ResetSkinEditorPresentation();
        var scope = SkinEditorScope.For(themeId, layoutVersion, page,
            pageRoot.ActualWidth > 0 ? pageRoot.ActualWidth : ScaledContent.Width);
        if (!scope.Valid || _highContrast) { CloseSkinEditor(); return; }
        if (_skinEditorOverlay is { } active && (active.Theme != themeId || active.Version != layoutVersion))
            CloseSkinEditor();

        var targets = slots.Where(x => SkinEditorScope.Identifier(x.Key))
            .OrderBy(x => x.Key == "home.launch" ? 0 : 1)
            .Take(64).Select(x => new SkinEditorSlot(x.Key, x.Value,
                widget: x.Key == "home.widgets" && _widgetsSurface?.SkinWidgetFrame == x.Value ? _widgetsSurface : null))
            .ToList();
        // These fixed controls are outside the editable set. Reserve their
        // bounds when they appear, including on the way back from a launch.
        if (page == "home")
            foreach (var item in new FrameworkElement[] { AiAssistantButton, ParamsButton, LaunchProgressCard,
                LaunchBuilds, LaunchShelf, SelectedFps })
                targets.Add(new SkinEditorSlot(string.Empty, item, editable: false));
        if (page.StartsWith("settings.", StringComparison.Ordinal))
        {
            // Reserve sibling rows in native settings lists. They can be
            // controls that a theme has no authority to move or obscure.
            var panels = slots.Values.Where(item => !string.IsNullOrEmpty(item.Name))
                .Select(item => item.Parent).OfType<StackPanel>().Distinct();
            foreach (var item in panels.SelectMany(panel => panel.Children.OfType<FrameworkElement>())
                .Except(slots.Values).Take(64))
                targets.Add(new SkinEditorSlot(string.Empty, item, editable: false));
        }
        _skinEditorPage = new SkinEditorPage(scope, pageRoot, targets) { FocusOnReady = SkinEditorOpen };
        _skinLayoutStore.Load(SkinEditorPath());
        ContentViewport.SizeChanged += SkinEditorSizeChanged;
        pageRoot.SizeChanged += SkinEditorSizeChanged;
        pageRoot.Loaded += SkinEditorElementReady;
        foreach (var slot in targets)
        {
            slot.Element.SizeChanged += SkinEditorSizeChanged;
            slot.Element.Loaded += SkinEditorElementReady;
            slot.VisibilityToken = slot.Element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
                (_, _) => QueueSkinEditorMeasure());
        }
        QueueSkinEditorMeasure();
    }

    private void ResetSkinEditorPresentation()
    {
        CancelSkinGesture(remeasure: false);
        if (_skinEditorPage is not { } page) return;
        _skinEditorPage = null;
        if (page.Motion != null) page.Motion.Completed -= SkinEditorMotionEnded;
        foreach (var viewer in page.Viewers) viewer.ViewChanged -= SkinEditorScrolled;
        ContentViewport.SizeChanged -= SkinEditorSizeChanged;
        page.Root.SizeChanged -= SkinEditorSizeChanged;
        page.Root.Loaded -= SkinEditorElementReady;
        foreach (var slot in page.Slots)
        {
            slot.Element.SizeChanged -= SkinEditorSizeChanged;
            slot.Element.Loaded -= SkinEditorElementReady;
            slot.Element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, slot.VisibilityToken);
            slot.Restore();
        }
        if (!_closed && page.Scope.Page == "home") QueueSkinEditorHomeGeometry();
        if (SkinEditorOpen)
        {
            if (_skinEditorOverlay is { } overlay)
                foreach (var child in overlay.Canvas.Children) child.Visibility = Visibility.Collapsed;
            // A normal page transition or layout refresh will install its new
            // presentation synchronously; switching to native UI leaves it empty.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_skinEditorPage is null) CloseSkinEditor();
            });
        }
    }

    private void SkinWidgetPositionChanged()
    {
        if (_closed || _skinEditorPage is not { Scope.Page: "home" } page ||
            PluginSurfaceHost.Content is not LauncherWidgetsSurface widget) return;
        if (widget.HasManualWidgetPosition)
            page.Slots.FirstOrDefault(slot => slot.Element == widget.SkinWidgetFrame)?.Restore();
        if (SkinEditorOpen || _skinLayoutStore.Saved.HasScope(page.Scope))
            QueueSkinEditorMeasure();
    }

    // Canvas positions and render transforms do not produce SizeChanged. Batch
    // moving anchors on the dispatcher just like the native overlay geometry.
    private void QueueSkinEditorHomeGeometry()
    {
        if (_closed) return;
        QueueSyncOverlayGeometry();
        if (_skinEditorAnchorQueued) return;
        _skinEditorAnchorQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _skinEditorAnchorQueued = false;
            if (!_closed) SyncRepositoryPickerAnchor();
        });
    }

    private void SkinEditorSizeChanged(object sender, SizeChangedEventArgs args) => QueueSkinEditorMeasure();
    private void SkinEditorElementReady(object sender, RoutedEventArgs args) => QueueSkinEditorMeasure();

    private void SkinEditorScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate && _skinEditorPage is { } page &&
            (SkinEditorOpen || _skinLayoutStore.Saved.HasScope(page.Scope)))
            QueueSkinEditorMeasure();
    }

    private void SkinEditorMotionEnded(object? sender, object args)
    {
        if (_skinEditorPage?.Motion is not { } motion) return;
        motion.Completed -= SkinEditorMotionEnded;
        _skinEditorPage.Motion = null;
        QueueSkinEditorMeasure();
    }

    private void QueueSkinEditorMeasure()
    {
        if (_skinEditorMeasureQueued || _closed) return;
        _skinEditorMeasureQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _skinEditorMeasureQueued = false;
            if (_closed || _skinEditorPage is not { } page) return;
            CancelSkinGesture(remeasure: false);
            MeasureSkinEditor(page);
        });
    }

    private void MeasureSkinEditor(SkinEditorPage page)
    {
        bool adjustedBefore = page.Slots.Any(slot => slot.IsAdjusted);
        foreach (var slot in page.Slots) slot.Restore();
        page.Visible.Clear();
        page.Scope = SkinEditorScope.For(page.Scope.Theme, page.Scope.LayoutVersion, page.Scope.Page,
            page.Root.ActualWidth > 0 ? page.Root.ActualWidth : ScaledContent.Width);
        var model = _skinEditorDraft ?? _skinLayoutStore.Saved;
        page.Reserved.Clear();
        if (page.Root.IsLoaded && page.Root.XamlRoot == Root.XamlRoot && (SkinEditorOpen || model.HasScope(page.Scope)))
        {
            var viewport = new SkinFrame(0, 0, page.Root.ActualWidth, page.Root.ActualHeight);
            if (SkinEditorOpen && _pageMotion is { } motion && page.Motion != motion)
            {
                if (page.Motion != null) page.Motion.Completed -= SkinEditorMotionEnded;
                page.Motion = motion;
                motion.Completed += SkinEditorMotionEnded;
            }
            if (SettingsRail.IsLoaded && SettingsRail.XamlRoot == page.Root.XamlRoot &&
                SettingsRail.Visibility == Visibility.Visible && SettingsRail.IsHitTestVisible)
            {
                var rail = SkinEditorSlot.Bounds(SettingsRail, page.Root);
                if (rail.Right > 0 && rail.Right < viewport.Width)
                    viewport = new(rail.Right, 0, viewport.Width - rail.Right, viewport.Height);
            }
            var measured = new List<SkinEditorSlot>();
            foreach (var slot in page.Slots)
            {
                try
                {
                    if (slot.Measure(page.Root, viewport)) measured.Add(slot);
                    else if (slot.Source.Usable && slot.Source.Intersect(slot.Viewport) is { Usable: true } reserved)
                        page.Reserved.Add(reserved);
                    if (slot.Viewer is { } viewer && page.Viewers.Add(viewer))
                        viewer.ViewChanged += SkinEditorScrolled;
                }
                catch (Exception error) when (SkinEditorVisualChanged(error))
                {
                    // A page switch may detach the slot between Loaded and this layout pass.
                }
            }
            var saved = SkinEditorGeometry.Resolve(measured.Select(s =>
                (s.Id, s.Source, s.Area, model.Get(new(page.Scope, s.Id)))).ToArray(), page.Reserved,
                measured.ToDictionary(s => s.Id, s => s.Viewport, StringComparer.Ordinal));
            foreach (var slot in measured)
            {
                if (saved.TryGetValue(slot.Id, out var value)) TryShowSkinPlacement(slot, value);
                if (slot.Viewport.Covers(slot.Current)) page.Visible.Add(slot);
                else if (slot.Current.Intersect(slot.Viewport) is { Usable: true } edge) page.Reserved.Add(edge);
            }
        }
        if (page.Scope.Page == "home" && (adjustedBefore || page.Visible.Any(slot => slot.IsAdjusted)))
        {
            if (!SkinEditorOpen)
            {
                _spatialCentersValid = false;
                UpdateFocusTargets();
            }
            QueueSkinEditorHomeGeometry();
        }
        RenderSkinEditor();
        if (page.FocusOnReady && _skinEditorOverlay is { } overlay && overlay.Layer.IsLoaded && page.Motion is null)
        {
            page.FocusOnReady = false;
            overlay.Cancel.Focus(FocusState.Programmatic);
        }
    }

    private static bool SkinEditorVisualChanged(Exception error) =>
        error is InvalidOperationException or ArgumentException or COMException;

    private bool TryShowSkinPlacement(SkinEditorSlot slot, SkinEditorPlacement value)
    {
        try
        {
            slot.Present(value);
            if (SkinEditorOpen && _skinEditorPage?.Scope.Page == "home") QueueSkinEditorHomeGeometry();
            return true;
        }
        catch (Exception error) when (SkinEditorVisualChanged(error)) { return false; }
    }

    private void OpenSkinEditor()
    {
        if (_closed || _exitRequested || SkinEditorOpen || Root.XamlRoot is null || RequiredUpdateBlocking ||
            _startupHomePending || _launchLoadingScreenOpen || _themePlaybackHidesCaption ||
            TransientOverlayOpen || _customRepositoryDialogOpen) return;
        if (_skinEditorPage is not { } page || _highContrast)
        {
            ShowLauncherNotice("skin-layout", _text.Get("skinEditTitle"), _text.Get("skinEditUnavailable"));
            return;
        }
        if (!_skinLayoutStore.Load(SkinEditorPath(), refresh: true))
        {
            ShowLauncherNotice("skin-layout", _text.Get("skinEditTitle"), _text.Get("skinEditReadFailed"));
            return;
        }
        _skinEditorDraft = _skinLayoutStore.Saved.Fork();
        _skinEditorOverlay = CreateSkinEditorOverlay(page.Scope);
        Root.Children.Add(_skinEditorOverlay.Layer);
        QueueSkinEditorMeasure();
        PlayThemeSound("selected");
    }

    private void CommitSkinEditor()
    {
        if (_skinEditorDraft is not { } draft || _skinEditorOverlay is not { } overlay) return;
        CancelSkinGesture(remeasure: false);
        if (!draft.Equivalent(_skinLayoutStore.Saved) &&
            !_skinLayoutStore.Save(SkinEditorPath(), draft, LauncherPaths.WriteAllTextAtomic))
        {
            overlay.Hint.Text = _text.Get("skinEditSaveFailed");
            return;
        }
        EndSkinEditor(applied: true);
    }

    private void CloseSkinEditor() => EndSkinEditor(applied: false);

    private void EndSkinEditor(bool applied)
    {
        if (_skinEditorOverlay is not { } overlay) return;
        CancelSkinGesture(remeasure: false);
        _skinEditorOverlay = null;
        _skinEditorDraft = null;
        _skinEditorSelection = null;
        overlay.ResetMenu.Hide();
        overlay.Layer.IsHitTestVisible = false;
        if (_skinEditorPage is { } page && !_closed) MeasureSkinEditor(page);
        HideSkinEditorOverlay(overlay);
        if (!_closed && !RequiredUpdateBlocking && !_exitRequested)
        {
            if (overlay.PreviousFocus is { IsLoaded: true, Visibility: Visibility.Visible } focus)
                focus.Focus(FocusState.Programmatic);
            PlayThemeSound(applied ? "selected" : "back");
        }
    }
}
