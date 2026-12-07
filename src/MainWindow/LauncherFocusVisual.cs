using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LauncherVI;

/// <summary>
/// 键盘焦点视觉：**不画新的一圈**，改成让控件自己那圈边框在获得焦点时变样
/// （<c>BorderBrush</c> 换强调色、<c>BorderThickness</c> 加粗），失焦时原样还原。
/// <para>
/// 为什么这样做：WinUI 的系统焦点框是按「布局盒 + <c>FocusVisualMargin</c>」画的矩形，
/// <c>Control.CornerRadius</c> 完全不参与 —— 投影里根本没有 <c>FocusVisualCornerRadius</c> 这种东西
/// （能调的只有 <c>FocusVisualPrimaryBrush</c> / <c>FocusVisualPrimaryThickness</c> /
/// <c>FocusVisualMargin</c> / <c>UseSystemFocusVisuals</c>），所以圆角按钮上那圈永远是直角，
/// 半径 0 对控件的 6 / 7 / 14 一眼就看出套歪。
/// </para>
/// <para>
/// 也**不要**在外面再套一圈自己的描边：那会让按钮看起来多一层、比原来粗，而且仍然是"另一个形状"。
/// 这里改的是控件自己既有的边框属性 —— 模板里 <c>BorderBrush</c> / <c>BorderThickness</c> 本来就
/// TemplateBinding 到画底的那个元素上，描边的圆角天然等于控件自己的 <c>CornerRadius</c>：
/// 圆角档贴合，直角档（<c>ControlCornerRadius = 0</c>）自然也是直角，不需要任何"对齐"。
/// 全程不新建任何 <c>UIElement</c>、不改可视树结构、不参与布局。
/// </para>
/// <para>
/// 时机：只在 <see cref="FocusState.Keyboard"/> 时生效（鼠标点出来的焦点是
/// <see cref="FocusState.Pointer"/>，不动），并把系统焦点框关掉避免双圈。
/// 高对比度交回系统焦点框：那套描边保证可辨识，比自己调色更稳。
/// </para>
/// <para>
/// 和 <see cref="LauncherCornerStyle"/> 的关系：那边扫完圆角顺手调一次 <see cref="Adopt"/>，
/// 于是「创建控件 → Sweep 一次」就把圆角和焦点两条都齐了，各面板不用再写第二套。
/// </para>
/// </summary>
internal static class LauncherFocusVisual
{
    private const string LogArea = "focus-ring";

    /// <summary>焦点态的边框粗细：比原来的粗一点，0 边框的控件也因此看得见。</summary>
    private const double FocusedBorderThickness = 2;

    /// <summary>框架自己的焦点框笔刷键：解析出来是白色（浅色主题）/黑色（深色），不能当强调色用。</summary>
    private static readonly string[] FrameworkFocusBrushKeys =
    {
        "SystemControlFocusVisualPrimaryBrush",
        "FocusStrokeColorOuterBrush",
        "ListViewItemFocusVisualPrimaryBrush",
        "GridViewItemFocusVisualPrimaryBrush"
    };

    /// <summary>一个控件登记的两组值：改之前的原值，以及我们现在贴上去的值（用于只还原自己改的部分）。</summary>
    private sealed class Look
    {
        internal Look(FrameworkElement host, Brush? brush, Thickness thickness)
        {
            Host = host;
            OriginalBrush = brush;
            OriginalThickness = thickness;
        }

        /// <summary>真正承载边框的那个元素：控件自己，或列表行模板里的 presenter（模板里本来就有）。</summary>
        internal FrameworkElement Host { get; }

        internal Brush? OriginalBrush { get; }
        internal Thickness OriginalThickness { get; }

        internal Brush? AppliedBrush { get; set; }
        internal Thickness AppliedThickness { get; set; }
        internal bool Highlighted { get; set; }
    }

    /// <summary>控件 → 它自己那份登记（键弱引用，列表行回收时自动消失）。</summary>
    private static readonly ConditionalWeakTable<Control, Look> Looks = new();

