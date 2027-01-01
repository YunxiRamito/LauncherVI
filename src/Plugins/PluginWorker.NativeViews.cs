using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.Windows.ApplicationModel.DynamicDependency;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private static bool HasWidgetView(WidgetDescriptor widget) => widget.HideHeader && widget.CreateView != null;

    private static bool NeedsNative(WidgetDescriptor widget) =>
        !widget.HideHeader && widget.CreateView != null && widget.Render == null && widget.Body == null;

    // The pipe loop and XAML dispatcher both live in the disposable worker.
    // Headerless views stay on this dispatcher. Other cards use bounded snapshots.
    private sealed partial class NativeViews(Action<string, string?> execute)
    {
        private readonly Dictionary<WidgetDescriptor, IWidgetView> _views = [];
        private DispatcherQueue _queue = null!;

        internal int Run(Func<int> work)
        {
#if !LAUNCHER_SELF_CONTAINED
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.dll")) &&
                !Bootstrap.TryInitialize(Microsoft.WindowsAppSDK.Release.MajorMinor,
                    Microsoft.WindowsAppSDK.Release.VersionTag,
                    new PackageVersion(Microsoft.WindowsAppSDK.Runtime.Version.UInt64),
                    Bootstrap.InitializeOptions.None, out int error))
                throw new InvalidOperationException($"WinUI bootstrap {error:X8}");
#endif
            return RunDispatcher(work);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int RunDispatcher(Func<int> work)
        {
            Task<int>? loop = null;
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                _queue = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(_queue));
                new App(widgetWorker: true);
                if (App.StartupResourceError is { } error) throw error;
                loop = Task.Run(work);
                loop.GetAwaiter().OnCompleted(() => Application.Current.Exit());
            });
            return loop is { IsCompleted: true } ? loop.GetAwaiter().GetResult() : 1;
        }

        internal T Invoke<T>(Func<T> call)
        {
            if (_queue.HasThreadAccess) return call();
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.TryEnqueue(() =>
            {
                try { result.SetResult(call()); }
                catch (Exception error) { result.SetException(error); }
            })) throw new InvalidOperationException("Widget dispatcher stopped");
            return result.Task.GetAwaiter().GetResult();
        }

        private readonly string _clickCommand = "launcher.native.click." + Guid.NewGuid().ToString("N");
        private long _generation;
        private readonly Dictionary<string, Button> _buttons = [];

        private readonly List<(DependencyObject Element, DependencyProperty Property, long Token)> _subscriptions = [];
        internal bool Dirty { get; private set; }

        private void Watch(DependencyObject element, DependencyProperty property)
        {
            var token = element.RegisterPropertyChangedCallback(property, (_, _) => Dirty = true);
            _subscriptions.Add((element, property, token));
        }

        internal void BeginSnapshot(bool repaint = false)
        {
            foreach (var (element, property, token) in _subscriptions)
                element.UnregisterPropertyChangedCallback(property, token);
            _subscriptions.Clear();
            _buttons.Clear();
            Dirty = false;
            if (!repaint) _generation++;
        }

        internal UiNode Repaint(WidgetDescriptor widget) => Capture(_views[widget].Root);

        private UiNode CaptureButton(Button button, string label)
        {
            string id = Guid.NewGuid().ToString("N");
            if (button.IsEnabled) _buttons.Add(id, button);
            return new UiNode { Kind = UiNodeKindName.Button, Text = label, Command = _clickCommand,
                Argument = id, Disabled = !button.IsEnabled };
        }

        internal bool TryClick(string command, string? id)
        {
            if (command != _clickCommand) return false;
            if (id != null)
                Invoke(() =>
                {
                    if (_buttons.TryGetValue(id, out var button) && button.IsEnabled && button.Visibility == Visibility.Visible)
                        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
                    return true;
                });
            return true;
        }

        internal UiNode Render(WidgetDescriptor widget, IWidgetContext context) => Invoke(() =>
        {
            if (!_views.TryGetValue(widget, out var view))
                _views.Add(widget, view = widget.CreateView!());
            long generation = _generation;
            bool fallback = false;
            if (!view.Update(new UiNode(), new WidgetViewContext
            {
                Widget = context, BringToFront = () => { }, ShowFallback = () => fallback = true,
                Command = (id, argument) =>
                {
                    void Dispatch()
                    {
                        if (generation == _generation && !fallback) execute(id, argument);
                    }
                    if (_queue.HasThreadAccess) Dispatch();
                    else _queue.TryEnqueue(Dispatch);
                }
            }) || fallback) throw new NotSupportedException("Native widget fallback unavailable");
            return Capture(view.Root);
        });

        private UiNode Capture(UIElement root)
        {
            int count = 0;
            UiNode Snapshot(UIElement element, int depth)
            {
                if (++count > 128 || depth > 12) throw new InvalidDataException();
                Watch(element, UIElement.VisibilityProperty);
                if (element.Visibility == Visibility.Collapsed) return new UiNode();
                switch (element)
                {
                    case TextBlock: Watch(element, TextBlock.TextProperty); break;
                    case Button:
                        Watch(element, ContentControl.ContentProperty);
                        Watch(element, Control.IsEnabledProperty);
                        break;
                    case ProgressBar:
                        Watch(element, ProgressBar.ValueProperty);
                        Watch(element, ProgressBar.MinimumProperty);
                        Watch(element, ProgressBar.MaximumProperty);
                        break;
                }
                return element switch
                {
                    Button { Content: string label } button => CaptureButton(button, label),
                    TextBlock text => new() { Kind = UiNodeKindName.Text, Text = text.Text },
                    Border { Child: { } child } => Snapshot(child, depth + 1),
                    StackPanel stack => new()
                    {
                        Orientation = stack.Orientation == Orientation.Horizontal ? "horizontal" : "vertical",
                        Spacing = stack.Spacing,
                        Children = stack.Children.Select(item => Snapshot(item, depth + 1)).ToList()
                    },
                    ProgressBar bar when !bar.IsIndeterminate && bar.Maximum > bar.Minimum =>
                        new() { Kind = UiNodeKindName.Progress, Value = 100 * (bar.Value - bar.Minimum) / (bar.Maximum - bar.Minimum) },
                    _ => throw new NotSupportedException(element.GetType().Name)
                };
            }
            return Snapshot(root, 0);
        }

        internal void Release()
        {
            Invoke(() =>
            {
                _captureArea = null;
                _renderWindow?.AppWindow.Hide();
                _renderWindow = null;
                foreach (var window in _windows.Values)
                    try { window.Dispose(); } catch (Exception error) { Console.Error.WriteLine(error); }
                _windows.Clear();
                BeginSnapshot();
                foreach (var view in _views.Values)
                    try { view.Dispose(); } catch (Exception error) { Console.Error.WriteLine(error); }
                return true;
            });
        }
    }
}
