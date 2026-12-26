using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// The repository selector button on the launcher shell. It renders the selected
/// project's icon, name and status, and opens <see cref="LauncherRepositoryPickerPanel"/>
/// instead of a stock ComboBox drop-down.
/// </summary>
public sealed partial class LauncherRepositoryPicker : UserControl
{
    private LauncherRepositoryPickerPanel? _panel;
    private string _iconPath = string.Empty;

    internal event EventHandler? OpenRequested;

    public LauncherRepositoryPicker()
    {
        InitializeComponent();
    }

    internal string? SelectedRepository { get; private set; }

    internal Button FocusTargetButton => PickerButton;

    internal void SetCompactLayout(bool compact)
    {
        // Fit both lines inside the 32-DIP home button, including its 1-DIP border.
        double icon = compact ? 20 : 24;
        if (IconHost.Width == icon) return;
        IconHost.Width = IconHost.Height = icon;
        PickerContents.ColumnDefinitions[0].Width = new GridLength(icon);
        PickerContents.ColumnSpacing = compact ? 7 : 10;
        IconFallback.FontSize = compact ? 16 : 18;
        TitleText.FontSize = compact ? 13 : 14;
        TitleText.LineHeight = compact ? 16 : 18;
        DetailText.FontSize = compact ? 11 : 12;
        DetailText.LineHeight = compact ? 14 : 16;
        double inset = compact ? 8 : 12;
        LauncherFocusFrost.SetContentPadding(PickerButton, new Thickness(inset, 0, inset, 0));
    }

    internal bool IsOpen => _panel is { Visibility: Visibility.Visible };

    /// <summary>外壳写入的系统“减少动画”设置，按钮按压反馈据此关闭。</summary>
    internal bool ReduceMotion { get; set; }

    /// <summary>Raised when the panel closes after the user picked a different project.</summary>
    internal event EventHandler? SelectionChanged;

    internal void AttachPanel(LauncherRepositoryPickerPanel panel)
    {
        _panel = panel;
        panel.OwnerFocusTarget = PickerButton;
        panel.Dismissed += (_, _) => RestoreButtonFocus();
        panel.RepositoryChosen += (_, _) => NotifySelectionChanged();
        panel.RepositoryIconReady += UpdateSelectionIcon;
    }

