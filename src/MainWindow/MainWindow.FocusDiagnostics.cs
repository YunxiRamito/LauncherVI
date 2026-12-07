using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

/// <summary>
/// Temporary, deliberately narrow diagnostics for the repository button keyboard path.
/// <para>
/// The home shell's repository selector is a custom templated button; the previous round
/// declared "Enter is fixed" from an automation run and the user rejected that, so this
/// file exists to record what the real key path actually sees: which key arrives at the
/// window root, where focus really is, whether the row consumed the key, and what the
/// repository sheet's open state did afterwards.
/// </para>
/// <para>
/// Only the repository button entry points are hooked. Everything writes to the launcher
/// log under the "repo-key" area so a real foreground run can be read back verbatim.
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private const string RepositoryKeyLogArea = "repo-key";

    /// <summary>Hooks the key/focus taps once. Called from the focus registration path only.</summary>
    private void HookRepositoryKeyboardDiagnostics()
    {
        // 默认不挂：这是排查用的逐键日志，常开会把 launcher.log 刷满。
        // 需要复查仓库按钮的按键/焦点路径时，设环境变量 LAUNCHER_VI_REPO_KEY_DIAG=1 再启动。
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_REPO_KEY_DIAG") != "1")
            return;
        if (_repositoryDiagnosticsHooked)
            return;
        _repositoryDiagnosticsHooked = true;

        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(RepositoryDiag_RootPreviewKeyDown), true);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RepositoryDiag_RootKeyDown), true);
        Root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(RepositoryDiag_RootKeyUp), true);

        Button? target = RepositoryPicker.FocusTargetButton;
        if (target is not null)
        {
            target.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RepositoryDiag_TargetKeyDown), true);
            target.Click += (_, _) => RepositoryDiag("target-click", "仓库按钮 Click 触发");
            target.GotFocus += (_, _) => RepositoryDiag("target-focus", "仓库按钮拿到焦点");
            target.LostFocus += (_, _) => RepositoryDiag("target-focus", "仓库按钮失去焦点");
        }

        RepositoryPickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
            (_, _) => RepositoryDiag("panel-visibility", $"仓库面板 Visibility={RepositoryPickerPanel.Visibility}"));

        // 返回主界面那一瞬间的窗口激活状态：闪烁排查里它是必须和面板退场对齐的时间线。
        Activated += (_, e) => LauncherLog.Write("backdrop", $"window activated={e.WindowActivationState}");
    }

    private bool _repositoryDiagnosticsHooked;

    private void RepositoryDiag_RootPreviewKeyDown(object sender, KeyRoutedEventArgs args) =>
        RepositoryDiag("preview-keydown", DescribeRepositoryKeyEvent(args, "PreviewKeyDown(根，隧道)") );

    private void RepositoryDiag_RootKeyDown(object sender, KeyRoutedEventArgs args) =>
        RepositoryDiag("root-keydown", DescribeRepositoryKeyEvent(args, "KeyDown(根，冒泡末端)"));

    private void RepositoryDiag_RootKeyUp(object sender, KeyRoutedEventArgs args) =>
        RepositoryDiag("root-keyup", DescribeRepositoryKeyEvent(args, "KeyUp(根)"));

    private void RepositoryDiag_TargetKeyDown(object sender, KeyRoutedEventArgs args) =>
        RepositoryDiag("target-keydown", DescribeRepositoryKeyEvent(args, "KeyDown(仓库按钮)"));

    private string DescribeRepositoryKeyEvent(KeyRoutedEventArgs args, string stage) =>
        $"{stage} key={args.Key} handled={args.Handled} focus={DescribeFocusedElement()} " +
        $"repoIsOpen={RepositoryPicker.IsOpen} panelVisibility={RepositoryPickerPanel.Visibility} " +
        $"buttonFocusState={RepositoryPicker.FocusTargetButton?.FocusState.ToString() ?? "null"}";

    /// <summary>Focused element as AutomationId + type, so a log can be matched to a control.</summary>
    private string DescribeFocusedElement()
    {
        if (Root.XamlRoot is not { } root)
            return "no-xamlroot";
        object? focused = FocusManager.GetFocusedElement(root);
        if (focused is null)
            return "null";

        if (focused is not FrameworkElement element)
            return focused.GetType().Name;

        string id = AutomationProperties.GetAutomationId(element);
        string name = AutomationProperties.GetName(element);
        string enabled = element is Control { IsEnabled: false } ? "false" : "true";
        return $"{element.GetType().Name}[id={Fallback(id)}, name={Fallback(name)}, enabled={enabled}]";
    }

    private static string Fallback(string value) => string.IsNullOrWhiteSpace(value) ? "-" : value;

    private static void RepositoryDiag(string channel, string message) =>
        LauncherLog.Write(RepositoryKeyLogArea, $"[{channel}] {message}");
}

/// <summary>
/// Shared helpers for the backdrop-flicker evidence lines written by the three overlay
/// panes. Kept next to the keyboard diagnostics because both exist for the same reason:
/// the last round claimed these behaviours were fixed and the user's real run said no.
/// </summary>
internal static class LauncherPaneDiagnostics
{
    /// <summary>Brush kind at a glance — Acrylic here means this layer must not get an alpha animation.</summary>
    internal static string DescribeBrush(Brush? brush) => brush switch
    {
        null => "none",
        AcrylicBrush => "Acrylic",
        SolidColorBrush solid => $"Solid#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}",
        _ => brush.GetType().Name
    };
}
