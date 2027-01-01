using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void MoreButton_Click(object sender, RoutedEventArgs args) => OpenTaskCenter();

    private bool _toolPalettePending;
    private void FlushToolPalette()
    {
        if (!_toolPalettePending) return;
        _toolPalettePending = false;
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
    }

    private void ApplyAiQuickButtonVisibility(bool visible)
    {
        AiTitleButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateAiEntrySweep();
        _spatialCentersValid = false;
    }

    private void AiTitleButton_Click(object sender, RoutedEventArgs args)
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || _launchLoadingScreenOpen)
            return;
        if (ParamsFlyout.IsOpen)
            ParamsFlyout.Dismiss();
        FlushToolPalette();
        AiChatDrawer.Toggle(AiTitleButton, _reduceMotion);
    }

    private void ParamsButton_Click(object sender, RoutedEventArgs args) => OpenQuickParams();

    private void OpenQuickParams(string? pageId = null)
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || ParamsFlyout.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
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
    /// </summary>
    private void OpenConsolePane()
    {
        if (SkinEditorOpen || RequiredUpdateBlocking || ConsolePane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        FlushToolPalette();
        ConsolePane.Open(MoreButton, _reduceMotion);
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