    /// <summary>
    /// 面板关闭时，里面被销毁的列表项会把焦点丢给窗口根节点（UIA 上是一个匿名 Pane），
    /// 那时回车、空格都没人接，面板就再也打不开了。排到布局之后再收回按钮上。
    /// </summary>
    private void RestoreButtonFocus()
    {
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                // 关面板之后又被设置面板之类抢走了焦点，就别再抢回来。
                if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control focused
                    && !ReferenceEquals(focused, PickerButton))
                    return;
                PickerButton.Focus(FocusState.Programmatic);
            }))
        {
            PickerButton.Focus(FocusState.Programmatic);
        }
    }

    internal static Microsoft.UI.Xaml.Media.ImageSource? LoadIcon(string path) =>
        LauncherRepositoryPickerPanel.LoadIcon(path);

    internal void ApplyLocalization(LauncherText text)
    {
        if (SelectedRepository is null)
            SetSelectionDescription(text.Get("repository"), string.Empty);
        UpdateBadgeText.Text = text.Get("repositoryUpdateBadge");
        AutomationProperties.SetItemStatus(PickerButton, _updateAvailable ? UpdateBadgeText.Text : string.Empty);
    }

    /// <summary>
    /// 主页面仓库名右边的「有新版本」角标。只在有更新的构建时露出，
    /// 判定由调用方（主窗口的端口更新检查）给，这里不自己算。
    /// </summary>
    internal void SetUpdateAvailable(bool available)
    {
        if (_updateAvailable == available)
            return;
        _updateAvailable = available;
        UpdateBadge.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(PickerButton, available ? UpdateBadgeText.Text : string.Empty);
        // 角标是 XAML 字面量圆角，建好后登记一次，Win10 档才会跟着变直角。
        LauncherCornerStyle.Sweep(UpdateBadge);
    }

    private bool _updateAvailable;
    private Brush? _commandFill;
    private Brush? _commandEdge;

    internal void SetCommandSurface(Brush? fill, Brush? edge)
    {
        _commandFill = fill;
        _commandEdge = edge;
        PickerButton.Background = fill ?? (Brush)Resources["PickerSurfaceBrush"];
        // The poster already provides a translucent fill. Reserve its edge for hover.
        // The standard shell keeps its own stroke, including the high-contrast outline.
        PickerButton.BorderBrush = (Brush)Resources[edge is null ? "PickerLineBrush" : "PickerPosterEdgeBrush"];
        if (edge is SolidColorBrush posterEdge && Resources["PickerHoverBorderBrush"] is SolidColorBrush hoverEdge)
            hoverEdge.Color = posterEdge.Color;
    }

    internal void ApplyPalette(Microsoft.UI.Xaml.Media.Brush surface, Microsoft.UI.Xaml.Media.Brush line,
        Microsoft.UI.Xaml.Media.Brush text, Microsoft.UI.Xaml.Media.Brush muted,
        Microsoft.UI.Xaml.Media.Brush accent, Microsoft.UI.Xaml.Media.Brush accentSoft)
    {
        Resources["PickerTextBrush"] = text;
        Resources["PickerMutedBrush"] = muted;
        Resources["PickerAccentBrush"] = accent;

        // Keep the existing brushes alive for the template. The shell passes its text
        // brush as the accent in high contrast, where the full system surface is needed.
        bool highContrast = ReferenceEquals(text, accent);
        if (surface is SolidColorBrush surfaceSolid && accent is SolidColorBrush accentSolid && line is SolidColorBrush lineSolid)
        {
            bool isDark = LauncherControlFill.IsDark(surface);
            if (Resources["PickerSurfaceBrush"] is SolidColorBrush fill)
                fill.Color = highContrast ? surfaceSolid.Color : LauncherControlFill.Rest(isDark);
            if (Resources["PickerLineBrush"] is SolidColorBrush stroke)
                stroke.Color = highContrast ? lineSolid.Color : LauncherControlFill.Stroke(isDark);
            if (Resources["PickerHoverBrush"] is SolidColorBrush hoverBrush)
                hoverBrush.Color = highContrast ? LauncherPalette.Mix(surfaceSolid.Color, accentSolid.Color, isDark ? 0.10 : 0.05)
                    : LauncherControlFill.Hover(isDark);
            if (Resources["PickerPressedBrush"] is SolidColorBrush pressedBrush)
                pressedBrush.Color = highContrast ? LauncherPalette.Mix(surfaceSolid.Color, accentSolid.Color, isDark ? 0.18 : 0.10)
                    : LauncherControlFill.Pressed(isDark);
            if (Resources["PickerHoverBorderBrush"] is SolidColorBrush borderHoverBrush)
                borderHoverBrush.Color = highContrast ? LauncherPalette.Mix(lineSolid.Color, accentSolid.Color, isDark ? 0.35 : 0.28)
                    : LauncherControlFill.Stroke(isDark);
        }

        // XAML 里的 {StaticResource} 只在加载时解析一次，换掉资源字典不会重画已经赋值的属性；
        // 这里把画刷直接写到元素上，暗色主题才不会继续显示加载时的默认白底。
        SetCommandSurface(_commandFill, _commandEdge);
        PickerButton.FocusVisualPrimaryBrush = accent;
        PickerButton.FocusVisualSecondaryBrush = accentSoft;
        TitleText.Foreground = text;
        DetailText.Foreground = muted;
        Chevron.Foreground = muted;
        IconFallback.Foreground = accent;
        UpdateBadge.BorderBrush = UpdateBadgeText.Foreground = highContrast
            ? text : (Brush)Resources["PickerUpdateBrush"];
    }

    private void SetSelectionDescription(string title, string detail)
    {
        string label = detail.Length == 0 ? title : $"{title}  {detail}";
        string fullName = SelectedRepository is { } repo && repo != Engine.LauncherLocalRepository.Id
            ? repo : title;
        AutomationProperties.SetName(PickerButton, label);
        AutomationProperties.SetHelpText(PickerButton, fullName == title ? string.Empty : fullName);
        // The rest of the button already opens the frame-rate preview on hover.
        ToolTipService.SetToolTip(IconHost, detail.Length == 0 ? fullName : $"{fullName}\n{detail}");
    }

    /// <summary>Render the chosen project, or the placeholder when nothing is selected.</summary>
    internal void ShowSelection(string? repo, string title, string detail, string iconPath, string placeholder)
    {
        SelectedRepository = repo is { Length: > 0 } ? repo : null;
        if (SelectedRepository is null)
        {
            TitleText.Text = placeholder;
            DetailText.Text = string.Empty;
            SetSelectionDescription(placeholder, string.Empty);
            DetailText.Visibility = Visibility.Collapsed;
            UpdateSelectionIcon(null, string.Empty);
            return;
        }

        TitleText.Text = title.Length > 0 ? title : repo!;
        DetailText.Text = detail;
        SetSelectionDescription(TitleText.Text, detail);
        DetailText.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateSelectionIcon(repo, iconPath);
    }

    internal void UpdateSelectionIcon(string? repo, string iconPath)
    {
        // Both warm-up and the catalog can finish after the user has changed projects.
        if (!string.Equals(repo, SelectedRepository, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(iconPath, _iconPath, StringComparison.OrdinalIgnoreCase)) return;
        var image = LoadIcon(iconPath);
        _iconPath = image is null ? string.Empty : iconPath;
        if (image is Microsoft.UI.Xaml.Media.Imaging.BitmapImage bitmap)
        {
            bitmap.ImageFailed += (sender, _) =>
            {
                if (!ReferenceEquals(IconImage.Source, sender)) return;
                _iconPath = string.Empty;
                IconImage.Source = null;
                IconImage.Visibility = Visibility.Collapsed;
                IconFallback.Visibility = Visibility.Visible;
            };
        }
        IconImage.Source = image;
        IconImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        IconFallback.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PickerButton_Click(object sender, RoutedEventArgs args) => TogglePanel();

    /// <summary>
    /// 回车/空格打开面板。外壳用的是自定义 ControlTemplate，模板里没有默认的
    /// 键→Click 转换，所以键盘用户按回车以前完全没反应；这里显式接一次，
    /// 并把按键标 Handled，避免同一个键再被下层消费。
    /// </summary>
    private void PickerButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space))
            return;
        args.Handled = true;
        TogglePanel();
    }

    private void TogglePanel()
    {
        AnimatePress();
        if (_panel is { Visibility: Visibility.Visible })
        {
            _panel.Dismiss();
            return;
        }
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 打开/关闭面板时给按钮一个很轻的缩放回弹（1.0 → 0.97 → 1.0）。
    /// 面板本身有 220ms 的滑入动画，按钮这点反馈让点击“有回应”，又不会抢戏。
    /// </summary>
    private void AnimatePress()
    {
        if (ReduceMotion || PickerButton.RenderTransform is not ScaleTransform scale)
            return;

        var storyboard = new Storyboard();
        var down = new DoubleAnimationUsingKeyFrames { };
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1,
        });
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60)), Value = 0.97,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), Value = 1,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(down, scale);
        Storyboard.SetTargetProperty(down, "ScaleX");
        storyboard.Children.Add(down);

        var downY = new DoubleAnimationUsingKeyFrames { };
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1,
        });
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60)), Value = 0.97,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), Value = 1,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(downY, scale);
        Storyboard.SetTargetProperty(downY, "ScaleY");
        storyboard.Children.Add(downY);

        storyboard.Begin();
    }

    /// <summary>Called after the panel commits a new project so the shell can react.</summary>
    internal void NotifySelectionChanged()
    {
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Control[] FocusStops() => [PickerButton];
}
