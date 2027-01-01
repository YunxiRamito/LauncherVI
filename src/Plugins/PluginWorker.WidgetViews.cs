using System.Runtime.InteropServices;
using LauncherVI.Plugins;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

internal interface IIsolatedWidgetView : IWidgetView
{
    void Bind(Border card, Canvas stage, Func<bool> canDrag, Action<Point, bool?> drag);
}

internal sealed partial class PluginWorker
{
    private const string HostProperty = "LauncherVI.IsolatedView.Host";
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint hwnd, string name);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int command);

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);

    // Windows can raise the host without sending WM_WINDOWPOSCHANGING. Put only our own
    // HWND back behind the displaced group before painting. Never wait for a worker.
    internal static void PreserveViewStack(nint host, nint position)
    {
        const int NoZOrder = 0x4;
        if (position == 0 ||
            (Marshal.ReadInt32(position, 2 * IntPtr.Size + 4 * sizeof(int)) & NoZOrder) != 0)
            return;
        nint last = 0, cursor = host;
        for (int i = 0; i < 128; i++)
        {
            cursor = GetWindow(cursor, 2); // GW_HWNDNEXT
            if (cursor == 0 || cursor == host) break;
            // A shown off-screen render target can sit between the launcher and its views.
            if (!IsWindowVisible(cursor) || MonitorFromWindow(cursor, 0) == 0) continue;
            if (GetProp(cursor, HostProperty) != host) break;
            last = cursor;
        }
        if (last != 0)
            SetWindowPos(host, last, 0, 0, 0, 0, 0x213); // no activate, move, size or owner reorder
    }

    private sealed record ViewPlacement(long Session, long Host, int X, int Y, int Width, int Height,
        double Scale, bool Visible, bool Motion, string Theme, bool Remove = false, int ClientWidth = 0, int ClientHeight = 0, bool Dark = false, bool Horizon = false,
        Dictionary<string, uint>? Brushes = null, string Instance = "", long Revision = 0,
        int ScreenX = 0, int ScreenY = 0, long Focus = 0, Cutout[]? Covered = null, bool Overlay = false, ViewAnchor[]? Anchors = null, bool CanDrag = false, long Dismiss = 0);
    private sealed record ViewAnchor(string Id, Rect Bounds);
    private readonly record struct Cutout(int Left, int Top, int Right, int Bottom);
    private int _workerPid;
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Windows.Graphics.PointInt32 point);
    private sealed record ViewResult(long Session, double Height, bool Fallback, bool Front, DragState? Drag = null, bool Ready = false, bool Interactive = false, long PopupId = 0);
    private sealed record DragState(double X, double Y, bool? Commit = null);

    private readonly Dictionary<string, Func<IWidgetView>> _factories = [];
    private readonly Dictionary<long, ViewSlot> _slots = [];
    private long _session;
    private Func<IWidgetView> ViewFactory(Card card)
    {
        if (!_factories.TryGetValue(card.Id, out var factory))
            _factories[card.Id] = factory = () => new ViewSlot(this, card, ++_session);
        return factory;
    }

    private void ApplyView(ViewResult result)
    {
        if (!_token.IsCancellationRequested && _slots.TryGetValue(result.Session, out var slot))
            slot.Apply(result);
    }

    // Never parent an HWND across processes. A hung plugin must not share the shell's input queue.
    private sealed class ViewSlot : IIsolatedWidgetView
    {
        private readonly PluginWorker _owner;
        private readonly string _id;
        private readonly bool _overlaySlot;
        private readonly long _session;
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private ViewPlacement? _last;
        private WidgetViewContext? _context;
        private int _pending;
        private bool _ready;
        private bool _confirmHidden;
        private UIElement? _escapeRoot;
        private long _dismiss, _popupId;
        private void RouteEscape(UIElement? root)
        {
            if (_escapeRoot == root) return;
            if (_escapeRoot != null) _escapeRoot.PreviewKeyDown -= DismissPopup;
            _escapeRoot = root;
            if (root != null) root.PreviewKeyDown += DismissPopup;
        }
        private void DismissPopup(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Escape || e.KeyStatus.WasKeyDown ||
                _last?.Visible != true || _owner._token.IsCancellationRequested) return;
            _dismiss = _popupId;
            e.Handled = true;
        }
        private readonly Queue<Request> _startupCommands = new();
        private long _commandDeadline;
        private int _ticks;
        private long _focus;
        private Border? _card;
        private Canvas? _stage;
        private Func<bool>? _canDrag;
        private Action<Point, bool?>? _drag;
        private bool _dragging;
        private void CancelDrag()
        {
            if (_dragging) _drag?.Invoke(default, false);
            _dragging = false;
        }
        public void Bind(Border card, Canvas stage, Func<bool> canDrag, Action<Point, bool?> drag)
        {
            _card = card;
            _stage = stage;
            _canDrag = canDrag;
            _drag = drag;
        }
        private long _revision;
        private Dictionary<string, uint>? _brushes;
        internal Task<byte[]?> Font(string pack, string file) =>
            _context?.ReadThemeFontAsync?.Invoke(pack, file, _owner._token) ?? Task.FromResult<byte[]?>(null);
        public FrameworkElement Root { get; }

        internal ViewSlot(PluginWorker owner, Card? card, long session)
        {
            _owner = owner;
            _id = card?.Id ?? "";
            _overlaySlot = card == null;
            _session = session;
            _owner._slots.Add(session, this);
            _timer.Tick += Tick;
            if (card == null)
            {
                Root = new Grid { IsHitTestVisible = false };
                _timer.Start();
                return;
            }
            Root = new Grid { IsTabStop = true, Height = double.IsFinite(card.Height) ? Math.Clamp(card.Height, 1, 1024) : 100,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Root, card.Title);
            Root.KeyDown += (_, e) =>
            {
                if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.F6)
                    || e.KeyStatus.WasKeyDown || _owner._token.IsCancellationRequested || _last?.Visible != true) return;
                AllowSetForegroundWindow(_owner._workerPid);
                _focus++;
                e.Handled = true;
            };
        }
        public bool Update(UiNode body, WidgetViewContext context)
        {
            _context = context;
            _revision++;
            _brushes = null;
            _last = null;
            _timer.Start();
            return !_owner._token.IsCancellationRequested;
        }
        public void Dispose()
        {
            _timer.Stop();
            _timer.Tick -= Tick;
            if (!_owner._slots.Remove(_session)) return;
            CancelDrag();
            RouteEscape(null);
            _startupCommands.Clear();
            _context = null;
            _owner.Notify(new("view", _id, Placement: new(_session, 0, 0, 0, 0, 0, 1, false, false, "", true, Overlay: _overlaySlot)));
        }
        internal void Apply(ViewResult result)
        {
            _pending--;
            _popupId = result.PopupId;
            RouteEscape(_popupId != 0 && _last?.Visible == true ? Root.XamlRoot?.Content : null);
            if (_overlaySlot && _pending == 0) _ready = result.Ready;
            if (_overlaySlot && _trace && _interactive != result.Interactive)
            {
                _interactive = result.Interactive;
                LauncherLog.Write("plugins", $"Overlay session {_session} ready={_ready} interactive={result.Interactive}");
            }
            if (result.Fallback) { _context?.ShowFallback(); Dispose(); return; }
            if (!_overlaySlot && result.Height is > 0 and <= 1024 && Math.Abs(Root.Height - result.Height) > .5)
                Root.Height = result.Height;
            if (result.Front) _context?.BringToFront();
            if (result.Drag is { } delta && _canDrag?.Invoke() == true && _last?.Visible == true &&
                double.IsFinite(delta.X) && double.IsFinite(delta.Y))
            {
                _dragging = delta.Commit == null;
                _drag?.Invoke(new Point(delta.X, delta.Y), delta.Commit);
            }
            else CancelDrag();
        }
        private readonly bool _trace = Environment.GetEnvironmentVariable("LAUNCHER_VI_TRACE_OVERLAY") == "1";
        private bool? _interactive;
        internal bool DeferCommand(Request command)
        {
            if (!_dispatcher.HasThreadAccess || _owner._token.IsCancellationRequested) return false;
            if (Root.IsLoaded) QueuePlacement(immediate: true);
            if (_trace) LauncherLog.Write("plugins", $"Overlay session {_session} loaded={Root.IsLoaded} ready={_ready} pending={_pending} anchors={_last?.Anchors?.Length}");
            if (_ready && _startupCommands.Count == 0) return false;
            if (_startupCommands.Count == 0) _commandDeadline = Environment.TickCount64 + 1500;
            if (_startupCommands.Count < 32) _startupCommands.Enqueue(command);
            else LauncherLog.Write("plugins", "Overlay command queue full");
            return true;
        }
        private void Tick(object? sender, object args)
        {
            if (_owner._token.IsCancellationRequested) { Dispose(); return; }
            if (_pending > 0 || (!_overlaySlot && _context == null)) return;
            if (_startupCommands.Count > 0)
            {
                if (Environment.TickCount64 < _commandDeadline) QueuePlacement(immediate: true);
                // Dispatch exactly once, after the worker has acknowledged the first
                // visible layout. Never hold non-visual commands indefinitely.
                if ((_ready && _pending == 0) || Environment.TickCount64 >= _commandDeadline)
                    while (_startupCommands.TryDequeue(out var command)) _owner.Notify(command);
                return;
            }
            QueuePlacement(immediate: false);
        }
        private void QueuePlacement(bool immediate)
        {
            try
            {
                var placement = Locate(_context);
                // Reattaching the shell can briefly unload its overlay. Do not tear down
                // the worker's open popup on a single missing layout sample.
                if (_overlaySlot && !immediate && !placement.Visible && _last?.Visible == true && !_confirmHidden)
                {
                    _confirmHidden = true;
                    return;
                }
                if (!immediate || placement.Visible) _confirmHidden = false;
                if (immediate && (!placement.Visible || (placement == _last && (_ready || _pending > 0)))) return;
                if (!immediate && !_dragging && _last == placement && (!placement.Visible || ++_ticks < 5)) return;
                _ticks = 0;
                if (_overlaySlot && placement != _last) _ready = false;
                _pending++;
                _last = placement;
                _owner.Notify(new("view", _id, Placement: placement));
            }
            catch (Exception e)
            {
                LauncherLog.Write("plugins", $"Widget placement: {e.Message}");
                _context?.ShowFallback();
                Dispose();
            }
        }
        // Mirror only this plugin's own declarative buttons. No text, values or other plugins' controls cross the pipe.
        private ViewAnchor[]? Anchors(FrameworkElement shell)
        {
            if (!_overlaySlot || shell.FindName("PluginSurfaceHost") is not ContentControl
                { Content: LauncherWidgetsSurface surface }) return null;
            List<ViewAnchor> anchors = [];
            int budget = 512;
            void Visit(DependencyObject node, int depth)
            {
                if (--budget < 0 || depth > 32 || node is UIElement { Visibility: Visibility.Collapsed }) return;
                if (node is Button button)
                {
                    var id = AutomationProperties.GetAutomationId(button);
                    if (id is { Length: > 0 and <= 128 } && button.ActualWidth > 0 && button.ActualHeight > 0)
                        anchors.Add(new(id, button.TransformToVisual(shell).TransformBounds(new Rect(default, button.RenderSize))));
                    return;
                }
                for (int i = 0, n = VisualTreeHelper.GetChildrenCount(node); i < n && budget > 0 && anchors.Count < 64; i++)
                    Visit(VisualTreeHelper.GetChild(node, i), depth + 1);
            }
            foreach (var body in surface.BodiesFor(_owner._plugin.Manifest.Id)) Visit(body, 0);
            return _last?.Anchors is { } old && anchors.SequenceEqual(old) ? old : anchors.ToArray();
        }

        private ViewPlacement Locate(WidgetViewContext? context)
        {
            var hidden = new ViewPlacement(_session, 0, 0, 0, 0, 0, 1, false, false, "", Overlay: _overlaySlot);
            if (!Root.IsLoaded || Root.XamlRoot is not { IsHostVisible: true } xaml ||
                Root.ActualWidth < 1 || Root.ActualHeight < 1) return hidden;
            for (DependencyObject? p = Root; p != null; p = VisualTreeHelper.GetParent(p))
                if (p is UIElement e && (e.Visibility != Visibility.Visible || e.Opacity < .01 || (!_overlaySlot && !e.IsHitTestVisible)))
                    return hidden;
            var rect = Root.TransformToVisual(xaml.Content).TransformBounds(new Rect(0,0,Root.ActualWidth,Root.ActualHeight));
            var point = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(xaml).Any(popup =>
                popup.IsOpen && (popup.IsLightDismissEnabled || popup.Child is ContentDialog))) return hidden;
            if (!_overlaySlot)
            {
                if (_stage == null || _card == null) return hidden;
                var top = VisualTreeHelper.FindElementsInHostCoordinates(point, xaml.Content).FirstOrDefault();
                while (top != null && top != _stage) top = VisualTreeHelper.GetParent(top) as UIElement;
                if (top == null) return hidden;
            }
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(xaml.ContentIslandEnvironment.AppWindowId);
            double scale = xaml.RasterizationScale;
            var geometry = new WidgetGeometry(scale);
            var origin = new Windows.Graphics.PointInt32();
            if (!ClientToScreen(hwnd, ref origin)) return hidden;
            // A higher card can cover only part of this widget. Clip paint and input identically.
            List<Cutout> cuts = [];
            void Exclude(FrameworkElement element)
            {
                var bounds = element.TransformToVisual(xaml.Content).TransformBounds(
                    new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                cuts.Add(new(geometry.Edge(bounds.Left), geometry.Edge(bounds.Top), geometry.Edge(bounds.Right), geometry.Edge(bounds.Bottom)));
            }
            bool later = false;
            foreach (var sibling in _stage?.Children.OfType<FrameworkElement>() ?? [])
            {
                if (sibling == _card) { later = true; continue; }
                if (sibling.Visibility != Visibility.Visible || sibling.Opacity < .01) continue;
                if (WidgetGeometry.Above(Canvas.GetZIndex(sibling), Canvas.GetZIndex(_card!), later)) Exclude(sibling);
            }
            var covered = _last?.Covered is { } old && cuts.SequenceEqual(old) ? old : cuts.ToArray();
            var shell = (FrameworkElement)xaml.Content;
            if (_brushes == null)
            {
                _brushes = new();
                foreach (var item in shell.Resources)
                    if (item.Key is string key && item.Value is SolidColorBrush brush && _brushes.Count < 256)
                    {
                        var c = brush.Color;
                        _brushes[key] = (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B);
                    }
            }
            return new(_session, hwnd.ToInt64(), geometry.Edge(rect.X), geometry.Edge(rect.Y), geometry.Span(rect.Left, rect.Right), geometry.Span(rect.Top, rect.Bottom),
                scale, true, context?.MotionEnabled ?? true, context?.ThemePackId ?? "", ClientWidth: geometry.Edge(xaml.Size.Width),
                ClientHeight: geometry.Edge(xaml.Size.Height), Dark: shell.ActualTheme == ElementTheme.Dark,
                Horizon: shell.FindName("HorizonHost") is UIElement { Visibility: Visibility.Visible },
                Brushes: _brushes, Instance: context?.Widget.Placement.InstanceId ?? "", Revision: _revision,
                ScreenX: origin.X, ScreenY: origin.Y, Focus: _focus, Covered: covered, Overlay: _overlaySlot, Anchors: Anchors(shell), CanDrag: _canDrag?.Invoke() == true, Dismiss: _dismiss);
        }
    }

    private sealed partial class NativeViews
    {
        // Closing a placement must not shut down the worker dispatcher.
        private Window? _lifetimeWindow;
        private readonly Dictionary<long, ViewWindow> _windows = [];
        internal ViewResult Place(WidgetDescriptor? descriptor, WorkerHost host, UiNode? body, ViewPlacement placement)
        {
            long session = placement.Session;
            try
            {
                if (placement.Remove || !placement.Visible || (placement.Overlay && (_root == null || _context?.Visible != true)))
                {
                    if (placement.Remove && _windows.Remove(session, out var release)) release.Dispose();
                    else if (_windows.TryGetValue(session, out var hide)) hide.Hide();
                    return new(session, 0, false, false);
                }
                if (!_windows.TryGetValue(session, out var window))
                {
                    if (_windows.Count >= 64) throw new InvalidOperationException();
                    _lifetimeWindow ??= new Window();
                    window = placement.Overlay ? new ViewWindow(null, _root, _context)
                        : new ViewWindow(descriptor!.CreateView!());
                    _windows.Add(session, window);
                }
                return window.Show(placement, body, descriptor == null ? null : host.WidgetContext(descriptor), execute, host);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Widget view: {e}");
                if (_windows.Remove(session, out var failed)) failed.Dispose();
                return new(session, 0, true, false);
            }
        }

        private sealed class ViewWindow(IWidgetView? view, FrameworkElement? overlay = null, RemoteOverlay? context = null) : IDisposable
        {
            private readonly Window _window = new();
            private bool _shown, _fallback, _front;
            private UiNode? _body;
            private ViewPlacement? _last;
            private nint _hwnd;
            private readonly Grid _shell = (Grid)XamlReader.Load("""
                <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Name="Root">
                    <Grid x:Name="HorizonHost" IsHitTestVisible="False"/>
                    <Grid x:Name="Stage"><Canvas x:Name="Board"/></Grid>
                </Grid>
                """);
            private readonly Border _card = new() { IsTabStop = view != null };
            private Rect? _region;
            private Cutout[] _cuts = [];
            private long _focused;
            private WidgetHoldGesture? _gesture;
            private DragState? _drag;
            // Embedded browser islands can consume F6 before XAML sees PreviewKeyDown.
            // Sample only F6 while this view is active. Never reserve a global shortcut.
            private readonly DispatcherTimer _focusTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
            private bool _f6Down;
            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
            private static bool F6Down() => GetAsyncKeyState((int)Windows.System.VirtualKey.F6) < 0;
            private void ActivationChanged(object sender, WindowActivatedEventArgs args)
            {
                if (view == null || args.WindowActivationState == WindowActivationState.Deactivated)
                {
                    _focusTimer.Stop();
                    return;
                }
                _f6Down = F6Down();
                _focusTimer.Start();
            }
            private void CheckFocusKey(object? sender, object args)
            {
                if (!_shown || GetForegroundWindow() != _hwnd) { _focusTimer.Stop(); return; }
                bool down = F6Down();
                if (down && !_f6Down) ReturnFocus();
                _f6Down = down;
            }
            private bool ReturnFocus() => _last != null && GetForegroundWindow() == _hwnd &&
                IsWindowVisible((nint)_last.Host) && !IsIconic((nint)_last.Host) && SetForegroundWindow((nint)_last.Host);

            private readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, RectangleGeometry> _restClips = new();
            private Rect ExpandedBounds(ViewPlacement p)
            {
                var result = new Rect(p.X, p.Y, p.Width, p.Height);
                int remaining = 256;
                void Visit(UIElement element, int depth)
                {
                    if (depth > 16 || --remaining < 0 || element.Visibility != Visibility.Visible) return;
                    if (element.Clip is RectangleGeometry clip)
                    {
                        if (!_restClips.TryGetValue(element, out var initial))
                            _restClips.Add(element, new RectangleGeometry { Rect = clip.Rect });
                        else if (initial.Rect != clip.Rect)
                        {
                            var r = element.TransformToVisual(_shell).TransformBounds(clip.Rect);
                            result.Union(new Rect(r.X * p.Scale, r.Y * p.Scale, r.Width * p.Scale, r.Height * p.Scale));
                        }
                    }
                    if (element is Control) return;
                    for (int i = 0, n = VisualTreeHelper.GetChildrenCount(element); i < n && remaining > 0; i++)
                        if (VisualTreeHelper.GetChild(element, i) is UIElement child) Visit(child, depth + 1);
                }
                if (view != null && view.Root.IsLoaded) Visit(view.Root, 0);
                return result;
            }
            // A Canvas is a coordinate space. Only its painted islands should cover the host.
            private Cutout[] OverlayBounds(ViewPlacement p)
            {
                List<Cutout> parts = [];
                int budget = 512;
                void Visit(UIElement element, int depth)
                {
                    if (--budget < 0 || depth > 24 || element.Visibility != Visibility.Visible || element.Opacity <= 0) return;
                    if (element is Panel { Background: null or SolidColorBrush { Color.A: 0 } }
                        or Border { Background: null or SolidColorBrush { Color.A: 0 }, BorderBrush: null })
                    {
                        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(element); i < n && budget > 0; i++)
                            if (VisualTreeHelper.GetChild(element, i) is UIElement child) Visit(child, depth + 1);
                        return;
                    }
                    var box = element.TransformToVisual(_shell).TransformBounds(new Rect(default, element.RenderSize));
                    box.Intersect(new Rect(0, 0, p.ClientWidth / p.Scale, p.ClientHeight / p.Scale));
                    if (box.Width > 0 && box.Height > 0)
                        parts.Add(new((int)Math.Floor(box.Left * p.Scale), (int)Math.Floor(box.Top * p.Scale),
                            (int)Math.Ceiling(box.Right * p.Scale), (int)Math.Ceiling(box.Bottom * p.Scale)));
                }
                if (overlay?.IsLoaded == true) Visit(overlay, 0);
                if (_shell.XamlRoot is { } root)
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                        if (popup.IsOpen)
                        {
                            // WinUI owns the transparent dismiss layer, including the second
                            // click on the anchor. Clip it to this launcher, never the desktop.
                            if (popup.IsLightDismissEnabled)
                            {
                                if (_popup != popup) _popupId++;
                                _popup = popup;
                                return [new(0, 0, p.ClientWidth, p.ClientHeight)];
                            }
                            if (popup.Child is { } child) Visit(child, 0);
                        }
                _popup = null;
                return parts.ToArray();
            }

            private ViewAnchor[]? _lastAnchors;
            private readonly Canvas _anchors = new() { Opacity = 0, IsHitTestVisible = false };
            private void SyncAnchors(ViewPlacement p)
            {
                var anchors = p.Anchors ?? [];
                if (anchors.SequenceEqual(_last?.Anchors ?? [])) return;
                _anchors.Children.Clear();
                foreach (var item in anchors)
                {
                    var button = new Button { Width = item.Bounds.Width, Height = item.Bounds.Height,
                        MinWidth = 0, MinHeight = 0, IsTabStop = false, IsEnabled = false };
                    AutomationProperties.SetAccessibilityView(button, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                    AutomationProperties.SetAutomationId(button, item.Id);
                    Canvas.SetLeft(button, item.Bounds.X);
                    Canvas.SetTop(button, item.Bounds.Y);
                    _anchors.Children.Add(button);
                }
                _anchors.UpdateLayout();
            }

            private Microsoft.UI.Xaml.Controls.Primitives.Popup? _popup;
            private long _popupId;
            private bool? _interactive;
            private const string FloatingProperty = "LauncherVI.IsolatedView.Floating";
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(nint hwnd, string name, nint data);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint hwnd, string name);
            private void Layout(ViewPlacement p)
            {
                _shell.RequestedTheme = p.Dark ? ElementTheme.Dark : ElementTheme.Light;
                ((Grid)_shell.FindName("HorizonHost")).Visibility = p.Horizon ? Visibility.Visible : Visibility.Collapsed;
                if (_last?.Revision != p.Revision && p.Brushes != null)
                    foreach (var (key, argb) in p.Brushes)
                    {
                        var color = Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
                        if (_shell.Resources.TryGetValue(key, out var value) && value is SolidColorBrush brush)
                            brush.Color = color;
                        else _shell.Resources[key] = new SolidColorBrush(color);
                    }
                Canvas.SetLeft(_card, p.X / p.Scale);
                Canvas.SetTop(_card, p.Y / p.Scale);
                _card.Width = p.Width / p.Scale;
                _card.Height = p.Height / p.Scale;
                // Preserve the author's input clip for expanded menus. Never cover the rest of the desktop.
                var bounds = p.Overlay ? new Rect() : ExpandedBounds(p);
                bounds.Intersect(new Rect(0, 0, p.ClientWidth, p.ClientHeight));
                if (bounds.IsEmpty) bounds = default;
                if (p.Overlay) SyncAnchors(p);
                bool active = context?.Interactive == true || (_shell.XamlRoot is { } root &&
                    VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.IsOpen));
                if (context != null && _interactive != active)
                {
                    const int passive = 0x80000 | 0x20 | 0x08000000; // layered, click-through, no activate
                    var style = GetWindowLongPtrW(_hwnd, -20);
                    SetWindowLongPtrW(_hwnd, -20, active ? style & ~passive : style | passive);
                    if (!active && !SetLayeredWindowAttributes(_hwnd, 0, 255, 2))
                        throw new InvalidOperationException("Passive overlay unavailable");
                    _interactive = active;
                    if (active) SetProp(_hwnd, FloatingProperty, 1);
                    else RemoveProp(_hwnd, FloatingProperty);
                }
                var cuts = p.Overlay ? OverlayBounds(p) : p.Covered ?? [];
                if (_region == bounds && cuts.SequenceEqual(_cuts)) return;
                var region = CreateRectRgn((int)bounds.Left, (int)bounds.Top, (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom));
                if (region == 0) throw new InvalidOperationException("Widget region failed");
                try
                {
                    foreach (var cut in cuts)
                    {
                        var part = CreateRectRgn(cut.Left, cut.Top, cut.Right, cut.Bottom);
                        if (part == 0) throw new InvalidOperationException("Widget occlusion failed");
                        try
                        {
                            if (CombineRgn(region, region, part, p.Overlay ? 2 /* OR */ : 4 /* DIFF */) == 0)
                                throw new InvalidOperationException("Widget subtraction failed");
                        }
                        finally { DeleteObject(part); }
                    }
                    if (SetWindowRgn(_hwnd, region, true) == 0)
                        throw new InvalidOperationException("Widget clip failed");
                    region = 0; // Windows owns it after success.
                }
                finally { if (region != 0) DeleteObject(region); }
                _cuts = cuts;
                _region = bounds;
            }
            [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
            [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
            [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
            [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
            [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, int[] margins);
            public void Hide()
            {
                _gesture?.Cancel();
                _drag = null;
                if (_shown)
                {
                    _window.AppWindow.Hide();
                    if (_shell.XamlRoot is { } root)
                        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root).ToArray()) popup.IsOpen = false;
                }
                _popup = null;
                _shown = false;
            }
            public void Dispose()
            {
                try
                {
                    _window.Activated -= ActivationChanged;
                    _focusTimer.Stop();
                    _focusTimer.Tick -= CheckFocusKey;
                    Hide();
                    if (_hwnd != 0)
                    {
                        RemoveProp(_hwnd, HostProperty);
                        RemoveProp(_hwnd, FloatingProperty);
                    }
                    _window.Content = null;
                    _window.Close();
                }
                finally { _card.Child = null; view?.Dispose(); }
            }
            public ViewResult Show(ViewPlacement p, UiNode? body, IWidgetContext? widget, Action<string,string?> command, WorkerHost services)
            {
                if (_last == null)
                {
                    _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                    var presenter = OverlappedPresenter.CreateForContextMenu();
                    presenter.SetBorderAndTitleBar(false, false);
                    _window.AppWindow.SetPresenter(presenter);
                    _window.AppWindow.IsShownInSwitchers = false;
                    _card.Child = view?.Root ?? overlay;
                    if (overlay != null) _shell.Children.Add(_anchors);
                    ((Canvas)_shell.FindName("Board")).Children.Add(_card);
                    _window.Activated += ActivationChanged;
                    _focusTimer.Tick += CheckFocusKey;
                    _shell.PreviewKeyDown += (_, e) =>
                    {
                        if (e.Key == Windows.System.VirtualKey.F6 && !e.KeyStatus.WasKeyDown)
                            e.Handled = ReturnFocus();
                    };
                    if (view != null)
                        _gesture = new WidgetHoldGesture(_card, _card, _shell,
                            source => _last?.CanDrag == true && !LauncherWidgetsSurface.IsInsideInteractiveControl(source, _card),
                            () => _last?.Motion == true, _ => { },
                            () => { _front = true; _drag = new(0, 0); },
                            delta => _drag = new(delta.X, delta.Y),
                            save => _drag = (_drag ?? new(0, 0)) with { Commit = save });
                    _card.PointerPressed += (_, _) => _front = true;
                    _window.Content = _shell;
                    _window.DispatcherQueue.EnsureSystemDispatcherQueue();
                    _window.SystemBackdrop = new ClearBackdrop();
                }
                if (!p.CanDrag) _gesture?.Cancel();
                // A delayed Escape must never close the next popup in this session.
                if (_popup is { IsOpen: true, IsLightDismissEnabled: true } && p.Dismiss == _popupId &&
                    _last?.Dismiss != p.Dismiss)
                    _popup.IsOpen = false;
                Layout(p);
                if (view != null && widget != null && (_last == null || _last.Revision != p.Revision || _body != body || _last.Motion != p.Motion || _last.Theme != p.Theme))
                {
                    _body = body;
                    widget.Placement.InstanceId = p.Instance;
                    if (!view.Update(body ?? new UiNode(), new WidgetViewContext
                    {
                        Widget = widget, ThemePackId = p.Theme, MotionEnabled = p.Motion,
                        ReadThemeFontAsync = (pack, file, ct) => services.ReadFont(p.Session, pack, file, ct),
                        Command = command, BringToFront = () => _front = true, ShowFallback = () => _fallback = true
                    })) _fallback = true;
                }
                _last = p;
                if (_fallback) { Hide(); return new(p.Session, 0, true, false); }
                var host = (nint)p.Host;
                var origin = new Windows.Graphics.PointInt32(0, 0);
                if (!ClientToScreen(host, ref origin) || IsIconic(host) || !IsWindowVisible(host))
                {
                    Hide();
                    return new(p.Session, 0, false, false);
                }
                int width = Math.Clamp(p.ClientWidth, 1, 8192), height = Math.Clamp(p.ClientHeight, 1, 8192);
                // Stay below unrelated applications. Move an open overlay above sibling
                // cards only within the contiguous group of windows belonging to this launcher.
                if (GetProp(_hwnd, HostProperty) != host && !SetProp(_hwnd, HostProperty, host))
                    throw new InvalidOperationException("Widget owner marker failed");
                var previous = GetWindow(host, 3);
                bool above = false, covered = false;
                bool floating = p.Overlay && _interactive == true;
                int limit = 128;
                var cursor = previous;
                while (cursor != 0 && limit-- > 0 && GetProp(cursor, HostProperty) == host)
                {
                    if (cursor == _hwnd)
                    {
                        above = true;
                        if (!floating) break;
                    }
                    else if (above && GetProp(cursor, FloatingProperty) == 0) covered = true;
                    cursor = GetWindow(cursor, 3);
                }
                if (floating && (!above || covered) && limit > 0)
                {
                    previous = cursor;
                    above = false;
                }
                if (!SetWindowPos(_hwnd, above ? 0 : previous, origin.X, origin.Y, width, height,
                    above ? 0x14 : 0x10)) throw new InvalidOperationException("Widget move failed");
                if (!_shown)
                {
                    SetWindowLongPtrW(_hwnd, -20, (GetWindowLongPtrW(_hwnd, -20) & ~0x40000) | 0x80);
                    _window.AppWindow.Show(false);
                    Marshal.ThrowExceptionForHR(DwmExtendFrameIntoClientArea(_hwnd, [-1, -1, -1, -1]));
                }
                _shown = true;
                if (p.Overlay && p.Anchors is { Length: > 0 } && !p.Anchors.SequenceEqual(_lastAnchors ?? []))
                {
                    _shell.UpdateLayout();
                    _lastAnchors = p.Anchors;
                }
                if (p.Focus > _focused)
                {
                    _focused = p.Focus;
                    if (GetForegroundWindow() == host && SetForegroundWindow(_hwnd))
                    {
                        // Enter the XAML focus scope even when WebView content is still loading.
                        // Tab continues into the author's controls from this boundary.
                        _card.Focus(FocusState.Keyboard);
                    }
                }
                var front = _front;
                _front = false;
                var drag = _drag;
                if (drag?.Commit != null) _drag = null;
                return new(p.Session, view?.Root.DesiredSize.Height ?? 0, false, front, drag, _shell.IsLoaded, _interactive == true, _popup == null ? 0 : _popupId);
            }
            [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
            [DllImport("gdi32.dll")] private static extern int CombineRgn(nint destination, nint first, nint second, int op);
            [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
            [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
            [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        }

        private sealed class ClearBackdrop : SystemBackdrop
        {
            private readonly Windows.UI.Composition.Compositor _compositor = new();
            protected override void OnTargetConnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target, XamlRoot root)
            {
                base.OnTargetConnected(target, root);
                target.SystemBackdrop = _compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
            }
            protected override void OnTargetDisconnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target)
            {
                target.SystemBackdrop = null;
                base.OnTargetDisconnected(target);
            }
        }
    }
}
