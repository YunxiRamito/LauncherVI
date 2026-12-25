namespace LauncherVI;

using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

/// <summary>
/// 诱饵窗口上要显示的文案：标题 + 三行正文（第三行的重点单独一段）+ 三个只做样子的按钮。
/// </summary>
internal readonly record struct LauncherCrashDecoyContent(
    string Title,
    string Shout,
    string Notice,
    string AdvicePrefix,
    string AdviceStrong,
    string AdviceSuffix,
    string ViewLogText,
    string CopyReportText,
    string OkText,
    string RemoteNotice = "",
    string DismissDecoyText = "");

/// <summary>
/// 崩溃弹窗的「截图诱饵」。
/// <para>
/// 截图软件走的是桌面合成（<c>CopyFromScreen</c> / BitBlt / PrintScreen / 截图工具都一样）。
/// 给主窗口设上 <c>SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)</c> 之后，这块矩形在截图里
/// 变成透明的，露出来的是**下一层窗口**。弹窗本身是主窗口上的 <c>ContentDialog</c>（不是独立
/// HWND），所以只能连整个主窗口一起排除 —— 于是诱饵要顶住整块客户区：
/// </para>
/// <list type="number">
/// <item>排除生效**之前**先把客户区抓成一张位图当底图（<see cref="LauncherCrashWindowInterop.TrySnapshotClientAreaAsync"/>），
/// 截图里因此还是「启动器 + 一个弹窗」，而不是被掏空的一片空白；</item>
/// <item>在主窗口正下方压一个同尺寸的诱饵窗口，位置/尺寸/DPI 变化全程跟着主窗口客户区，
/// 底图上叠一层半透明遮罩和诱饵文案（「！？猪猪？！ / 你刚刚截图了对吧？」），
/// 版式和真弹窗同一套（<see cref="LauncherCrashCard"/>），按钮只是摆设；</item>
/// <item>弹窗关掉（或主窗口关闭、抛异常）时恢复 <c>WDA_NONE</c> 并收掉诱饵 ——
/// 绝不能让启动器以后都从截图里消失。</item>
/// </list>
/// <para>
/// 老系统（Win10 1903 之前）不支持 <c>WDA_EXCLUDEFROMCAPTURE</c>：调用返回 false 就静默降级 ——
/// 不建诱饵、不报错，弹窗照常用。诱饵窗口自己不设 affinity，否则截图里连诱饵都没有。
/// </para>
/// </summary>
internal sealed class LauncherCrashDecoy : IDisposable
{
    private const int SyncIntervalMilliseconds = 400;

    private readonly Window _owner;
    private readonly Window _window;
    private readonly nint _ownerHwnd;
    private readonly nint _decoyHwnd;
    private readonly DispatcherQueueTimer _syncTimer;
    private Button? _dismissButton;
    private bool _decoyVisible;
    private bool _armed;
    private bool _disposed;

    private LauncherCrashDecoy(Window owner, Window decoy, nint ownerHwnd, nint decoyHwnd, Button? dismissButton)
    {
        _owner = owner;
        _window = decoy;
        _ownerHwnd = ownerHwnd;
        _decoyHwnd = decoyHwnd;
        _dismissButton = dismissButton;

        // 窗口挪动 / 缩放 / 换显示器（DPI 变了物理尺寸就变）都要跟上：客户区在物理像素里的
        // 矩形由 GetClientRect + ClientToScreen 现算，所以 DPI 变化不需要单独换算。
        // 定时器是最后一道兜底：万一某个路径只挪了窗口没报事件，诱饵也不会错位露出来。
        _syncTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _syncTimer.Interval = TimeSpan.FromMilliseconds(SyncIntervalMilliseconds);
        _syncTimer.Tick += (_, _) => SyncBounds();
        owner.AppWindow.Changed += Owner_Changed;
        owner.VisibilityChanged += Owner_VisibilityChanged;
        owner.Closed += Owner_Closed;
    }

