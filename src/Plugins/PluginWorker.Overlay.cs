using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record WidgetLayout(Rect Slot, Rect Column);
    private sealed record Area(double Width, double Height, double Scale, Rect Anchor, long Revision, WidgetLayout? Widget);
    private sealed record OverlayFrame(UiNode Body, bool Visible, bool Interactive, string? Sound,
        int Horizontal, int Vertical, bool Live = false);

    internal sealed record WidgetStyle(bool Skin, double? Radius, string Style, Dictionary<string, Windows.UI.Color> Colors)
    {
        internal void Apply(FrameworkElement root)
        {
            if (!root.Resources.TryGetValue("LauncherVI.BuiltIn.Danmaku.Appearance", out var resource) ||
                resource is not Windows.Foundation.Collections.PropertySet options) return;
            void Set(string key, object value)
            {
                if (!options.TryGetValue(key, out var old) || !Equals(old, value)) options[key] = value;
            }
            Set("skinActive", Skin);
            if (Radius is double radius) Set("cornerRadius", radius);
            else if (options.ContainsKey("cornerRadius")) options.Remove("cornerRadius");
            Set("widgetStyle", Style);
        }
    }

    internal void UpdateDanmaku(WidgetStyle style)
    {
        if (_plugin.NativeWidget) Notify(new("danmaku.style", Argument: JsonSerializer.Serialize(style, ServiceJson)));
    }

    private long _revision;
    private Area? _pendingArea;
    private OverlayProxy? _overlay;

    private void Resize(object? sender, OverlayGeometryChangedEventArgs args)
    {
        var layout = _plugin.NativeWidget && sender is IWidgetOverlayLayout widget
            ? new WidgetLayout(widget.WidgetBounds, widget.WidgetBoundsAt(1)) : null;
        var area = new Area(args.Width, args.Height, args.RasterScale, args.AnchorRect, ++_revision, layout);
        if (Interlocked.Exchange(ref _pendingArea, area) == null) Notify(new("geometry"));
    }

    private sealed partial class OverlayProxy(PluginWorker owner) : IOverlaySurfaceProvider
    {
        private OverlayFrame? _frame;
        private IOverlayContext? _context;
        private Border? _root;
        private ViewSlot? _live;

        public FrameworkElement? CreateOverlay(IOverlayContext context)
        {
            Detach();
            if (_frame == null || owner.Lifetime.IsCancellationRequested) return null;
            _context = context;
            context.GeometryChanged += owner.Resize;
            _root = new Border();
            if (owner._plugin.NativeWidget) owner.SetCaptureVisible(true);
            Update(_frame);
            return _root;
        }

        internal bool DeferCommand(Request command) => _live?.DeferCommand(command) == true;

        internal void Update(OverlayFrame frame)
        {
            _frame = frame;
            if (_context is not { } context || _root is not { } root) return;
            var renderer = new UiNodeRenderer(context.Brush, new UiNodeRenderOptions
            {
                Command = (id, arg) =>
                {
                    if (ReferenceEquals(root, _root) && ReferenceEquals(frame, _frame) && frame.Interactive && frame.Visible)
                        owner.TryExecuteCommand(id, arg);
                }
            });
            if (owner._plugin.NativeWidget)
                root.Child ??= CreatePanel();
            else if (frame.Live)
                root.Child = (_live ??= new ViewSlot(owner, null, ++owner._session)).Root;
            else
            {
                _live?.Dispose();
                _live = null;
                root.Child = renderer.Render(frame.Body);
            }
            if (Enum.IsDefined((HorizontalAlignment)frame.Horizontal))
                root.HorizontalAlignment = (HorizontalAlignment)frame.Horizontal;
            if (Enum.IsDefined((VerticalAlignment)frame.Vertical))
                root.VerticalAlignment = (VerticalAlignment)frame.Vertical;
            context.SetHitTestVisible(!frame.Live && frame.Interactive);
            context.SetOverlayVisible(frame.Visible);
            if (!string.IsNullOrWhiteSpace(frame.Sound)) context.PlaySound(frame.Sound);
        }

        internal void Detach()
        {
            if (_context != null) _context.GeometryChanged -= owner.Resize;
            _live?.Dispose();
            _live = null;
            owner._revision++;
            CancelSend();
            _choices = null;
            _composing = false;
            _context = null;
            _root = null;
        }
    }

    private class RemoteOverlay(WorkerHost host) : IOverlayContext
    {
        private OverlayGeometryChangedEventArgs _area = new();
        internal bool Interactive;
        internal bool Visible = true;
        internal string? Sound;
        public string Language => host.Language;
        public string Text(string key) => host.Text(key);
        public ILauncherInfo Launcher => host.Launcher;
        public IPluginSettings Settings => host.Settings;
        public IPluginLog Log => host.Log;
        public IHostWindowState Window => host.Window;
        public string DataDirectory => LauncherPaths.DataDir;
        private readonly Dictionary<string, SolidColorBrush> _brushes = new();
        public Brush Brush(string key)
        {
            if (!_brushes.TryGetValue(key, out var brush))
                _brushes[key] = brush = new SolidColorBrush(host.Theme.Current.ColorOf(key));
            return brush;
        }

        internal void Update(WidgetStyle style)
        {
            foreach (var (key, color) in style.Colors)
                if (_brushes.TryGetValue(key, out var brush) && !brush.Color.Equals(color)) brush.Color = color;
        }
        public double Width => _area.Width;
        public double Height => _area.Height;
        public Rect AnchorRect => _area.AnchorRect;
        public event EventHandler<OverlayGeometryChangedEventArgs>? GeometryChanged;
        public void SetHitTestVisible(bool visible) => Interactive = visible;
        public void SetOverlayVisible(bool visible) => Visible = visible;
        public void PlaySound(string actionId) => Sound = actionId;

        internal virtual void Resize(Area area)
        {
            _area = new OverlayGeometryChangedEventArgs
            {
                Width = area.Width, Height = area.Height, RasterScale = area.Scale,
                AnchorRect = area.Anchor
            };
            GeometryChanged?.Invoke(this, _area);
        }
    }

    // Only the bundled widget has a host-reserved slot. It is locked beside
    // the profile and uses the right column when the account isn't on the left.
    private sealed class RemoteDanmaku(WorkerHost host) : RemoteOverlay(host), IWidgetOverlayLayout
    {
        private WidgetLayout? _layout;
        public bool LayoutLocked => true;
        public Point? WidgetPosition => null;
        public Rect WidgetBounds => _layout?.Slot ?? default;
        public Rect WidgetBoundsAt(double xRatio) => xRatio == 1 ? _layout?.Column ?? default : WidgetBounds;
        public event EventHandler? WidgetLayoutChanged;
        public void SaveWidgetPosition(double xRatio, double yRatio) { }
        public void ResetWidgetPosition() { }

        internal override void Resize(Area area)
        {
            bool layoutOnly = _layout != area.Widget && Width == area.Width && Height == area.Height && AnchorRect == area.Anchor;
            _layout = area.Widget;
            base.Resize(area);
            if (layoutOnly) WidgetLayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed partial class NativeViews
    {
        private Window? _renderWindow;
#if MODULE_FAULT_TESTS

        private static bool HasInput(DependencyObject element)
        {
            if (element is TextBox) return true;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                if (HasInput(VisualTreeHelper.GetChild(element, i))) return true;
            return false;
        }
#endif
        private RemoteOverlay? _context;
        private FrameworkElement? _root;
        private bool _liveOverlay;

        internal void UpdateDanmaku(string payload)
        {
            if (_root == null || _context == null) return;
            var style = JsonSerializer.Deserialize<WidgetStyle>(payload, ServiceJson)!;
            _context.Update(style);
            style.Apply(_root);
#if MODULE_FAULT_TESTS
            if (style.Style == "probe" && _root.Resources["LauncherVI.BuiltIn.Danmaku.Appearance"] is
                Windows.Foundation.Collections.PropertySet options && options.ContainsKey("cornerRadius") == style.Radius.HasValue &&
                _context.Brush("AccentBrush") is SolidColorBrush brush && brush.Color.R == 37 && brush.Color.G == 83)
                System.IO.File.WriteAllText(System.IO.Path.Combine(LauncherPaths.DataDir,
                    style.Radius.HasValue ? "style-set" : "style-clear"), Environment.ProcessId.ToString());
#endif
        }

        private bool _overlayFailed;
        internal OverlayFrame? RenderOverlay(IOverlaySurfaceProvider provider, WorkerHost host, Area? area)
        {
            if (host.IsDanmaku) return RenderCore(provider, host, area);
            if (!_overlayFailed)
            {
                try { return RenderCore(provider, host, area); }
                catch (Exception error)
                {
                    _overlayFailed = true;
                    Console.Error.WriteLine($"Overlay stopped: {error}");
                }
            }
            return new(new UiNode(), false, false, null, 0, 0);
        }

        private OverlayFrame? RenderCore(IOverlaySurfaceProvider provider, WorkerHost host, Area? area) =>
            Invoke<OverlayFrame?>(() =>
            {
                if (_context == null)
                {
                    _context = host.IsDanmaku ? new RemoteDanmaku(host) : new RemoteOverlay(host);
                    _root = provider.CreateOverlay(_context);
                }
                if (_root == null) return null;
                if (area != null) _context.Resize(area);
                if (host.IsDanmaku)
                {
                    if (_renderWindow == null)
                    {
                        _root.Resources["LauncherVI.Danmaku.Offscreen"] = true;
                        // RenderTargetBitmap otherwise shrinks the capture to the active
                        // child bounds when the transparent root has no background. That
                        // stretches a single card or the dock across the whole overlay.
                        if (_root is Panel { Background: null } stage)
                            stage.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                        _renderWindow = new Window { Content = new Grid { Children = { _root } } };
                        // XAML needs a shown window to render. Moving it off screen alone
                        // still creates a second taskbar thumbnail and Alt+Tab entry.
                        var renderHost = _renderWindow.AppWindow;
                        try { renderHost.IsShownInSwitchers = false; }
                        catch (NotImplementedException)
                        {
                            // Older Windows builds can return E_NOTIMPL. Use the same
                            // non-activating tool-window style as the launcher's other passive overlays.
                            LauncherCrashWindowInterop.MakeOverlay(WinRT.Interop.WindowNative.GetWindowHandle(_renderWindow));
                        }
                        renderHost.Move(new Windows.Graphics.PointInt32(-30000, -30000));
                        renderHost.Show(false);
#if MODULE_FAULT_TESTS
                        _root.SizeChanged += (_, e) =>
                        {
                            if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && _root.XamlRoot != null && HasInput(_root) &&
                                !renderHost.IsShownInSwitchers)
                                System.IO.File.WriteAllText(System.IO.Path.Combine(LauncherPaths.DataDir, "danmaku-layout"),
                                    Environment.ProcessId.ToString());
                        };
#endif
                        _ = StreamFramesAsync(host, _root);
                    }
                    if (area is { Width: > 0, Height: > 0 })
                    {
                        _captureArea = area;
                        _renderWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)area.Width + 32, (int)area.Height + 80));
                        _root.UpdateLayout();
                    }
                    var action = _context.Sound;
                    _context.Sound = null;
                    return new(new UiNode(), _context.Visible, _context.Interactive, action, (int)HorizontalAlignment.Stretch,
                        (int)VerticalAlignment.Stretch);
                }
                var sound = _context.Sound;
                _context.Sound = null;
                if (!_liveOverlay)
                {
                    try
                    {
                        return new(Capture(_root), _context.Visible && _root.Visibility == Visibility.Visible,
                            _context.Interactive, sound, (int)_root.HorizontalAlignment, (int)_root.VerticalAlignment);
                    }
                    catch (Exception e) when (e is NotSupportedException or System.IO.InvalidDataException)
                    {
                        _liveOverlay = true;
                    }
                }
                return new(new UiNode(), true, false, sound, (int)HorizontalAlignment.Stretch,
                    (int)VerticalAlignment.Stretch, Live: true);
            });
    }
}