    private static readonly ConditionalWeakTable<Control, object> Hooked = new();
    private static readonly ConditionalWeakTable<ListViewBase, object> WatchedLists = new();
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);

    // 强调色笔刷按色值缓存：焦点来回切也不反复造对象。
    private static readonly Dictionary<Color, SolidColorBrush> AccentBrushes = new();

    private static AccessibilitySettings? _accessibility;

    /// <summary>高对比度：把焦点视觉交回系统（保证可辨识），自己不动边框。</summary>
    private static bool HighContrast
    {
        get
        {
            try
            {
                _accessibility ??= new AccessibilitySettings();
                return _accessibility.HighContrast;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>扫一棵子树（一整个面板、一整行卡片）。返回本次新接管的控件个数。</summary>
    internal static int Sweep(DependencyObject? root)
    {
        if (root is null)
            return 0;

        int adopted = Adopt(root) ? 1 : 0;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < children; index++)
            adopted += Sweep(VisualTreeHelper.GetChild(root, index));
        return adopted;
    }

    /// <summary>接管单个元素；重复调用直接返回 false。只挂事件、记原值，不建任何元素。</summary>
    internal static bool Adopt(DependencyObject? element)
    {
        switch (element)
        {
            case ListViewBase list:
                WatchContainers(list);
                return false;
            case Control control when IsTarget(control):
                return AdoptControl(control);
            default:
                return false;
        }
    }

    /// <summary>主题 / 高对比度变了以后，把已经贴上去的边框换成新强调色（或整体交给系统）。</summary>
    internal static void Refresh()
    {
        foreach (var pair in Looks)
            if (pair.Value.Highlighted && pair.Key.FocusState == FocusState.Keyboard)
                Highlight(pair.Key);
    }

    /// <summary>
    /// 哪些控件适合「改自己边框」：模板里 <c>BorderBrush</c> / <c>BorderThickness</c> 真的绑到了
    /// 画底元素上的那几类。拿不到自己边框的不接管、沿用系统默认 —— 例如
    /// <see cref="CheckBox"/> / <see cref="RadioButton"/>（可见外形只有左边一个小方框，
    /// 控件盒子的边框跟它不是一回事）。
    /// </summary>
    private static bool IsTarget(Control control) => control switch
    {
        CheckBox or RadioButton => false,
        ToggleButton or Button => true,
        ComboBox => true,
        TextBox or PasswordBox or RichEditBox => true,
        SelectorItem => true,
        _ => false
    };

    private static bool AdoptControl(Control control)
    {
        if (Hooked.TryGetValue(control, out _))
            return false;

        Hooked.Add(control, new object());
        SyncSystemVisuals(control);

        control.GotFocus += (_, _) =>
        {
            if (control.FocusState != FocusState.Keyboard)
                return; // 鼠标点出来的焦点不动边框
            SyncSystemVisuals(control);
            Highlight(control);
        };
        control.LostFocus += (_, _) => Restore(control);
        // 行容器复用 / 浮层关掉：别把强调色边框留在上面。
        control.Unloaded += (_, _) => Restore(control);

        if (control.FocusState == FocusState.Keyboard)
            Highlight(control);
        return true;
    }

    /// <summary>列表行是模板生成 + 复用的容器，挂一次回调，之后每次实化都顺手接管。</summary>
    private static void WatchContainers(ListViewBase list)
    {
        if (WatchedLists.TryGetValue(list, out _))
            return;

        WatchedLists.Add(list, new object());
        // 行容器实化那一刻模板才建起来：圆角（含模板里 presenter 的角）和焦点接管一起补一遍。
        list.ContainerContentChanging += (_, args) =>
        {
            if (args.ItemContainer is { } container)
                LauncherCornerStyle.Sweep(container);
        };
    }

    /// <summary>普通档关系统那圈（否则双圈），高对比度交回系统。</summary>
    private static void SyncSystemVisuals(Control control)
    {
        bool system = HighContrast;
        if (control.UseSystemFocusVisuals != system)
            control.UseSystemFocusVisuals = system;
    }

    /// <summary>
    /// 焦点态：把**控件自己**的边框换成强调色并加粗。圆角不参与计算 —— 那是控件自己的
    /// <c>CornerRadius</c>，所以圆角档贴合、直角档自然是直角。
    /// </summary>
    private static void Highlight(Control control)
    {
        if (HighContrast)
            return;

        // 列表行真正画底的是模板里的 presenter；它要等模板实例化出来，没有就等下一次焦点。
        FrameworkElement? host = HostOf(control);
        if (host is null || !host.IsLoaded)
            return;

        var look = Looks.GetValue(control, _ => new Look(host, GetBrush(host), GetThickness(host)));
        Color color = ResolveColor(control);
        var brush = BrushFor(color);
        Thickness thickness = Thicken(look.OriginalThickness);

        look.AppliedBrush = brush;
        look.AppliedThickness = thickness;
        look.Highlighted = true;

        if (!ReferenceEquals(GetBrush(look.Host), brush))
            SetBrush(look.Host, brush);
        if (!SameThickness(GetThickness(look.Host), thickness))
            SetThickness(look.Host, thickness);

        LogOnce(control, look, thickness, color);
    }

    /// <summary>失焦：只还原「我们自己贴上去的那份」，别的代码在这期间改过的边框不去覆盖。</summary>
    private static void Restore(Control control)
    {
        if (!Looks.TryGetValue(control, out var look) || !look.Highlighted)
            return;

        look.Highlighted = false;
        FrameworkElement host = look.Host;

        if (ReferenceEquals(GetBrush(host), look.AppliedBrush))
            SetBrush(host, look.OriginalBrush);
        if (SameThickness(GetThickness(host), look.AppliedThickness))
            SetThickness(host, look.OriginalThickness);

        look.AppliedBrush = null;
        look.AppliedThickness = default;
    }

    /// <summary>
    /// 边框画在谁身上：列表行的底铺在模板里的 <see cref="ListViewItemPresenter"/> 上（它就在模板里，
    /// 不是新图层），其余控件就是它自己。
    /// </summary>
    private static FrameworkElement? HostOf(Control control) =>
        control is SelectorItem ? Presenter(control) : control;

    private static ListViewItemPresenter? Presenter(DependencyObject control)
    {
        int children = VisualTreeHelper.GetChildrenCount(control);
        for (int index = 0; index < children; index++)
            if (VisualTreeHelper.GetChild(control, index) is ListViewItemPresenter presenter)
                return presenter;
        return null;
    }

    // ContentPresenter（列表行 presenter）和 Control 各有自己的 BorderBrush/BorderThickness DP，
    // 两者没有共同的带边框基类，所以按实际类型分派。
    private static Brush? GetBrush(FrameworkElement host) => host switch
    {
        ContentPresenter presenter => presenter.BorderBrush,
        Control control => control.BorderBrush,
        _ => null
    };

    private static void SetBrush(FrameworkElement host, Brush? brush)
    {
        switch (host)
        {
            case ContentPresenter presenter:
                presenter.BorderBrush = brush;
                break;
            case Control control:
                control.BorderBrush = brush;
                break;
        }
    }

    private static Thickness GetThickness(FrameworkElement host) => host switch
    {
        ContentPresenter presenter => presenter.BorderThickness,
        Control control => control.BorderThickness,
        _ => default
    };

    private static void SetThickness(FrameworkElement host, Thickness thickness)
    {
        switch (host)
        {
            case ContentPresenter presenter:
                presenter.BorderThickness = thickness;
                break;
            case Control control:
                control.BorderThickness = thickness;
                break;
        }
    }

    /// <summary>每一边取「原值」和 2 的较大者：0 边框的控件也要看得见，本来就粗的不去削细。</summary>
    private static Thickness Thicken(Thickness original) => new(
        Math.Max(original.Left, FocusedBorderThickness),
        Math.Max(original.Top, FocusedBorderThickness),
        Math.Max(original.Right, FocusedBorderThickness),
        Math.Max(original.Bottom, FocusedBorderThickness));

    private static bool SameThickness(Thickness left, Thickness right) =>
        left.Left == right.Left && left.Top == right.Top && left.Right == right.Right && left.Bottom == right.Bottom;

    private static SolidColorBrush BrushFor(Color color)
    {
        if (!AccentBrushes.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(color);
            AccentBrushes[color] = brush;
        }
        return brush;
    }

    /// <summary>
    /// 焦点边框色：优先用控件自己那支 <c>FocusVisualPrimaryBrush</c>（外壳是 <c>FocusBrush</c>、
    /// 日志页 <c>ConsoleAccentBrush</c>、仓库页 <c>PanelAccentBrush</c>，都跟着主题色走），
    /// 没有就退到外壳写进资源的强调色。框架默认的那支（浅色 <c>#FFFFFF</c> / 深色 <c>#E4000000</c>）
    /// 不算强调色 —— 在白卡片上等于看不见。
    /// </summary>
    private static Color ResolveColor(Control control)
    {
        if (control.FocusVisualPrimaryBrush is SolidColorBrush { Color.A: > 0 } own && !IsFrameworkFocusBrush(own))
            return own.Color;

        if (Application.Current.Resources.TryGetValue("FocusBrush", out object? focus)
            && focus is SolidColorBrush { Color.A: > 0 } accent)
            return accent.Color;

        if (Application.Current.Resources.TryGetValue("SystemAccentColor", out object? value) && value is Color color)
            return color;

        try
        {
            return new UISettings().GetColorValue(UIColorType.Accent);
        }
        catch (Exception)
        {
            return Colors.DodgerBlue;
        }
    }

    private static bool IsFrameworkFocusBrush(SolidColorBrush brush)
    {
        foreach (string key in FrameworkFocusBrushKeys)
        {
            if (!Application.Current.Resources.TryGetValue(key, out object? value))
                continue;
            if (value is SolidColorBrush candidate && (ReferenceEquals(candidate, brush) || candidate.Color == brush.Color))
                return true;
        }
        return false;
    }

    /// <summary>诊断用：写清楚改的是哪个既有属性、边框粗细从多少到多少、有没有新增元素。</summary>
    private static void LogOnce(Control control, Look look, Thickness thickness, Color color)
    {
        string message =
            $"焦点态改的是控件自己的边框（未新增元素）：{look.Host.GetType().Name}.BorderBrush=" +
            $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2} · BorderThickness " +
            $"{Format(look.OriginalThickness)} -> {Format(thickness)} · 圆角跟随控件自己的 CornerRadius";
        if (!Logged.Add($"{control.GetType().Name}|{message}"))
            return;
        LauncherLog.Write(LogArea, $"{control.GetType().Name}：{message}");
    }

    private static string Format(Thickness thickness) =>
        $"{thickness.Left:0.#}/{thickness.Top:0.#}/{thickness.Right:0.#}/{thickness.Bottom:0.#}";
}