    /// <summary>
    /// 给主窗口装上截图排除并压一个诱饵。
    /// </summary>
    /// <returns>接管期间的句柄；系统不支持或被拒绝时返回 <c>null</c>（弹窗照常用）。</returns>
    internal static async Task<LauncherCrashDecoy?> TryShowAsync(Window owner, LauncherCrashDecoyContent content,
        LauncherPalette palette, bool rounded)
    {
        Window? decoy = null;
        LauncherCrashDecoy? instance = null;
        try
        {
            nint ownerHwnd = LauncherCrashWindowInterop.HandleOf(owner);
            if (ownerHwnd == 0)
                return null;

            // 底图必须在排除生效之前抓。抓图期间主窗口可能已经关闭。
            ImageSource? backdrop = await LauncherCrashWindowInterop.TrySnapshotClientAreaAsync(ownerHwnd);
            if (LauncherCrashWindowInterop.HandleOf(owner) != ownerHwnd)
                return null;

            decoy = new Window();
            if (decoy.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
            }

            var built = BuildContent(content, palette, rounded, backdrop);
            decoy.Content = built.Root;

            nint decoyHwnd = LauncherCrashWindowInterop.HandleOf(decoy);
            if (decoyHwnd == 0)
                throw new InvalidOperationException("诱饵窗口没有 HWND。");
            LauncherCrashWindowInterop.MakeOverlay(decoyHwnd);

            instance = new LauncherCrashDecoy(owner, decoy, ownerHwnd, decoyHwnd, built.DismissButton);
            instance.SyncBounds();
            decoy.AppWindow.Show(activateWindow: false);
            instance._decoyVisible = true;
            instance.SyncBounds();
            instance._syncTimer.Start();

            // 诱饵已经就位（屏幕上仍然只看得见弹窗），再申请排除。
            // 老系统上这一步会失败：错误码留在日志里，诱饵收掉，弹窗照常显示。
            if (!LauncherCrashWindowInterop.ExcludeFromCapture(ownerHwnd, out int error))
            {
                Engine.LauncherLog.Write("ui", $"截图排除不可用（Win32 {error}），崩溃弹窗不开诱饵，照常显示。");
                instance.Dispose();
                return null;
            }

            instance._armed = true;
            Engine.LauncherLog.Write("ui", $"崩溃弹窗已启用截图排除，诱饵窗口 {instance.BoundsText()}");
            return instance;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException
                                          or InvalidCastException or OutOfMemoryException or NotImplementedException
                                          or NotSupportedException or UnauthorizedAccessException or OperationCanceledException)
        {
            Engine.LauncherLog.Write("ui", $"截图诱饵没能建起来，弹窗照常显示：{error.Message}");
            if (instance is not null)
                instance.Dispose();
            else if (decoy is not null)
            {
                try { decoy.Close(); }
                catch (Exception closeError) when (IsWindowUnavailable(closeError)) { }
            }
            return null;
        }
    }

    /// <summary>
    /// 和主窗口客户区重合，并塞进它正下方。主窗口最小化 / 隐藏时诱饵一起藏起来：
    /// 否则它会在主窗口消失后露在屏幕上，诱饵就不再是诱饵了。
    /// </summary>
    private void SyncBounds()
    {
        if (_disposed)
            return;

        bool hidden = LauncherCrashWindowInterop.IsMinimized(_ownerHwnd) || !_owner.AppWindow.IsVisible;
        if (hidden)
        {
            if (_decoyVisible)
            {
                _window.AppWindow.Hide();
                _decoyVisible = false;
            }
            return;
        }

        if (!LauncherCrashWindowInterop.TryGetClientRectOnScreen(_ownerHwnd, out RectInt32 rect))
            return;

        if (!_decoyVisible)
        {
            _window.AppWindow.Show(activateWindow: false);
            _decoyVisible = true;
        }

        // insertAfter = 主窗口 HWND：诱饵被塞进主窗口的正下层，既不会被看见（主窗口盖着它），
        // 又正好是「主窗口不进截图」之后露出来的那一层。
        LauncherCrashWindowInterop.PlaceBelow(_decoyHwnd, _ownerHwnd, rect);
    }

    /// <summary>
    /// 将诱饵窗口上的「我已知晓，本次启动不再弹窗」按钮像素级对齐到主窗口真弹窗内同名按钮的位置，
    /// 便于远程控制/录屏用户在看到诱饵画面时也能精准点中下方穿透的真按钮并立即解除诱饵。
    /// </summary>
    internal void AlignDismissButton(Windows.Foundation.Rect clientDipRect, double ownerScale = 1.0)
    {
        if (_disposed || _dismissButton is null || clientDipRect.Width <= 1 || clientDipRect.Height <= 1)
            return;
        double decoyScale = _window.Content?.XamlRoot?.RasterizationScale ?? ownerScale;
        double ratio = decoyScale > 0 && ownerScale > 0 ? ownerScale / decoyScale : 1.0;
        double left = clientDipRect.X * ratio;
        double top = clientDipRect.Y * ratio;
        double width = clientDipRect.Width * ratio;
        double height = clientDipRect.Height * ratio;
        Canvas.SetLeft(_dismissButton, left);
        Canvas.SetTop(_dismissButton, top);
        _dismissButton.Width = width;
        _dismissButton.Height = height;
        _dismissButton.Visibility = Visibility.Visible;
    }

    private string BoundsText() =>
        LauncherCrashWindowInterop.TryGetClientRectOnScreen(_ownerHwnd, out RectInt32 rect)
            ? $"{rect.X},{rect.Y} {rect.Width}x{rect.Height}"
            : "(客户区未知)";

