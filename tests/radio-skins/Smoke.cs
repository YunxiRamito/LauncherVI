using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Streams;

namespace LauncherVI;

internal static class RadioSmoke
{
    private static SmokeApp? _app;

    [STAThread]
    public static void Main()
    {
        var data = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "radio-smoke", Guid.NewGuid().ToString("N")));
        Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", data.FullName);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(data.FullName, "browser"));
        File.WriteAllText(Path.Combine(data.FullName, "widgets.json"), """{"enablePlayability":false,"enableFps":false}""");
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "evidence"));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => File.WriteAllText(
            Path.Combine(AppContext.BaseDirectory, "evidence", "failure.txt"), e.ExceptionObject.ToString());
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _app = new SmokeApp();
        });
    }
}

internal sealed class SmokeSettings : IPluginSettings
{
    internal string Mode = "auto";
    public string Get(string key, string defaultValue = "") => Mode;
    public void Set(string key, string value) => Mode = value;
    public double GetNumber(string key, double defaultValue = 0) => defaultValue;
    public bool GetFlag(string key, bool defaultValue = false) => defaultValue;
    public void SetNumber(string key, double value) { }
    public void SetFlag(string key, bool value) { }
    public void Save() { }
}

internal class SmokeApp : App
{
    private readonly string _out = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "evidence")).FullName;
    private Window? _window;
    private void Log(string text) => File.AppendAllText(Path.Combine(_out, "run.txt"), text + "\n");
    public SmokeApp()
    {
        Log("app");
        UnhandledException += (_, e) => Log(e.Exception.ToString());
    }

    private static UiNode MockBody() => new()
    {
        Children =
        {
            new UiNode { Kind = "row", Children =
            {
                new UiNode { AutomationId = "BetterRadio.Account", MenuItems =
                {
                    new UiMenuItem { Text = "山海之间", Detail = "当前账号", BadgeText = "SVIP" },
                    new UiMenuItem { Text = "切换账号", Command = "switch", Argument = "test" }
                }},
                new UiNode { MenuItems =
                {
                    new UiMenuItem { Text = "快捷键", Command = "key", BadgeText = "F3" },
                    new UiMenuItem { Text = "刷新信息", Command = "refresh" },
                    new UiMenuItem { Text = "管理 Mod", Command = "manage" },
                    new UiMenuItem { Text = "关于电台", Command = "about" }
                }}
            }},
            new UiNode { AutomationId = "BetterRadio.daily", Text = "今天从《潮汐之间》听起", MenuItems =
            {
                new UiMenuItem { Text = "潮汐之间", Command = "daily", Argument = "sample" }
            }},
            new UiNode { AutomationId = "BetterRadio.default", Text = "默认歌单", Detail = "继续上次播放", MenuItems =
            {
                new UiMenuItem { Text = "继续上次播放", IsChecked = true, Command = "default", Argument = "resume" },
                new UiMenuItem { Text = "我喜欢的音乐", Command = "default", Argument = "demo-choice" },
                new UiMenuItem { Text = "黑胶夜曲", Command = "default", Argument = "demo-choice-2" }
            }}
        }
    };

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            File.WriteAllText(Path.Combine(_out, "run.txt"), "start\n");
            var path = Path.Combine(AppContext.BaseDirectory, "BetterRadio.Quick.dll");
            var loader = new PluginLoadContext(path, null);
            var assembly = loader.LoadManaged(path);
            var provider = (IWidgetProvider)Activator.CreateInstance(assembly.GetType("BetterRadio.Quick.Widget", true)!)!;
            var descriptor = provider.GetWidgets().Single();
            var settings = new SmokeSettings();
            var clicks = new List<string>();
            bool fail = false, enabled = true;
            IWidgetView? view = null;
            Func<IWidgetView> factory = () => view = descriptor.CreateView!();
            var contribution = new HostWidgetContribution
            {
                PluginId = "com.betterradio.quick", WidgetId = descriptor.Id,
                PreferredWidth = descriptor.PreferredWidth, PreferredHeight = descriptor.PreferredHeight,
                HideHeader = descriptor.HideHeader, CreateView = factory,
                Render = _ => fail ? new UiNode { Kind = UiNodeKindName.Text, Text = "native" } : MockBody(),
                ExecuteCommandWithArgument = (cmd, arg) => clicks.Add(cmd + "/" + arg)
            };
            var packs = new LauncherThemePackStore().LoadInstalled();
            var pack = packs.FirstOrDefault(p => p.Id == "minecraft-loading");
            if (await WidgetThemeFont.ReadAsync(pack, "../invalid.woff2", default) != null) throw new Exception("font policy");
            var surface = new LauncherWidgetsSurface(() => new(), () => "", "zh-CN",
                _ => new SolidColorBrush(Microsoft.UI.Colors.White),
                () => enabled ? [contribution] : [], [], getPluginSettings: _ => settings,
                activePack: () => "", readFont: (id, file, ct) => WidgetThemeFont.ReadAsync(pack, file, ct));
            _window = new Window { Content = surface };
            _window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-16000, -16000, 1100, 800));
            _window.AppWindow.IsShownInSwitchers = false;
            _window.AppWindow.Show(false);
            await Task.Delay(2400);
            var web = (WebView2)((Canvas)view!.Root).Children[0];
            await web.EnsureCoreWebView2Async();
            async Task<string> Js(string script) => await web.ExecuteScriptAsync(script);
            for (int i = 0; i < 25 && await Js("!!document.querySelector('#name')") != "true"; i++)
                await Task.Delay(200);
            async Task Capture(string name)
            {
                await Task.Delay(700);
                Log(name + " " + await Js("JSON.stringify([document.querySelector('#name')?.textContent,document.body.className,document.querySelector('#card')?.dataset.edge,document.querySelector('#panel')?.className,document.fonts.size,innerHeight])"));
                using var output = new InMemoryRandomAccessStream();
                await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, output);
                using var reader = new DataReader(output.GetInputStreamAt(0));
                var bytes = new byte[output.Size];
                await reader.LoadAsync((uint)bytes.Length);
                reader.ReadBytes(bytes);
                File.WriteAllBytes(Path.Combine(_out, name + ".png"), bytes);
            }
            await Capture("glass");
            var old = view;
            surface.RefreshContent();
            if (!ReferenceEquals(old, view)) throw new Exception("recreated on refresh");
            await Task.Delay(450);
            await Js("document.querySelector('#list').click()");
            await Capture("list");
            if (web.ActualHeight <= 236 || web.XamlRoot == null) throw new Exception("missing flyout area");
            var outsidePoint = web.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point(100, 301));
            foreach (int y in new[] { 100, 260, 301 })
            {
                var pt = web.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point(100, y));
                Log($"hit {pt.X}/{pt.Y}: " + string.Join(",", VisualTreeHelper.FindElementsInHostCoordinates(pt, surface).Select(x => x.GetType().Name)));
            }
            if (!VisualTreeHelper.FindElementsInHostCoordinates(outsidePoint, surface).Any(x => ReferenceEquals(x, web)))
                throw new Exception("flyout below the card cannot receive input");
            await Js("document.querySelectorAll('#rows .row')[1].click()");
            await Task.Delay(400);
            if (!clicks.SequenceEqual(new[] { "default/demo-choice" })) throw new Exception("wrong command");
            await Js("document.querySelector('#more').click()");
            await Capture("more");
            await Js("Array.from(document.querySelectorAll('#rows .row')).pop().click()");
            await Task.Delay(420);
            await Capture("themes");
            await Js("Array.from(document.querySelectorAll('#rows .row')).pop().click()");
            await Capture("pixel");
            if (settings.Mode != "pixel" || await Js("document.body.classList.contains('pixel')") != "true")
                throw new Exception("theme");
            await Js("document.querySelector('#account').click()");
            await Capture("account");
            settings.Mode = "glass";
            surface.RefreshContent();
            await Capture("returned");
            if (web.ActualHeight > 237 || await Js("document.body.classList.contains('pixel')") != "false")
                throw new Exception("invisible overlay or stale theme");
            fail = true;
            surface.RefreshContent();
            if (web.CoreWebView2 != null) throw new Exception("WebView still open");
            enabled = false;
            surface.RefreshContent();
            Log("OK: reuse, command, themes, fallback, unload");
            Environment.ExitCode = 0;
        }
        catch (Exception e) { Log(e.ToString()); Environment.ExitCode = 1; }
        finally { _window?.Close(); Exit(); }
    }
}
