#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DeepSeekHarnessLauncher;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.InfoHost;

internal sealed record InfoMessage(
    string Command,
    string Title = "",
    string Detail = "",
    string NoticeId = "",
    string[]? Buttons = null,
    bool IsLocal = true,
    bool AutoDismiss = true,
    string PublishedAt = "",
    bool Muted = true,
    string Theme = "System",
    string Material = "Mica",
    string WindowStyle = "Windows11",
    string Accent = "#0078D7",
    string Sound = "none",
    int Volume = 50,
    bool SoundOnly = false,
    bool PlainText = true,
    bool ReduceMotion = false,
    bool TwoLinePreview = false);

internal static class Program
{
    private const string SessionPrefix = "DafeiyuGo.Info.";
    private static InfoApplication? _application;

    [STAThread]
    private static void Main(string[] args)
    {
        bool isStarScoutReport = args.Any(a => string.Equals(a, "--star-scout-report", StringComparison.OrdinalIgnoreCase));
#if DEBUG
        bool isStarScoutDemo = args.Any(a => string.Equals(a, "--star-scout-demo", StringComparison.OrdinalIgnoreCase));
#else
        bool isStarScoutDemo = false;
#endif
        bool cloudBackup = args.Contains("--cloud-save-backup");
        if (isStarScoutReport || isStarScoutDemo || cloudBackup)
        {
            string sTheme = GetOption(args, "--theme=", "Dark");
            try
            {
                WinRT.ComWrappersSupport.InitializeComWrappers();
                Application.Start(_ =>
                {
                    var dispatcher = DispatcherQueue.GetForCurrentThread();
                    SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                    _application = new InfoApplication(string.Empty, sTheme,
                        GetOption(args, "--material=", "Mica"), GetOption(args, "--window-style=", "Windows11"),
                        cloudBackup ? "#F4CB7D" : GetOption(args, "--accent=", "#D65BFF"),
                        starScoutMode: cloudBackup ? StarScoutHostMode.CloudBackup :
                            isStarScoutDemo ? StarScoutHostMode.Demo : StarScoutHostMode.Stdin,
                        resultOnly: args.Contains("--result-only"),
                        reduceMotion: args.Contains("--reduce-motion"),
                        scoutTitle: GetOption(args, "--title=", cloudBackup ? "云存档" : "星探飞船收集中"),
                        scoutDetail: GetOption(args, "--detail=", cloudBackup ? "正在上传至云服务器: 0.00/0.00 MB" : "收集零碎的帧数碎片..."));
                });
            }
            catch (Exception error)
            {
                Debug.WriteLine($"StarScout InfoHost failed: {error.Message}");
            }
            return;
        }

        if (args.Length < 2 || !args[0].StartsWith(SessionPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[0][SessionPrefix.Length..], "N", out _) ||
            !int.TryParse(args[1], out int parentId) || !IsParentRunning(parentId))
            return;

        string theme = GetOption(args, "--theme=", "System");
        string material = GetOption(args, "--material=", "Mica");
        string windowStyle = GetOption(args, "--window-style=", "Windows11");
        string accent = GetOption(args, "--accent=", "#0078D7");
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                _application = new InfoApplication(args[0], theme, material, windowStyle, accent);
            });
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Launcher info host failed: {error.Message}");
        }
    }

    private static bool IsParentRunning(int parentId)
    {
        try { return !Process.GetProcessById(parentId).HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static string GetOption(string[] args, string prefix, string fallback) =>
        args.FirstOrDefault(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..] ?? fallback;
}

internal enum StarScoutHostMode { None, Stdin, Demo, CloudBackup }

internal sealed record StarScoutProgressMessage(
    double Percent = 0,
    string Text = "",
    bool Done = false,
    bool Ok = false,
    string Sound = "none",
    int Volume = 50,
    bool SilentClose = false,
    string Title = "",
    bool SwitchToScout = false);

public sealed partial class InfoApplication : Application
{
    private readonly string _session;
    private readonly string _theme;
    private readonly string _material;
    private readonly string _windowStyle;
    private readonly string _accent;
    private readonly StarScoutHostMode _starScoutMode;
    private readonly bool _resultOnly;
    private readonly bool _reduceMotion;
    private readonly string _scoutTitle;
    private readonly string _scoutDetail;
    private InfoWindow? _window;
    private DispatcherQueueTimer? _closeMonitor;

    internal InfoApplication(string session, string theme, string material, string windowStyle, string accent,
        StarScoutHostMode starScoutMode = StarScoutHostMode.None, bool resultOnly = false,
        bool reduceMotion = false, string scoutTitle = "", string scoutDetail = "")
    {
        InitializeComponent();
        _session = session;
        _theme = theme;
        _material = material;
        _windowStyle = windowStyle;
        _accent = accent;
        _starScoutMode = starScoutMode;
        _resultOnly = resultOnly;
        _reduceMotion = reduceMotion;
        _scoutTitle = scoutTitle;
        _scoutDetail = scoutDetail;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (_starScoutMode == StarScoutHostMode.None)
        {
            _ = ReceiveAsync();
            return;
        }
        ApplyAppearance(_theme, _material, _windowStyle, _accent);
        var window = CreateWindow(_reduceMotion);
        if (!_resultOnly)
        {
            if (_starScoutMode == StarScoutHostMode.CloudBackup)
                window.Update(_scoutTitle, _scoutDetail, 0);
            else
                window.ShowStarScout(_scoutTitle, _scoutDetail, _starScoutMode == StarScoutHostMode.Demo ? 16 : 5);
            window.Show();
        }
        _ = _starScoutMode == StarScoutHostMode.Demo
            ? RunStarScoutDemoAsync(window) : ReadStarScoutStdinAsync(window);
    }

    private InfoWindow CreateWindow(bool reduceMotion)
    {
        var window = new InfoWindow(DispatcherQueue.GetForCurrentThread(), reduceMotion, _starScoutMode == StarScoutHostMode.CloudBackup);
        _window = window;
        _closeMonitor = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _closeMonitor.Interval = TimeSpan.FromMilliseconds(100);
        _closeMonitor.Tick += (_, _) =>
        {
            if (_window?.IsClosed == true)
            {
                _closeMonitor.Stop();
                Exit();
            }
        };
        _closeMonitor.Start();
        return window;
    }

    private async Task ReceiveAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var pipe = new NamedPipeClientStream(".", _session, PipeDirection.In, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null || line.Length > 32768)
                throw new InvalidDataException("Invalid notification payload.");

            var message = JsonSerializer.Deserialize<InfoMessage>(line);
            if (message is { Command: "Notice", SoundOnly: true })
            {
#if DEBUG
                await NoticeSound.PlayAsync(message.Sound, message.Volume);
#else
                if (message.Sound == "message") await NoticeSound.PlayAsync("message", message.Volume);
#endif
                Exit();
                return;
            }
            if (message is not { Command: "Notice" } || string.IsNullOrWhiteSpace(message.NoticeId) ||
                string.IsNullOrWhiteSpace(message.Title) || message.Detail is null || message.Title.Length > 256 ||
                message.Detail.Length > 4096 || message.NoticeId.Length > 128 || message.Accent is null ||
                message.Accent.Length != 7 || (message.Buttons?.Length ?? 0) > 2)
                throw new InvalidDataException("Invalid notification message.");

            var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startAnimation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var audio = NoticeSound.PlayAsync(message.Sound == "message" ? message.Sound : "none", message.Volume,
                firstFrame.Task, startAnimation, () => _window?.IsClosing == true);
            ApplyAppearance(message.Theme, message.Material, message.WindowStyle, message.Accent);
            var window = CreateWindow(message.ReduceMotion);
            window.PendingAudio = audio;
            window.AudioReady = startAnimation.Task;
            window.FirstFrame = firstFrame;
            window.NoticeDisplayed += _ =>
            {
                try
                {
                    Console.Out.WriteLine("visible");
                    Console.Out.Flush();
                }
                catch (IOException) { }
            };
            window.ShowNotice(message.NoticeId, message.Title, message.Detail, message.PlainText, message.TwoLinePreview);
            window.Show();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidDataException)
        {
            Debug.WriteLine($"Launcher info message was not displayed: {error.Message}");
            _window?.Close();
            Exit();
        }
    }

    private static async Task RunStarScoutDemoAsync(InfoWindow window)
    {
        try
        {
            await Task.Delay(1100);
            window.ShowStarScout("星探飞船收集中", "收集零碎的帧数碎片...", 35);
            await Task.Delay(1200);
            window.ShowStarScout("星探飞船收集中", "翻日志查字典中...", 70);
            await Task.Delay(1200);
            window.ShowStarScout("星探飞船收集中", "向星探总部发报中...", 94);
            await Task.Delay(1100);
            window.CompleteStarScout(ok: true, "星探数据已送达总部", "已送达总部，感谢星探贡献！");
        }
        catch { }
    }

    private async Task ReadStarScoutStdinAsync(InfoWindow window)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        bool completed = false;
        bool cloud = _starScoutMode == StarScoutHostMode.CloudBackup;
        long lastStepTick = Environment.TickCount64;
        try
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            while (!window.IsClosing)
            {
                string? line = await reader.ReadLineAsync();
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line) || line.Length > 4096)
                    continue;
                var msg = JsonSerializer.Deserialize<StarScoutProgressMessage>(line, opts);
                if (msg is null) continue;
                if (msg.SilentClose)
                {
                    window.Close();
                    return;
                }
                if (_resultOnly && !msg.Done) continue;
                if (msg.SwitchToScout && !msg.Done) cloud = false;

                long elapsed = Environment.TickCount64 - lastStepTick;
                int minGap = msg.Done ? 240 : 180;
                if (elapsed < minGap)
                    await Task.Delay((int)(minGap - elapsed));
                if (window.IsClosing)
                    break;
                lastStepTick = Environment.TickCount64;

                if (msg.Done)
                {
                    completed = true;
                    if (cloud)
                        window.CompleteInfo(msg.Ok ? InfoOutcome.Success : InfoOutcome.Failure, _scoutTitle, msg.Text);
                    else
                        window.CompleteStarScout(msg.Ok, msg.Title, msg.Text);
                    if (_resultOnly) window.Show();
                    if (msg.Ok && !cloud)
                        window.PendingAudio = NoticeSound.PlayAsync(msg.Sound, msg.Volume);
                    break;
                }
                string stageDetail = string.IsNullOrWhiteSpace(msg.Text)
                    ? _scoutDetail
                    : msg.Text.Trim();
                if (cloud)
                    window.Update(_scoutTitle, stageDetail, msg.Percent);
                else
                    window.ShowStarScout(string.IsNullOrWhiteSpace(msg.Title) ? _scoutTitle : msg.Title, stageDetail, msg.Percent);
            }
        }
        catch { }

        // EOF, a cancelled upload or a malformed frame do not constitute a successful submission.
        if (!completed && !window.IsClosing)
            window.Close();
    }

    private static void ApplyAppearance(string theme, string material, string windowStyle, string accent)
    {
        CornerRadiusHelper.SetWindowStyle(windowStyle);
        LauncherAppearance.SetTheme(theme switch
        {
            "Dark" => ElementTheme.Dark,
            "Light" => ElementTheme.Light,
            _ => ElementTheme.Default
        });
        LauncherAppearance.SetMaterial(Enum.TryParse(material, true, out LauncherMaterialKind kind)
            ? kind : LauncherMaterialKind.Mica);
        if (TryParseAccent(accent, out var color))
            Application.Current.Resources["LauncherInfoAccentBrush"] = new SolidColorBrush(color);
    }

    private static bool TryParseAccent(string value, out Windows.UI.Color color)
    {
        if (value is { Length: 7 } && value[0] == '#' &&
            uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
        {
            color = ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        color = default;
        return false;
    }
}
