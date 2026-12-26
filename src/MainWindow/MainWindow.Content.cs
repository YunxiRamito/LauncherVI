using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void InitializeLabels()
    {
        ApplyOnlineStatusUi();
        LocalizeShell();
        if (DatabaseHost.Visibility == Visibility.Visible) ConfigureDatabase();
        LaunchLabel.Text = _text.Get("launch");
        RepositoryPicker.ApplyLocalization(_text);
        RepositoryPickerPanel.ApplyLocalization(_text);
        ConsolePane.ApplyLocalization(_text);
        ParamsFlyout.ApplyLocalization(_text);
        AiChatDrawer.ApplyLocalization(_text);
        ApplyDashboardShortcutLocalization();
        _homeMenuWidth = _compactMenuWidth = 0;
        _homeMenuSymbols.Clear();
        _homeMenuLabels.Clear();
        foreach (var item in HomeMenu.Children.OfType<Button>())
        {
            string key = (string)item.Tag;
            string label = _text.Get(key);
            var symbol = new FontIcon
            {
                Glyph = key switch
                {
                    "repositorySection" => "\uE7B8",
                    _ => SettingsRailPages.First(page => page.Id == key).Glyph
                },
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center
            };
            _homeMenuSymbols.Add(symbol);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(symbol);
            var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            _homeMenuLabels.Add(title);
            row.Children.Add(title);
            item.Content = row;
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, label);
        }
        string aiLabel = _text.Get("aiAssistantButton");
        if (string.IsNullOrEmpty(aiLabel) || aiLabel == "aiAssistantButton")
            aiLabel = "AI 助手";
        AutomationProperties.SetName(AiAssistantButton, aiLabel);
        AutomationProperties.SetName(AiTitleButton, aiLabel);
        UpdateAiEntrySweep();
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        UpdateGameStopLabel();
        string paramsLabel = _text.Get("homePortParams");
        AutomationProperties.SetName(ParamsButton, paramsLabel);
        ToolTipService.SetToolTip(ParamsButton, paramsLabel);
        // The process integrity level is stable for this session. Unknown is not a warning.
        if (Engine.LauncherIntegrity.IsLow)
        {
            InstallWarningText.Text = _text.Get("launchStatusLowIntegrity");
            string label = $"{InstallWarningText.Text} · {_text.Get("homeMoveGuide")}";
            AutomationProperties.SetName(InstallWarningButton, label);
            ToolTipService.SetToolTip(InstallWarningButton, label);
            InstallWarningButton.Visibility = Visibility.Visible;
        }
        string consoleLabel = _text.Get("consoleHeading");
        AutomationProperties.SetName(ConsoleButton, consoleLabel);
        ToolTipService.SetToolTip(ConsoleButton, consoleLabel);
    }

    private void ApplyConfiguration(LauncherConfiguration config, bool deferPanelLoad = false)
    {
        _configuration = config;
        RefreshRepositoryList(deferPanelLoad);
        ApplyStageAppearance();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    private async Task RefreshConfigurationAsync(CancellationToken cancellation)
    {
        try
        {
            var config = await LauncherConfiguration.FetchAsync(cancellation);
            if (config is null || _closed)
                return;

            // Avoid rebuilding the list while the user is picking an item.
            if (RepositoryPicker.IsOpen)
            {
                void OnClosed(object? sender, EventArgs args)
                {
                    RepositoryPicker.SelectionChanged -= OnClosed;
                    if (!_closed)
                        ApplyConfiguration(config);
                }
                RepositoryPicker.SelectionChanged += OnClosed;
            }
            else
                ApplyConfiguration(config);

            if (Uri.TryCreate(config.Background.ImageUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                attempt.CancelAfter(TimeSpan.FromSeconds(8));
                var data = await LauncherData.GetAsync(uri, 8 * 1024 * 1024, attempt.Token);
                if (_closed)
                    return;
                var image = await DecodeImageAsync(data, 1440);
                if (!_closed && image is not null)
                {
                    BackdropImage.Source = image;
                    ApplyStageAppearance();
                    if (!_reduceMotion && BackdropLayer.Visibility == Visibility.Visible)
                        AnimateEntrance(BackdropLayer, TimeSpan.Zero);
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // The built-in configuration keeps the window useful while the console is offline.
        }
    }

    // Plugin snapshots still provide the localized time-of-day greeting on demand.
    private string PluginGreeting() => _text.Get(DateTime.Now.Hour switch
        {
            < 5 => "greetingLateNight",
            < 11 => "greetingMorning",
            < 14 => "greetingNoon",
            < 18 => "greetingAfternoon",
            < 23 => "greetingEvening",
            _ => "greetingLateNight",
        });

    /// <summary>
    /// 主界面副标题重算：没有瞬时提示时显示「构建版本 · 游戏路径 · 预热状态」三段
    /// （构建见 <see cref="ComposeLaunchStatus"/>）。切换仓库 / 参数变化都会走到这里，
    /// 于是瞬时提示（"游戏运行中" 之类）在这时让位给状态行，与以前"清掉提示"的语义一致。
    /// </summary>
    private void UpdateLaunchHint()
    {
        if (LaunchHint is null || _launchLoadingScreenOpen || _inlineLaunchLoading)
            return;
        // 预检拦下来的提示要留到用户处理为止（_launchHintSticky），别被一次状态重算冲掉。
        if (!_launchHintSticky)
            _launchHintOverride = null;
        RenderLaunchHint(_launchHintOverride ?? ComposeLaunchStatus());
    }

    private void SetLaunchHint(string? hint)
    {
        _launchHintSticky = false;
        _launchHintOverride = string.IsNullOrWhiteSpace(hint) ? null : hint;
        RenderLaunchHint(_launchHintOverride ?? ComposeLaunchStatus());
    }

    /// <summary>像「先指定游戏目录」这种要等用户处理的提示：状态重算不会把它冲掉。</summary>
    private void SetLaunchHintSticky(string hint)
    {
        _launchHintSticky = true;
        _launchHintOverride = hint;
        RenderLaunchHint(hint);
    }

    private static async Task<ImageSource?> DecodeImageAsync(byte[] data, int width)
    {
        try
        {
            using var memory = new MemoryStream(data, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = width };
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or IOException)
        {
            return null;
        }
    }
}
