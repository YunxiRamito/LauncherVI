namespace LauncherVI;

using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

public sealed partial class MainWindow
{
    private readonly LauncherInfoWindowClient _infoWindowClient = new();
    private bool _errorDialogOpen;

    private void ShowLauncherNotice(string title, string detail)
    {
        string theme = _appearance.Theme.ToString();
        string material = _appearance.Material.ToString();
        string windowStyle = _appearance.WindowStyle.ToString();
        Color accent = _palette.AccentStrong;
        string accentHex = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
        _infoWindowClient.Show(title, detail, theme, material, windowStyle, accentHex);
    }

    /// <summary>
    /// 部署 / 启动失败的应用内弹窗：提供「复制」、「可选诊断报告」和「关闭」按钮，
    /// 关掉之后按钮回到默认状态（调用方负责收尾）。
    /// </summary>
    private async Task ShowErrorDialogAsync(string title, string detail, string? diagnosticReport = null)
    {
        if (_closed || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(xamlRoot, theme, title,
            LauncherDialog.Scroll(LauncherDialog.Text(detail, theme, monospace: true)),
            primaryButtonText: _text.Get("errorDialogCopy"),
            secondaryButtonText: string.IsNullOrWhiteSpace(diagnosticReport) ? null : _text.Get("errorDialogCopyDiagnostics"),
            closeButtonText: _text.Get("errorDialogClose"),
            defaultButton: ContentDialogButton.Close);
        // Esc / 「关闭」= 取消这次提示，发返回音效；「复制」是操作，不接。
        AttachDialogBackSound(dialog);

        _errorDialogOpen = true;
        try
        {
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                CopyToClipboard($"{title}\n{detail}");
            else if (result == ContentDialogResult.Secondary && !string.IsNullOrWhiteSpace(diagnosticReport))
                CopyToClipboard(diagnosticReport!);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            // 已经有一个对话框在开（或剪贴板被占用）时不要让失败收尾再失败一次。
            LauncherLog.Write("ui", $"错误弹窗失败：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
            LaunchButton.Focus(FocusState.Keyboard);
        }
    }

    /// <summary>
    /// 游戏崩溃弹窗：一句抱歉 + 可能原因 + 一句求助方式，按钮「确定 / 查看日志 / 复制错误报告」。
    /// 刻意不把整份诊断塞进窗口：用户截图发出去的时候只会截到这三行，
    /// 真正的证据走「复制错误报告」，这样别人拿到的才是完整信息。
    /// </summary>
    private async Task ShowGameCrashDialogAsync(string reason, int exitCode, string diagnosticReport)
    {
        if (_closed || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body =
            _text.Get("gameCrashBody") + "\n" +
            string.Format(_text.Get("gameCrashReasonFormat"), reason, $"0x{exitCode:X8}") + "\n" +
            _text.Get("gameCrashHelp");

        var dialog = LauncherDialog.Create(xamlRoot, theme, _text.Get("gameCrashTitle"),
            LauncherDialog.Text(body, theme),
            primaryButtonText: _text.Get("gameCrashViewLog"),
            secondaryButtonText: _text.Get("gameCrashCopyReport"),
            closeButtonText: _text.Get("gameCrashOk"),
            defaultButton: ContentDialogButton.Close);
        AttachDialogBackSound(dialog);

        _errorDialogOpen = true;
        try
        {
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                LauncherPaths.RevealInExplorer(LauncherPaths.LogDir);
            else if (result == ContentDialogResult.Secondary)
                CopyToClipboard(diagnosticReport);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException
                                          or System.ComponentModel.Win32Exception)
        {
            LauncherLog.Write("ui", $"崩溃弹窗失败：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
            LaunchButton.Focus(FocusState.Keyboard);
        }
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ui", $"复制失败信息失败：{error.Message}");
        }
    }
}