    private void Owner_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange || args.DidPresenterChange)
            SyncBounds();
    }

    private void Owner_VisibilityChanged(object sender, WindowVisibilityChangedEventArgs args) => SyncBounds();

    private void Owner_Closed(object sender, WindowEventArgs args) => Dispose();

    private static bool IsWindowUnavailable(Exception error) =>
        error is COMException or InvalidOperationException or NotImplementedException or NotSupportedException;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // 无论窗口还支不支持其余清理调用，先恢复主窗口截图。
        LauncherCrashWindowInterop.RestoreCapture(_ownerHwnd);
        try { _syncTimer.Stop(); }
        catch (Exception error) when (IsWindowUnavailable(error)) { }
        try { _owner.AppWindow.Changed -= Owner_Changed; }
        catch (Exception error) when (IsWindowUnavailable(error)) { }
        try { _owner.VisibilityChanged -= Owner_VisibilityChanged; }
        catch (Exception error) when (IsWindowUnavailable(error)) { }
        try { _owner.Closed -= Owner_Closed; }
        catch (Exception error) when (IsWindowUnavailable(error)) { }

        if (_armed)
            Engine.LauncherLog.Write("ui", "崩溃弹窗已关闭，启动器恢复正常参与截图。");

        try { _window.Close(); }
        catch (Exception error) when (IsWindowUnavailable(error))
        {
            Engine.LauncherLog.Write("ui", $"诱饵窗口关闭失败：{error.Message}");
        }
    }

    private static (UIElement Root, Button? DismissButton) BuildContent(LauncherCrashDecoyContent content,
        LauncherPalette palette, bool rounded, ImageSource? backdrop)
    {
        var lines = new List<UIElement>
        {
            // 文字色一律 palette.Text：palette.Title 是标题栏那层浅色底纹（浅色主题下接近纯白），
            // 当字色用就是白字白底看不见 —— 真弹窗的标题也是用 Text 画的。
            LauncherCrashCard.Line(content.Title, 18, palette.Text, Microsoft.UI.Text.FontWeights.SemiBold),
            LauncherCrashCard.Line(content.Shout, 15, palette.Text, Microsoft.UI.Text.FontWeights.Bold),
            LauncherCrashCard.Line(content.Notice, 13, palette.Text, Microsoft.UI.Text.FontWeights.Normal),
            LauncherCrashCard.Emphasis(content.AdvicePrefix, content.AdviceStrong, content.AdviceSuffix, 13,
                palette.Text),
        };
        if (!string.IsNullOrWhiteSpace(content.RemoteNotice))
            lines.Add(LauncherCrashCard.Line(content.RemoteNotice, 12, palette.Muted, Microsoft.UI.Text.FontWeights.Normal));
        var buttons = new List<Button>();
        foreach (LauncherCrashCardButton descriptor in Buttons(content))
            buttons.Add(LauncherCrashCard.CreateButton(descriptor, palette, rounded));

        Border card = LauncherCrashCard.Build(lines, buttons, palette, rounded);
        // 弹窗在客户区里是居中的：诱饵上的这张卡也居中，截图里它正好压在弹窗原来的位置上。
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        card.Width = LauncherCrashCard.Width;

        var root = new Grid();
        if (backdrop is not null)
        {
            // 底图就是抓下来的客户区，1:1 铺满：截图里看起来还是原来那个启动器。
            root.Children.Add(new Image
            {
                Source = backdrop,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            });
            // 和 ContentDialog 的遮罩同款：整块变暗，弹窗才是「浮在上面」的。
            root.Children.Add(new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x4D, 0, 0, 0)),
            });
        }
        else
        {
            root.Background = new SolidColorBrush(palette.Background);
        }

        root.Children.Add(card);

        Button? dismissButton = null;
        if (!string.IsNullOrWhiteSpace(content.DismissDecoyText))
        {
            dismissButton = LauncherCrashCard.CreateButton(
                new(content.DismissDecoyText, "GameCrashDismissDecoyButton", false, null), palette, rounded);
            dismissButton.MinWidth = 0;
            dismissButton.Padding = new Thickness(12, 5, 12, 5);
            dismissButton.FontSize = 12;
            dismissButton.Visibility = Visibility.Collapsed;
            var overlay = new Canvas { IsHitTestVisible = false };
            overlay.Children.Add(dismissButton);
            root.Children.Add(overlay);
        }
        return (root, dismissButton);
    }

    private static List<LauncherCrashCardButton> Buttons(LauncherCrashDecoyContent content) => new()
    {
        new(content.ViewLogText, "PrimaryButton", false, null),
        new(content.CopyReportText, "SecondaryButton", false, null),
        new(content.OkText, "CloseButton", true, null),
    };
}
