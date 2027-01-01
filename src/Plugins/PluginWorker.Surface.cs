using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record SharedCard(string Plugin, string Id, string Title, string Glyph,
        double Width, double Height, bool HideHeader, UiNode? Body);
    private sealed record SurfaceInput(long Generation, double Width, double Height, SharedCard[] Cards, string[] Movables);
    private sealed record Offset(double X, double Y);
    private sealed record CardAction(long Generation, int Index, string Command, string? Argument);
    private sealed record SurfaceFrame(long Generation, UiNode? Body, bool Interactive,
        Dictionary<string, Offset>? Positions = null, CardAction[]? Actions = null);

    private SurfaceProxy? _surface;
    private SurfaceInput? _pendingSurface;

    internal static void DetachSurface(ISurfaceProvider? provider)
    {
        if (provider is SurfaceProxy proxy) proxy.Detach();
    }

    private sealed class SurfaceProxy(PluginWorker owner) : ISurfaceProvider
    {
        private ISurfaceContext? _context;
        private Border? _root;
        private long _generation;
        private bool _locked;
        private SurfaceFrame? _current;
        private IReadOnlyList<HostWidgetContribution> _shared = [];

        private static bool Declared(UiNode? node, CardAction action, int depth = 0)
        {
            if (node == null || node.Disabled || depth > 16) return false;
            bool Matches(string command, string? arg) => command == action.Command && arg == action.Argument;
            return Matches(node.Command, node.Argument) ||
                node.MenuItems.Any(m => !m.IsDisabled && (Matches(m.Command, m.Argument) ||
                    Matches(m.SecondaryCommand, m.SecondaryArgument))) ||
                node.Children.Any(child => Declared(child, action, depth + 1));
        }

        public FrameworkElement CreateSurface(ISurfaceContext context)
        {
            Detach();
            _context = context;
            _root = new Border();
            RefreshWidgets();
            return _root;
        }

        public void RefreshWidgets()
        {
            if (_context is not { } context || owner.Lifetime.IsCancellationRequested) return;
            _shared = context.Widgets;
            var cards = _shared.Select(c => new SharedCard(c.PluginId, c.WidgetId, c.Title,
                c.Glyph, c.PreferredWidth, c.PreferredHeight, c.HideHeader, c.Body)).ToArray();
            var input = new SurfaceInput(++_generation, context.StageWidth, context.StageHeight, cards, context.Movables.Select(m => m.Id).ToArray());
            if (Interlocked.Exchange(ref owner._pendingSurface, input) == null)
                owner.Notify(new("surface"));
        }

        internal void Update(SurfaceFrame frame, bool clicked)
        {
            if (frame.Generation != _generation || _root is not { } root || _context is not { } context) return;
            if (frame.Body == null)
            {
                owner._plugin.SurfaceProvider = null;
                Detach();
                return;
            }
            _current = frame;
            var renderer = new UiNodeRenderer(context.Brush, new UiNodeRenderOptions
            {
                Command = (id, argument) =>
                {
                    if (ReferenceEquals(root, _root) && ReferenceEquals(frame, _current) && frame.Generation == _generation)
                        owner._queue.Writer.TryWrite(new("surface.click", id, argument));
                }
            });
            root.Child = renderer.Render(frame.Body);
            if (clicked && frame.Actions is { Length: > 0 and <= 16 })
            {
                foreach (var action in frame.Actions)
                {
                    if (action.Generation != _generation || (uint)action.Index >= _shared.Count ||
                        string.IsNullOrWhiteSpace(action.Command)) continue;
                    var card = _shared[action.Index];
                    if (!Declared(card.Body, action)) continue;
                    if (card.ExecuteCommandWithArgument != null)
                        card.ExecuteCommandWithArgument(action.Command, action.Argument);
                    else card.ExecuteCommand?.Invoke(action.Command);
                    break;
                }
            }
            if (frame.Positions is { Count: > 0 } positions)
                foreach (var movable in context.Movables)
                    if (positions.TryGetValue(movable.Id, out var offset) &&
                        Math.Abs(offset.X) <= context.StageWidth && Math.Abs(offset.Y) <= context.StageHeight)
                        movable.Move?.Invoke(offset.X, offset.Y);
            if (_locked != !frame.Interactive)
            {
                _locked = !frame.Interactive;
                context.SetShellInteractive(frame.Interactive);
            }
        }

        internal void Detach()
        {
            var context = _context;
            _context = null;
            _current = null;
            _shared = [];
            _root = null;
            if (_locked)
            {
                _locked = false;
                context?.SetShellInteractive(true);
            }
        }
    }

    private sealed class RemoteSurface(WorkerHost host) : ISurfaceContext
    {
        internal long Generation;
        internal bool Interactive = true;
        public Brush Brush(string key) => new SolidColorBrush(host.Theme.Current.ColorOf(key));
        public string Language => host.Language;
        public string Text(string key) => host.Text(key);
        public ILauncherInfo Launcher => host.Launcher;
        public IPluginSettings Settings => host.Settings;
        public IPluginLog Log => host.Log;
        public string DataDirectory => LauncherPaths.DataDir;
        public double StageWidth { get; private set; }
        public double StageHeight { get; private set; }
        public IReadOnlyList<HostWidgetContribution> Widgets { get; private set; } = [];
        public IReadOnlyList<HostMovableElement> Movables { get; private set; } = [];
        internal readonly Dictionary<string, Offset> Positions = [];
        private readonly List<CardAction> _actions = [];
        internal CardAction[] TakeActions()
        {
            var result = _actions.ToArray();
            _actions.Clear();
            return result;
        }
        private void Submit(long generation, int index, string id, string? argument)
        {
            if (generation == Generation && _actions.Count < 16)
                _actions.Add(new(generation, index, id, argument));
        }
        public void SetShellInteractive(bool enabled) => Interactive = enabled;

        internal void Apply(SurfaceInput input)
        {
            Generation = input.Generation;
            StageWidth = input.Width;
            StageHeight = input.Height;
            if (Movables.Count == 0)
                Movables = input.Movables.Select(id => new HostMovableElement
                {
                    Id = id,
                    Move = (x, y) =>
                    {
                        if (Math.Abs(x) <= StageWidth && Math.Abs(y) <= StageHeight)
                            Positions[id] = new(x, y);
                    }
                }).ToArray();
            Widgets = input.Cards.Select((card, index) => new HostWidgetContribution
            {
                PluginId = card.Plugin, WidgetId = card.Id, Title = card.Title, Glyph = card.Glyph,
                PreferredWidth = card.Width, PreferredHeight = card.Height,
                HideHeader = card.HideHeader, Body = card.Body,
                ExecuteCommand = id => Submit(input.Generation, index, id, null),
                ExecuteCommandWithArgument = (id, arg) => Submit(input.Generation, index, id, arg)
            }).ToArray();
        }
    }

    private sealed partial class NativeViews
    {
        private FrameworkElement? _stage;
        private RemoteSurface? _surfaceContext;

        internal SurfaceFrame RenderSurface(ISurfaceProvider provider, WorkerHost host, SurfaceInput? input)
        {
            if (input != null)
            {
                _surfaceContext ??= new RemoteSurface(host);
                _surfaceContext.Apply(input);
                if (_stage == null) _stage = provider.CreateSurface(_surfaceContext);
                else provider.RefreshWidgets();
            }
            if (_surfaceContext == null) return new(0, null, true);
            return new(_surfaceContext.Generation, _stage == null ? null : Capture(_stage), _surfaceContext.Interactive, new(_surfaceContext.Positions), _surfaceContext.TakeActions());
        }
    }
}
