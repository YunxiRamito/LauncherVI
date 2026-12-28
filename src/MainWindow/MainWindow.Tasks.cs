using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ConsoleButton_Click(object sender, RoutedEventArgs args) => OpenConsolePane();

    private bool _toolPalettePending;
    private void FlushToolPalette()
    {
        if (!_toolPalettePending) return;
        _toolPalettePending = false;
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
    }

    private bool _showAiQuickButton;
    private Button AiEntry => _appearance.EnableSettingsRail ? AiAssistantButton : AiTitleButton;

    private void ApplyAiQuickButtonVisibility(bool visible)
    {
        _showAiQuickButton = visible;
        UpdateAiEntryLayout();
    }

    private void UpdateAiEntryLayout()
    {
        bool rail = _appearance.EnableSettingsRail;
        bool dock = rail && _showAiQuickButton;
        AiAssistantButton.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
        AiTitleButton.Visibility = !rail && _showAiQuickButton ? Visibility.Visible : Visibility.Collapsed;
        UpdateAiEntrySweep();
        ControlPanel.ColumnDefinitions[0].Width = new GridLength(dock ? 42 : 0);
        Grid.SetColumn(LaunchActionHost, dock ? 1 : 0);
        Grid.SetColumnSpan(LaunchActionHost, dock ? 1 : 2);
        if (ScaledContent.Width > 0)
            UpdateLayoutWidth(ScaledContent.Width);
        _spatialCentersValid = false;
    }

    private void AiAssistantButton_Click(object sender, RoutedEventArgs args)
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || _launchLoadingScreenOpen)
            return;
        if (ParamsFlyout.IsOpen)
            ParamsFlyout.Dismiss();
        FlushToolPalette();
        AiChatDrawer.Toggle(AiEntry, _reduceMotion);
    }

    private void ParamsButton_Click(object sender, RoutedEventArgs args) => OpenQuickParams();

    private void OpenQuickParams(string? pageId = null)
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || ParamsFlyout.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        FlushToolPalette();
        ParamsFlyout.Open(ParamsButton, _reduceMotion, pageId);
        // 画面参数浮层自己有一批写死的圆角，Win10 档展开时补一遍直角。
        SyncCornerRadiiAfterLayout(ParamsFlyout);
    }

    private void ParamsButton_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.GamepadA or Windows.System.VirtualKey.Space)
        {
            args.Handled = true;
            ParamsButton_Click(sender, new RoutedEventArgs());
        }
    }

    /// <summary>
    /// 打开运行日志的二级界面。日志不再是独立窗口：它和设置面板一样叠在主窗口里，
    /// 打开期间主界面降级为不可交互，关闭后焦点回到触发它的按钮。
    /// 运行中任务列表也并入这个页面（原先在「更多」浮层里），因为两件事看的都是同一批任务。
    /// </summary>
    private void OpenConsolePane()
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || ConsolePane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        FlushToolPalette();
        ConsolePane.Open(ConsoleButton, _reduceMotion);
        SyncCornerRadiiAfterLayout(ConsolePane);
    }

    /// <summary>Human-readable one-line description of a job.</summary>
    private static string DescribeJob(LauncherJobSnapshot job) => job.State switch
    {
        LauncherJobState.Running => string.Format(CultureInfo.CurrentCulture, "{0:0}%", job.Progress.Percent),
        LauncherJobState.Cancelled => "cancelled",
        LauncherJobState.Failed => "failed",
        _ => "done",
    };
}
