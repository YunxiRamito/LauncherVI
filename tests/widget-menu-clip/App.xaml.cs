using System.Runtime.InteropServices;
using LauncherVI;
using LauncherVI.Plugins;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace LauncherVI.Engine
{
    internal static class LauncherLog
    {
        internal static void Write(string area, string text) => throw new InvalidOperationException(text);
    }
}

namespace WidgetMenuChecks
{
    // Reproduce Quick's transparent 400-DIP browser inside a 360-DIP card without
    // running a plugin, starting a helper, or loading any external page.
    internal sealed class SampleView : IWidgetView
    {
        internal WebView2 Browser { get; } = new()
        {
            Width = 400, Height = 428, DefaultBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0),
        };

        public FrameworkElement Root { get; }

        internal SampleView()
        {
            Canvas.SetLeft(Browser, -20);
            Canvas.SetTop(Browser, -208);
            Root = new Grid
            {
                Width = 360, Height = 204, Margin = new Thickness(32, 30, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Children = { new Border { Child = new Canvas { Children = { Browser } } } },
            };
        }

        public bool Update(UiNode node, WidgetViewContext context) => true;
        public void Dispose() => Browser.Close();
    }

    public sealed partial class App : Application
    {
        private Window? _window;

        public App() => InitializeComponent();

        protected override async void OnLaunched(LaunchActivatedEventArgs args)
        {
            string output = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? AppContext.BaseDirectory;
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(output, "TestWebView"));
            _window = new Window();
            try
            {
                using var view = new SampleView();
                var frame = BetterRadioMenuClip.CreateFrame(view.Root, new SolidColorBrush(Colors.Black),
                    new SolidColorBrush(Colors.White), border => border.CornerRadius = new CornerRadius(8), out var edge);
                frame.Margin = view.Root.Margin;
                view.Root.Margin = default;
                frame.HorizontalAlignment = HorizontalAlignment.Left;
                frame.VerticalAlignment = VerticalAlignment.Top;
                using var guard = BetterRadioMenuClip.Attach(view, view.Root, edge)
                    ?? throw new InvalidOperationException("Expected Quick 2.4 view guard");
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                view.Root.Loaded += (_, _) => loaded.TrySetResult();
                _window.Content = new Grid { Background = new SolidColorBrush(Colors.Coral), Children = { frame } };
                _window.Activate();
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
                double scale = view.Root.XamlRoot.RasterizationScale;
                _window.AppWindow.Resize(new SizeInt32((int)(460 * scale), (int)(420 * scale)));
                var web = view.Browser;
                var visual = ElementCompositionPreview.GetElementVisual(web);
                await web.EnsureCoreWebView2Async();
                var ready = new TaskCompletionSource();
                web.NavigationCompleted += (_, _) => ready.TrySetResult();
                web.NavigateToString("""
                    <!doctype html><style>
                    body{margin:0;background:#202020}
                    div{position:absolute;color:white;font:17px 'Segoe UI';display:grid;place-items:center}
                    #card{top:208px;left:20px;width:360px;height:204px;background:#055871;border-radius:33px}
                    #menu{top:264px;left:176px;width:188px;height:224px;background:#101929;border-radius:22px;display:none}
                    </style><div id="card">Better Radio</div><div id="menu">Menu</div>
                    """);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));

                void Rest()
                {
                    var shape = visual.Compositor.CreateRoundedRectangleGeometry();
                    shape.Offset = new(20, 208);
                    shape.Size = new(360, 204);
                    shape.CornerRadius = new(33, 33);
                    visual.Clip = visual.Compositor.CreateGeometricClip(shape);
                }
                async Task Post(string message)
                {
                    await web.ExecuteScriptAsync("window.chrome.webview.postMessage(" + message + ")");
                    await Task.Delay(90);
                }

                var failures = new List<string>();
                foreach (string state in new[] { "rectangle", "late", "resize", "missing" })
                {
                    Rest();
                    await Post("{type:'flyout',arg:'more',epoch:'test',size:224}");
                    if (state != "resize") web.Height = 501;
                    await web.ExecuteScriptAsync("document.querySelector('#menu').style.display='grid'");
                    visual.Clip = state is "rectangle" or "late"
                        ? visual.Compositor.CreateInsetClip(20, 208, 20, 13) : null;
                    await Post("{type:'menuRect',arg:'more',epoch:'test',x:176,y:264,w:188,h:224}");
                    if (state == "late") visual.Clip = null;
                    if (state == "resize") web.Height = 501;
                    await Task.Delay(320);
                    Snapshot(state, true);
                    Rest();
                    web.Height = 428;
                    await web.ExecuteScriptAsync("document.querySelector('#menu').style.display='none'");
                    await Post("{type:'flyout',arg:'close',epoch:'test'}");
                    await Task.Delay(160);
                    Snapshot(state + "-closed", false);
                }

                void Snapshot(string name, bool open)
                {
                    using var bitmap = new System.Drawing.Bitmap((int)(440 * scale), (int)(350 * scale));
                    using var graphics = System.Drawing.Graphics.FromImage(bitmap);
                    var dc = graphics.GetHdc();
                    try
                    {
                        if (!PrintWindow(WinRT.Interop.WindowNative.GetWindowHandle(_window), dc, 3))
                            throw new InvalidOperationException("Capture of test window failed");
                    }
                    finally { graphics.ReleaseHdc(dc); }
                    bitmap.Save(Path.Combine(output, name + ".png"));
                    string Pixel(int x, int y) => (bitmap.GetPixel((int)(x * scale), (int)(y * scale)).ToArgb() & 0xffffff).ToString("X6");
                    string area = Pixel(110, 270), card = Pixel(90, 80), menu = Pixel(226, 270);
                    File.AppendAllText(Path.Combine(output, "checks.log"), $"{name} {scale} {area} {card} {menu}\n");
                    if (edge.IsHitTestVisible || edge.CornerRadius.TopLeft != 8 ||
                        edge.Visibility != (open ? Visibility.Collapsed : Visibility.Visible))
                        failures.Add(name + "-outline");
                    if (area != "FF7F50" || card != "055871" || menu != (open ? "101929" : "FF7F50"))
                        failures.Add(name);
                }
                if (failures.Count != 0) throw new InvalidOperationException(string.Join(", ", failures));
            }
            catch (Exception error)
            {
                File.AppendAllText(Path.Combine(output, "checks.log"), error.ToString());
                Environment.ExitCode = 1;
            }
            finally { _window.Close(); Exit(); }
        }

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr window, IntPtr dc, int flags);
    }
}
