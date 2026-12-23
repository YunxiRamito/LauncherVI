using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;

namespace BetterRadio.Quick;

// The browser receives display values and one-render tickets. IPC and account state stay in Quick.
internal sealed partial class RadioView : IWidgetView
{
    private readonly Canvas _root = new() { Height = 204 };
    private readonly WebView2 _browser = new()
    {
        Width = 400, Height = 236, DefaultBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0)
    };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, (string Command, string? Argument)> _actions = [];
    private WidgetViewContext? _context;
    private CoreWebView2? _core;
    private UIElement? _stage;
    private readonly PointerEventHandler _outside;
    private string _epoch = "";
    private object? _page;
    private bool _ready, _started, _disposed, _fontRequested, _painted;

    public FrameworkElement Root => _root;

    public RadioView()
    {
        _outside = Outside;
        Canvas.SetLeft(_browser, -20);
        Canvas.SetTop(_browser, -16);
        _root.Children.Add(_browser);
        _root.Loaded += Loaded;
    }

    public bool Update(UiNode body, WidgetViewContext context)
    {
        // Installation, signed-out, repair, notices and attached playback keep their native actions.
        var list = body.Children.FirstOrDefault(n => n.AutomationId == "BetterRadio.default");
        var daily = body.Children.FirstOrDefault(n => n.AutomationId == "BetterRadio.daily");
        var head = body.Children.FirstOrDefault();
        var profile = head?.Children.FirstOrDefault();
        if (_disposed || list == null || head == null || head.Children.Count < 2 ||
            profile?.AutomationId != "BetterRadio.Account" || profile.MenuItems.Count == 0 ||
            body.Children.Any(n => n.Kind == UiNodeKindName.Button || n.AutomationId == "BetterRadio.play" ||
                (n.Kind == UiNodeKindName.Text && n.AutomationId.Length == 0)))
            return false;

        _browser.Height = 236;
        _context = context;
        _actions.Clear();
        ResetImages();
        _epoch = Guid.NewGuid().ToString("N");
        string Ticket(string cmd, string? arg)
        {
            if (string.IsNullOrEmpty(cmd)) return "";
            string id = "a" + _actions.Count;
            _actions.Add(id, (cmd, arg));
            return id;
        }
        object Menu(UiNode? node, string fallback = "") => new
        {
            title = node?.Text ?? fallback, detail = node?.Detail, art = ImageId(node?.ImageSource),
            items = (node?.MenuItems ?? []).Select(v => new
            {
                text = v.Text, detail = v.Detail, art = ImageId(v.ImageSource), badge = v.BadgeText,
                cmd = v.Command, val = Ticket(v.Command, v.Argument), selected = v.IsChecked,
                secondary = Ticket(v.SecondaryCommand, v.SecondaryArgument), secondaryText = v.SecondaryTooltip,
                divider = v.IsDivider, group = v.IsGroupHeader, disabled = v.IsDisabled
            }).ToArray()
        };
        var member = profile.MenuItems[0];
        var caption = body.Children.FirstOrDefault(n => n.AutomationId is "BetterRadio.title" or "BetterRadio.library");
        var mode = context.Widget.Settings.Get("radio.skin", "auto");
        _page = new
        {
            type = "card", live = true, reset = true, epoch = _epoch,
            tier = member.BadgeText, vip = ImageId(member.BadgeImageSource), cover = ImageId(body.ImageSource),
            account = Menu(profile), more = Menu(head.Children[1]), list = Menu(list),
            daily = Menu(daily, caption?.Text ?? list.Detail),
            theme = mode switch { "pixel" => "Minecraft", "glass" => "液态玻璃", _ => "跟随启动器" },
            mode
        };
        _body = body;
        if (_ready) Paint();
        return true;
    }

    private UiNode? _body;
    private void Paint()
    {
        var ctx = _context!;
        string mode = ctx.Widget.Settings.Get("radio.skin", "auto");
        bool pixel = mode == "pixel" || (mode != "glass" && ctx.ThemePackId == "minecraft-loading");
        Send(new { type = "style", pixel, depth = 2, scope = pixel ? 0 : 2,
            quality = "standard", motion = ctx.MotionEnabled });
        Send(_page!);
        if (pixel && !_fontRequested && ctx.ReadThemeFontAsync != null)
        {
            _fontRequested = true;
            _ = LoadFont(ctx);
        }
    }

    private async Task LoadFont(WidgetViewContext ctx)
    {
        try
        {
            var bytes = await ctx.ReadThemeFontAsync!("minecraft-loading", "minecraft-ae.woff2", _lifetime.Token);
            if (bytes != null) Send(new { type = "pixelFont", data = Convert.ToBase64String(bytes) });
            else _fontRequested = false;
        }
        catch (Exception) { _fontRequested = false; } // Keep the system font.
    }

    private static string Document()
    {
        static string Read(string asset)
        {
            string key = "BetterRadio.Quick.Skin.Web." + asset.Replace('/', '.');
            using var stream = typeof(RadioView).Assembly.GetManifestResourceStream(key)
                ?? throw new FileNotFoundException(key);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().ReplaceLineEndings("\n");
        }
        string html = Read("index.html");
        foreach (var css in new[] { "glass/glass.css", "style.css" })
            html = html.Replace($"<link rel=\"stylesheet\" href=\"{css}\">", "<style>" + Read(css) + "</style>");
        var hashes = new List<string>();
        foreach (var js in new[] { "glass/core.js", "glass/optics.js", "glass/button.js", "glass/surface.js", "art.js", "app.js" })
        {
            var script = Read(js);
            hashes.Add("'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script))) + "'");
            html = html.Replace($"<script src=\"{js}\"></script>", "<script>" + script + "</script>");
        }
        return html.Replace("__HASHES__", string.Join(" ", hashes));
    }

    private async void Loaded(object sender, RoutedEventArgs args)
    {
        if (_started || _disposed) return;
        _started = true;
        try
        {
            _stage = _root.XamlRoot.Content;
            _stage.AddHandler(UIElement.PointerPressedEvent, _outside, true);
            await _browser.EnsureCoreWebView2Async().AsTask().WaitAsync(TimeSpan.FromSeconds(10), _lifetime.Token);
            if (_disposed) return;
            _core = _browser.CoreWebView2;
            _core.Settings.AreDevToolsEnabled = false;
            _core.Settings.AreHostObjectsAllowed = false;
            _core.Settings.AreDefaultContextMenusEnabled = false;
            _core.Settings.IsStatusBarEnabled = false;
            _core.Settings.IsZoomControlEnabled = false;
            bool initial = true;
            _core.NavigationStarting += (_, e) =>
            {
                if (!initial || !(e.Uri == "about:blank" || e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
                    e.Cancel = true;
                initial = false;
            };
            _core.NewWindowRequested += (_, e) => e.Handled = true;
            _core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            _core.ProcessFailed += (_, _) => _context?.ShowFallback();
            _core.WebMessageReceived += Receive;
            _core.NavigateToString(Document());
            await Task.Delay(8000, _lifetime.Token);
            if (!_painted) _context?.ShowFallback();
        }
        catch (Exception) { _context?.ShowFallback(); }
    }

    private void Outside(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _browser.Height <= 236) return;
        var pt = args.GetCurrentPoint(_browser).Position;
        if (pt.X < 0 || pt.Y < 0 || pt.X > _browser.Width || pt.Y > _browser.Height)
            Send(new { type = "dismiss" });
    }

    private void Send(object value)
    {
        if (_disposed || _core == null) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(value)); }
        catch (Exception) { _context?.ShowFallback(); }
    }

    private void Receive(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || _context is not { } ctx || e.Source != "about:blank" || e.WebMessageAsJson.Length > 4096) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            string Get(string key) => doc.RootElement.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
            string type = Get("type"), arg = Get("arg");
            if (type == "error") { ctx.ShowFallback(); return; }
            if (type == "ready" && !_ready) { _ready = true; Paint(); return; }
            if (!_ready || Get("epoch") != _epoch) return;
            switch (type)
            {
                case "paint": _painted = true; break;
                case "choose" when _actions.TryGetValue(arg, out var action):
                    ctx.Command(action.Command, action.Argument);
                    break;
                case "theme" when arg is "auto" or "glass" or "pixel":
                    ctx.Widget.Settings.Set("radio.skin", arg);
                    ctx.Widget.Settings.Save();
                    Update(_body!, ctx);
                    break;
                case "art": _ = LoadImage(arg); break;
                case "flyout":
                    double height = 236;
                    if (arg == "open")
                    {
                        ctx.BringToFront();
                        var root = _root.XamlRoot;
                        var top = _root.TransformToVisual(root.Content).TransformPoint(default).Y;
                        height = Math.Clamp(root.Size.Height - top + 12, 236, 475);
                    }
                    _browser.Height = height;
                    Send(new { type = "bounds", height });
                    break;
            }
        }
        catch (Exception) { ctx.ShowFallback(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _context = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _root.Loaded -= Loaded;
        if (_stage != null) _stage.RemoveHandler(UIElement.PointerPressedEvent, _outside);
        _stage = null;
        if (_core != null) _core.WebMessageReceived -= Receive;
        _browser.Close();
        _actions.Clear();
        _images.Clear();
        _body = null;
        _page = null;
    }
}
