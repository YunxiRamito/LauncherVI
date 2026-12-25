using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>Win11 设计稿里的控制圆角（WinUI 主题资源 ControlCornerRadius）。</summary>
    private const double ControlDesignCornerRadius = 6;

    /// <summary>Win11 设计稿里的浮层圆角（WinUI 主题资源 OverlayCornerRadius）。</summary>
    private const double OverlayDesignCornerRadius = 10;

    // 下面几处圆角由代码显式设置，XAML 属性值又和它对不上，所以设计原值只能写在这里。
    private const double PrimaryActionDesignCornerRadius = 22;
    private const double ParamsButtonDesignCornerRadius = 14;
    private const double RepositoryPickerDesignCornerRadius = 12;
    private const double VersionBadgeDesignCornerRadius = 4;

    private int _cornerRadiiSynced;
    private readonly HashSet<FrameworkElement> _pendingCornerSync = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 窗口风格的总出口：资源级 + 代码级 + 元素级一次改完。
    /// <para>
    /// 三层不能合并：主题资源管得住走资源的原生控件（Button/TextBox/ComboBox/ContentDialog
    /// 和原生弹出层的描边），管不住 XAML 里写死的 CornerRadius 和代码 new 出来的卡片，
    /// 所以还要按可视树补一遍。原值登记与还原的规则在 <see cref="LauncherCornerStyle"/>，
    /// 各面板自己创建控件时也调那里，免得两套逻辑各记各的。
    /// </para>
    /// </summary>
    private void ApplyCornerRadii(bool rounded)
    {
        // ① 资源级：写进 Application.Resources 才不会随 RequestedTheme 重解析而丢。
        var resources = Application.Current.Resources;
        resources["ControlCornerRadius"] = new CornerRadius(rounded ? ControlDesignCornerRadius : 0);
        resources["OverlayCornerRadius"] = new CornerRadius(rounded ? OverlayDesignCornerRadius : 0);

        // ② 代码里显式设过的圆角：原值用常量登记，不去读控件当时的值（那一刻可能已经被折成 0）。
        ApplyDesignCornerRadius(LaunchButton, Control.CornerRadiusProperty,
            35, rounded);
        ApplyDesignCornerRadius(ForceStopButton, Control.CornerRadiusProperty,
            PrimaryActionDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(ParamsButton, Control.CornerRadiusProperty,
            ParamsButtonDesignCornerRadius, rounded);
        // 仓库选择器自身没有可见外形，7 是它原来跟着 _spatialControls 拿到的值。
        ApplyDesignCornerRadius(RepositoryPicker, Control.CornerRadiusProperty,
            RepositoryPickerDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(RepositoryPicker.FocusTargetButton, Control.CornerRadiusProperty,
            RepositoryPickerDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(VersionBadge, Border.CornerRadiusProperty,
            VersionBadgeDesignCornerRadius, rounded);
        // 面板自己管内部元素（行、搜索框、下拉），原来写死 true，现在跟着窗口风格走。
        RepositoryPickerPanel.ApplyCornerStyle(rounded);

        // ③ 元素级：把 XAML 里写死的角也拉平。头像不在这里列，交给遍历按它自己的 32 记住/还原，
        //    否则「切回来是正圆」会变成「切回来是 7」。
        _cornerRadiiSynced = 0;
        SyncCornerRadii(Root, rounded);
        SyncOpenPopupCornerRadii(rounded);

        // ④ 焦点霜化层是按钮圆角的镜像，放在最后按按钮的最终值再对一遍。
        _mainFocusFrost.SyncAllCornerRadii();

        if (rounded) ParamsButton.Height = 48;
        else ParamsButton.ClearValue(FrameworkElement.HeightProperty);

        LauncherLog.Write("appearance", rounded
            ? $"窗口风格：Win11（圆角）· 同步 {_cornerRadiiSynced} 个圆角元素{CornerRadiusProbe()}"
            : $"窗口风格：Win10（全部直角）· 同步 {_cornerRadiiSynced} 个圆角元素{CornerRadiusProbe()}");
    }

    /// <summary>记下设计原值再按当前档位落值（实现见 <see cref="LauncherCornerStyle"/>）。</summary>
    private void ApplyDesignCornerRadius(DependencyObject element, DependencyProperty property, double design,
        bool rounded) =>
        LauncherCornerStyle.Apply(element, property, new CornerRadius(design), rounded);

    private string CornerRadiusProbe() =>
        $"（启动按钮 {LaunchButton.CornerRadius.TopLeft:0} · 仓库按钮 " +
        $"{RepositoryPicker.FocusTargetButton.CornerRadius.TopLeft:0} · " +
        $"版本角标 {VersionBadge.CornerRadius.TopLeft:0}）";

    /// <summary>按档位扫一棵可视子树；返回值累加进本次同步计数（写日志用）。</summary>
    private void SyncCornerRadii(DependencyObject? root, bool rounded) =>
        _cornerRadiiSynced += LauncherCornerStyle.Sweep(root, rounded);

    /// <summary>
    /// 弹出层（MenuFlyout / ComboBox 下拉）挂在独立的可视树上，主树遍历够不着，
    /// 这里按 XamlRoot 把当前打开的那些补一遍。还没打开的只能等它打开时再补。
    /// </summary>
    private void SyncOpenPopupCornerRadii(bool rounded)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return;

        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            if (popup.Child is { } child)
            {
                SmoothVisualEdges(child);
                SyncCornerRadii(child, rounded);
            }
    }

    // Popups have separate visual roots. Set the inherited edge mode once per root,
    // without promoting every card and list row to an independent visual.
    private static void SmoothVisualEdges(UIElement root)
    {
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).BorderMode =
            Microsoft.UI.Composition.CompositionBorderMode.Soft;
    }

    /// <summary>
    /// 给外壳之外的时机用（Root.Loaded、设置页打开、浮层弹出、下拉展开）：按当前档位再补一遍。
    /// 模板要到这些时机才实例化，构造期那一遍看不到它们。
    /// </summary>
    internal void SyncCornerRadii(DependencyObject? subtree) => SyncCornerRadii(subtree, LauncherCornerStyle.Rounded);

    /// <summary>
    /// 面板刚展开时它的视觉子树还没建起来（UserControl 的模板要等第一次布局），
    /// 所以先补一遍，再挂一次性 LayoutUpdated 等布局落地后延后一帧补第二遍（避免在 LayoutUpdated 内同步改 DP 触发 LayoutCycle）。
    /// </summary>
    internal void SyncCornerRadiiAfterLayout(FrameworkElement? pane)
    {
        if (pane is null)
            return;
        int swept = LauncherCornerStyle.Sweep(pane);
        _cornerRadiiSynced += swept;
        // 直角档才记：面板每次展开都补一遍，圆角档补不补看不出来，别刷日志。
        if (!LauncherCornerStyle.Rounded)
            LauncherLog.Write("appearance", $"{pane.GetType().Name} 直角补扫：{swept} 个元素");

        if (!_pendingCornerSync.Add(pane))
            return;

        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            pane.LayoutUpdated -= handler;
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _pendingCornerSync.Remove(pane);
                    if (_closed || !pane.IsLoaded)
                        return;
                    int afterLayout = LauncherCornerStyle.Sweep(pane);
                    _cornerRadiiSynced += afterLayout;
                    if (afterLayout > 0 && !LauncherCornerStyle.Rounded)
                        LauncherLog.Write("appearance", $"{pane.GetType().Name} 直角补扫（布局后）：{afterLayout} 个元素");
                }))
            {
                _pendingCornerSync.Remove(pane);
            }
        };
        pane.LayoutUpdated += handler;
    }

    /// <summary>下拉展开：原生弹出层是新建的可视树，补一次。</summary>
    private void SyncCornerRadiiForDropDown() => SyncOpenPopupCornerRadii(LauncherCornerStyle.Rounded);
}
