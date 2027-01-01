namespace LauncherVI;

using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

public sealed partial class MainWindow
{
    private readonly LauncherInfoWindowClient _infoWindowClient;
    private bool _errorDialogOpen;
    private bool _suppressCrashDecoyForSession;

    private void ShowLauncherNotice(string id, string title, string detail) =>
        _infoWindowClient.Enqueue(id, title, detail);

    private bool CanPresentError(Func<bool>? canShow) =>
        !_closed && !_exitRequested && !_modules.Core.Token.IsCancellationRequested && canShow?.Invoke() != false;

    private NoticeAppearance NoticeStyle()
    {
        Color accent = _palette.AccentStrong;
        return new((_palette.IsDark ? AppearanceTheme.Dark : AppearanceTheme.Light).ToString(),
            EffectiveShellMaterial.ToString(), EffectiveWindowStyle.ToString(),
            $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}", _reduceMotion);
    }

    /// <summary>
    /// 部署 / 启动失败的应用内弹窗：提供「复制」、「可选诊断报告」和「关闭」按钮，
    /// 关掉之后按钮回到默认状态（调用方负责收尾）。
    /// </summary>
    private async Task ShowErrorDialogAsync(string title, string detail, string? diagnosticReport = null,
        (string Repo, string Version)? publicDownload404 = null, Func<bool>? canShow = null)
    {
        bool Current() => CanPresentError(canShow);
        if (!Current() || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        AiErrorContext? askAiContext = null;
        var errorContentStack = new StackPanel { Spacing = 12 };
        errorContentStack.Children.Add(LauncherDialog.Scroll(LauncherDialog.Text(detail, theme, monospace: true)));
        var askAiButton = AskAiButton.ForDialog(_text, theme, _reduceMotion);
        errorContentStack.Children.Add(askAiButton);

        var dialog = LauncherDialog.Create(xamlRoot, theme, title,
            errorContentStack,
            primaryButtonText: _text.Get("errorDialogCopy"),
            secondaryButtonText: string.IsNullOrWhiteSpace(diagnosticReport) ? null : _text.Get("errorDialogCopyDiagnostics"),
            closeButtonText: _text.Get("errorDialogClose"),
            defaultButton: ContentDialogButton.Close);
        askAiButton.Click += (_, _) =>
        {
            askAiContext = new AiErrorContext(
                Title: title,
                Summary: detail,
                Stage: "launcher_error",
                RepoId: publicDownload404?.Repo ?? SelectedRepository,
                LogExcerpt: diagnosticReport)
            {
                PublicDownload404 = publicDownload404,
            };
            dialog.Hide();
        };
        // Esc / 「关闭」= 取消这次提示，发返回音效；「复制」是操作，不接。
        AttachDialogBackSound(dialog);

        _errorDialogOpen = true;
        try
        {
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "ui", Current);
            if (Current() && askAiContext is null)
            {
                if (result == ContentDialogResult.Primary)
                    CopyToClipboard($"{title}\n{detail}");
                else if (result == ContentDialogResult.Secondary && !string.IsNullOrWhiteSpace(diagnosticReport))
                    CopyToClipboard(diagnosticReport!);
            }
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            // 已经有一个对话框在开（或剪贴板被占用）时不要让失败收尾再失败一次。
            LauncherLog.Write("ui", $"错误弹窗失败：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
            if (Current())
            {
                if (askAiContext is not null)
                    _ = _modules.AI.RunAsync("ai.error-context", () => AiChatDrawer.OpenWithErrorContextAsync(askAiContext, LaunchButton, _reduceMotion));
                else if (LaunchButton.XamlRoot is not null)
                    LaunchButton.Focus(FocusState.Keyboard);
            }
        }
    }

    /// <summary>
    /// 游戏崩溃弹窗：一句抱歉 + 可能原因 + 一句求助方式，按钮「确定 / 查看日志 / 复制错误报告」。
    /// 刻意不把整份诊断塞进窗口：用户截图发出去的时候只会截到这三行，
    /// 真正的证据走「复制错误报告」，这样别人拿到的才是完整信息。
    /// <para>
    /// 弹窗开着的时候还会套一层 <see cref="LauncherCrashDecoy"/>：主窗口在这期间不进截图，
    /// 截图里露出来的是压在它下面的诱饵窗口（「！？猪猪？！ / 你刚刚截图了对吧？」），
    /// 屏幕上看到的还是原来的弹窗。关窗（正常、异常、整个 App 退出）都会把
    /// <c>WDA_NONE</c> 还回去。
    /// </para>
    /// </summary>
    /// <param name="decoys">false 时只显示弹窗本身（给 UI 验证留一个对照组）。</param>
    private async Task ShowGameCrashDialogAsync(string reason, int exitCode, string diagnosticReport,
        bool decoys = true, NvidiaProfileCrashFix? nvidiaProfileFix = null,
        Rdna4UpscalerCrashFix? rdna4UpscalerFix = null,
        string? runRepo = null, string? runVersion = null, double? runtimeSeconds = null,
        DateTimeOffset? occurredAt = null, AiDialogEvidence? dialogEvidence = null, Func<bool>? canShow = null)
    {
        bool Current() => CanPresentError(canShow);
        if (!Current() || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body =
            _text.Get("gameCrashBody") + "\n" +
            string.Format(_text.Get("gameCrashReasonFormat"), reason, $"0x{exitCode:X8}") + "\n" +
            _text.Get("gameCrashHelp");

        UIElement dialogContent;
        if (nvidiaProfileFix is { } fix)
        {
            var stack = new StackPanel { Spacing = 12 };
            stack.Children.Add(LauncherDialog.Text(body, theme));

            var fixHint = new TextBlock
            {
                Text = _text.Get("nvidiaProfileCrashHint"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Text),
            };
            var fixStatus = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Accent),
                Visibility = Visibility.Collapsed,
            };
            var fixButton = new Button
            {
                Content = _text.Get("nvidiaProfileApplyAdmin"),
                MinHeight = 32,
                Padding = new Thickness(12, 5, 12, 6),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Background = new SolidColorBrush(theme.ControlAccent),
                Foreground = new SolidColorBrush(theme.OnAccent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            fixButton.Click += (_, _) => _ = _modules.GameLaunch.RunAsync("graphics.fix", async () =>
            {
                if (!Current()) return;
                fixButton.IsEnabled = false;
                var outcome = await LauncherNvidiaProfile
                    .ApplyAsync(fix.Repo, fix.Exe, fix.Workdir, fix.Protocol, fix.TargetMiB, _modules.GameLaunch.Token)
                    .ConfigureAwait(true);
                if (!Current() || !fixButton.IsLoaded) return;
                fixStatus.Visibility = Visibility.Visible;
                if (outcome.Applied)
                {
                    fixStatus.Text = _text.Get("nvidiaProfileAppliedNotice");
                }
                else
                {
                    fixButton.IsEnabled = true;
                    fixStatus.Text = outcome.Canceled
                        ? _text.Get("nvidiaProfileCanceledNotice")
                        : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                            _text.Get("nvidiaProfileFailedFormat"), outcome.Detail);
                }
            });
            var fixBox = new StackPanel { Spacing = 8 };
            fixBox.Children.Add(fixHint);
            fixBox.Children.Add(fixButton);
            fixBox.Children.Add(fixStatus);
            stack.Children.Add(new Border
            {
                Background = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, .16)),
                BorderBrush = new SolidColorBrush(theme.Accent),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Padding = new Thickness(12, 10, 12, 10),
                Child = fixBox,
            });
            dialogContent = stack;
        }
        else if (rdna4UpscalerFix is { } rdnaFix)
        {
            var stack = new StackPanel { Spacing = 12 };
            stack.Children.Add(LauncherDialog.Text(body, theme));

            var fixHint = new TextBlock
            {
                Text = _text.Get("rdna4UpscalerCrashHint"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Text),
            };
            var fixStatus = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Accent),
                Visibility = Visibility.Collapsed,
            };
            var fixButton = new Button
            {
                Content = _text.Get("rdna4UpscalerCrashApply"),
                MinHeight = 32,
                Padding = new Thickness(12, 5, 12, 6),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Background = new SolidColorBrush(theme.ControlAccent),
                Foreground = new SolidColorBrush(theme.OnAccent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            fixButton.Name = "ApplyUpscalerFix";
            var save = UpscalerPreference.Capture(_settingsSession, rdnaFix);
            fixButton.Click += (_, _) =>
            {
                if (!Current() || !fixButton.IsLoaded || !fixButton.IsEnabled) return;
                if (!save())
                {
                    fixStatus.Text = _text.Get("updatePreferenceSaveFailed");
                    fixStatus.Visibility = Visibility.Visible;
                }
                else
                {
                    LauncherLog.Write("launch", $"用户已在崩溃弹窗中为 {rdnaFix.Repo} 启用 AMD RDNA 4 禁用超分规避（LARP_UPSCALER=off）");
                    fixButton.IsEnabled = false;
                    fixStatus.Text = _text.Get("rdna4UpscalerCrashAppliedNotice");
                    fixStatus.Visibility = Visibility.Visible;
                }
            };
            var fixBox = new StackPanel { Spacing = 8 };
            fixBox.Children.Add(fixHint);
            fixBox.Children.Add(fixButton);
            fixBox.Children.Add(fixStatus);
            stack.Children.Add(new Border
            {
                Background = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, .16)),
                BorderBrush = new SolidColorBrush(theme.Accent),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Padding = new Thickness(12, 10, 12, 10),
                Child = fixBox,
            });
            dialogContent = stack;
        }
        else
        {
            dialogContent = LauncherDialog.Text(body, theme);
        }

        AiErrorContext? crashAskAiContext = null;
        bool openRepoSettingsAfterClose = false;
        bool decoyActive = decoys && !_suppressCrashDecoyForSession;
        var crashOuterStack = new StackPanel { Spacing = 12 };
        crashOuterStack.Children.Add(dialogContent);

        var dialog = LauncherDialog.Create(xamlRoot, theme, _text.Get("gameCrashTitle"),
            crashOuterStack,
            primaryButtonText: _text.Get("gameCrashViewLog"),
            secondaryButtonText: _text.Get("gameCrashCopyReport"),
            closeButtonText: _text.Get("gameCrashOk"),
            defaultButton: ContentDialogButton.Close);

        bool reviewRecovery = false;
        var lifetime = _modules.GameLaunch.Token;
        bool canCompare = await _recovery.CanCompareAsync(runRepo, lifetime);
        if (lifetime.IsCancellationRequested || !Current() || _errorDialogOpen || Root.XamlRoot != xamlRoot)
            return;
        if (canCompare)
        {
            var compare = new Button
            {
                Content = _text.Get("recoveryCompare"),
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0)
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(compare, "GameCrashRecovery");
            compare.Click += (_, _) =>
            {
                reviewRecovery = true;
                dialog.Hide();
            };
            crashOuterStack.Children.Add(compare);
        }

        if (exitCode == unchecked((int)0xC0000135))
        {
            var missingDllHint = new TextBlock
            {
                Text = TextOrFallback("gameCrashMissingDllHint", "检测到缺少运行库 DLL（0xC0000135），建议前往「仓库」页面重新部署或校验当前版本文件完整性。"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Text),
            };
            var repairButton = new Button
            {
                Content = TextOrFallback("gameCrashOpenRepository", "前往仓库修复"),
                MinHeight = 30,
                Padding = new Thickness(12, 4, 12, 5),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(repairButton, "GameCrashOpenRepositoryButton");
            repairButton.Click += (_, _) =>
            {
                openRepoSettingsAfterClose = true;
                dialog.Hide();
            };
            crashOuterStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, .16)),
                BorderBrush = new SolidColorBrush(theme.Accent),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                Padding = new Thickness(12, 10, 12, 10),
                Child = new StackPanel { Spacing = 8, Children = { missingDllHint, repairButton } },
            });
        }

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var crashAskAiButton = AskAiButton.ForDialog(_text, theme, _reduceMotion);
        actionRow.Children.Add(crashAskAiButton);

        var openLogDirButton = new Button
        {
            Content = TextOrFallback("gameCrashOpenLogDir", "打开日志目录"),
            MinHeight = 32,
            Padding = new Thickness(12, 5, 12, 5),
            CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
            BorderThickness = new Thickness(1),
            FontSize = 12,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(openLogDirButton, "GameCrashOpenLogDirButton");
        openLogDirButton.Click += (_, _) => LauncherPaths.RevealInExplorer(LauncherPaths.LogDir);
        actionRow.Children.Add(openLogDirButton);

        string dismissDecoyText = TextOrFallback("gameCrashDismissDecoy", "我已知晓，本次启动不再弹窗");
        Button? dismissDecoyButton = null;
        TextBlock? screenshotHintText = null;
        if (decoyActive)
        {
            dismissDecoyButton = new Button
            {
                Content = dismissDecoyText,
                MinHeight = 32,
                Padding = new Thickness(12, 5, 12, 5),
                CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
                BorderThickness = new Thickness(1),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dismissDecoyButton, "GameCrashDismissDecoyButton");

            screenshotHintText = new TextBlock
            {
                Text = TextOrFallback("gameCrashScreenshotHint", "求助请点「复制错误报告」而非截图（截图将仅显示提示页）"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(theme.Muted),
            };
        }

        crashOuterStack.Children.Add(actionRow);
        if (dismissDecoyButton is not null)
            crashOuterStack.Children.Add(dismissDecoyButton);
        if (screenshotHintText is not null)
            crashOuterStack.Children.Add(screenshotHintText);

        crashAskAiButton.Click += (_, _) =>
        {
            crashAskAiContext = new AiErrorContext(
                Title: _text.Get("gameCrashTitle"),
                Summary: reason,
                ExitCode: exitCode,
                Stage: "game_crash",
                RepoId: runRepo,
                LogExcerpt: diagnosticReport)
            {
                Version = runVersion,
                RuntimeSeconds = runtimeSeconds,
                OccurredAt = occurredAt,
                DialogEvidence = dialogEvidence,
            };
            dialog.Hide();
        };
        AttachDialogBackSound(dialog);

        LauncherCrashDecoy? decoy = null;
        void AlignDecoyButton()
        {
            if (_closed || decoy is null || dismissDecoyButton is null ||
                dismissDecoyButton.Visibility != Visibility.Visible ||
                dismissDecoyButton.ActualWidth <= 1 || dismissDecoyButton.ActualHeight <= 1)
                return;
            try
            {
                var bounds = dismissDecoyButton.TransformToVisual(Root).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, dismissDecoyButton.ActualWidth, dismissDecoyButton.ActualHeight));
                decoy.AlignDismissButton(bounds, Root.XamlRoot?.RasterizationScale ?? 1.0);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException
                or System.Runtime.InteropServices.COMException)
            {
            }
        }
        if (dismissDecoyButton is not null)
        {
            dismissDecoyButton.Click += (_, _) =>
            {
                _suppressCrashDecoyForSession = true;
                decoy?.Dispose();
                decoy = null;
                dismissDecoyButton.Visibility = Visibility.Collapsed;
                if (screenshotHintText is not null)
                    screenshotHintText.Visibility = Visibility.Collapsed;
            };
            dismissDecoyButton.LayoutUpdated += (_, _) => AlignDecoyButton();
            dialog.Opened += (_, _) =>
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, AlignDecoyButton);
        }

        _errorDialogOpen = true;
        try
        {
            // 诱饵是可选效果，初始化期间也要保证能释放弹窗占用标记。
            if (decoyActive)
            {
                decoy = await LauncherCrashDecoy.TryShowAsync(this, new LauncherCrashDecoyContent(
                    _text.Get("gameCrashDecoyTitle"),
                    _text.Get("gameCrashDecoyShout"),
                    _text.Get("gameCrashDecoyNotice"),
                    _text.Get("gameCrashDecoyAdvicePrefix"),
                    _text.Get("gameCrashDecoyAdviceStrong"),
                    _text.Get("gameCrashDecoyAdviceSuffix"),
                    _text.Get("gameCrashViewLog"),
                    _text.Get("gameCrashCopyReport"),
                    _text.Get("gameCrashOk"),
                    TextOrFallback("gameCrashDecoyRemoteNotice", "如因远程控制/录屏看到此页，点击下方「我已知晓，本次启动不再弹窗」即可恢复显示"),
                    dismissDecoyText), _palette, theme.Rounded).ConfigureAwait(true);
                if (!Current() || Root.XamlRoot is null)
                    return;
            }

            // A different launch can take ownership while a prior dialog holds the gate.
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "ui", Current);
            if (Current() && crashAskAiContext is null && !openRepoSettingsAfterClose && !reviewRecovery)
            {
                if (result == ContentDialogResult.Primary)
                    OpenConsolePane();
                else if (result == ContentDialogResult.Secondary)
                    CopyToClipboard(diagnosticReport);
            }
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            LauncherLog.Write("ui", $"崩溃弹窗失败：{error.Message}");
        }
        finally
        {
            // 无论怎么退出这段（正常关窗、ShowAsync 抛异常、窗口已经被关掉），
            // 都要把 WDA_NONE 恢复回去并收掉诱饵，否则启动器以后所有截图里都没有它。
            _errorDialogOpen = false;
            decoy?.Dispose();
            if (Current())
            {
                if (crashAskAiContext is not null)
                    _ = _modules.AI.RunAsync("ai.error-context", () => AiChatDrawer.OpenWithErrorContextAsync(crashAskAiContext, LaunchButton, _reduceMotion));
                else if (openRepoSettingsAfterClose)
                    OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory, LaunchButton, "repositorySection");
                else if (reviewRecovery)
                    _ = _modules.GameLaunch.RunAsync("ReviewRecovery", () => ReviewRecoveryAsync(runRepo));
                else if (LaunchButton.XamlRoot is not null)
                    LaunchButton.Focus(FocusState.Keyboard);
            }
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
