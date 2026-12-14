using System.Globalization;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private long? _promptTokens;
    private double? _outputSpeed;
    private string? _reasoningEffort;
    private TextBlock? _quotaDetails;

    private void InitializeComposerStatus()
    {
        _quotaDetails = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 240 };
        ComposerQuotaButton.Flyout = new Flyout { Content = _quotaDetails };
    }

    private void UpdateComposerStatus()
    {
        bool official = _settings.Mode == AiServiceMode.Official;
        var quota = official ? _lastQuota : null;
        string model = official
            ? quota?.ModelLabel is { Length: > 0 } label ? label : quota?.Model is { Length: > 0 } name ? name : T("aiPersonaDefault", "哦鲸鲸")
            : _settings.CustomModel;
        ComposerModelText.Text = string.IsNullOrWhiteSpace(model) ? T("aiModelLabel", "模型名称") : model;
        AutomationProperties.SetName(ComposerModelButton, T("aiModelLabel", "模型名称") + " · " + ComposerModelText.Text);
        ComposerModelButton.IsEnabled = !_isStreaming;
        ComposerReasoningButton.Visibility = quota?.SupportsReasoningEffort == true ? Visibility.Visible : Visibility.Collapsed;
        ComposerReasoningButton.IsEnabled = !_isStreaming;
        ComposerReasoningButton.Content = ReasoningLabel(_reasoningEffort);
        if (ComposerReasoningButton.Visibility == Visibility.Visible)
        {
            var flyout = new MenuFlyout();
            foreach (string? effort in new string?[] { null, "none", "low", "high", "max" })
            {
                var choice = new ToggleMenuFlyoutItem { Text = ReasoningLabel(effort), IsChecked = _reasoningEffort == effort };
                choice.Click += (_, _) => { _reasoningEffort = effort; UpdateComposerStatus(); };
                flyout.Items.Add(choice);
            }
            ComposerReasoningButton.Flyout = flyout;
        }
        string unknown = T("aiMetricUnavailable", "—");
        string context = _promptTokens?.ToString("N0", CultureInfo.CurrentCulture) ?? unknown;
        if (_promptTokens is long used && quota?.ContextWindow is long window)
            context = string.Format(CultureInfo.CurrentCulture, "{0:N0}/{1:N0}", used, window);
        string rate = _outputSpeed is double speed ? speed.ToString("N1", CultureInfo.CurrentCulture) : unknown;
        ComposerMetrics.Text = string.Format(CultureInfo.CurrentCulture,
            T("aiComposerMetrics", "上下文 {0} · 输出 {1} tokens/s"), context, rate);
        ComposerQuotaButton.Visibility = quota is { Ok: true } ? Visibility.Visible : Visibility.Collapsed;
        ComposerQuotaRing.Value = quota is { IsUnlimited: false, DailyTokenLimit: > 0 }
            ? Math.Clamp(quota.UsedTokens * 100.0 / quota.DailyTokenLimit, 0, 100) : 100;
        if (quota is { Ok: true } && _quotaDetails is not null)
        {
            string today = quota.UsedTokens.ToString("N0", CultureInfo.CurrentCulture);
            if (!quota.IsUnlimited) today += "/" + quota.DailyTokenLimit.ToString("N0", CultureInfo.CurrentCulture);
            string details = string.Format(CultureInfo.CurrentCulture,
                T("aiComposerQuotaDetails", "今日 {0} tokens\n近 7 天 {1} tokens"), today,
                quota.WeeklyUsedTokens?.ToString("N0", CultureInfo.CurrentCulture) ?? unknown);
            _quotaDetails.Text = details;
            AutomationProperties.SetName(ComposerQuotaButton, details);
            ToolTipService.SetToolTip(ComposerQuotaButton, new ToolTip { Content = details });
        }
    }

    private string ReasoningLabel(string? effort) => effort switch
    {
        "none" => T("aiReasoningNone", "关闭思考"),
        "low" => T("aiReasoningLow", "低"),
        "high" => T("aiReasoningHigh", "深入思考"),
        "max" => T("aiReasoningMax", "最大思考"),
        _ => T("aiReasoningDefault", "默认思考")
    };

    private async void ComposerModel_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming) return;
        var settings = _settings;
        var menu = new MenuFlyout();
        if (settings.Mode == AiServiceMode.Official)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = ComposerModelText.Text, IsEnabled = false });
        }
        else
        {
            ComposerModelButton.IsEnabled = false;
            try
            {
                var models = await AiProtocolClient.FetchModelsAsync(settings, settings.GetDecryptedApiKey(), CancellationToken.None);
                if (!_isOpen || _isStreaming || !ReferenceEquals(settings, _settings)) return;
                foreach (string model in models.Prepend(settings.CustomModel).Distinct(StringComparer.Ordinal).Take(32))
                {
                    if (string.IsNullOrWhiteSpace(model)) continue;
                    var item = new ToggleMenuFlyoutItem { Text = model, IsChecked = model == settings.CustomModel };
                    item.Click += (_, _) =>
                    {
                        if (!_isStreaming && ReferenceEquals(settings, _settings))
                            LauncherAiSettingsStore.Save(settings with { CustomModel = model });
                    };
                    menu.Items.Add(item);
                }
            }
            catch (Exception)
            {
                if (!_isOpen) return;
                menu.Items.Add(new MenuFlyoutItem { Text = T("aiFetchModelsFailed", "无法获取模型列表"), IsEnabled = false });
            }
            finally { ComposerModelButton.IsEnabled = !_isStreaming; }
        }
        var settingsItem = new MenuFlyoutItem { Text = T("aiDrawerSettings", "AI 设置") };
        settingsItem.Click += (_, _) => OpenSettingsButton_Click(OpenSettingsButton, new RoutedEventArgs());
        menu.Items.Add(settingsItem);
        if (_isOpen && !_isClosing) menu.ShowAt(ComposerModelButton);
    }

    private static Task<AiOfficialMemeCatalog> LoadMemeCatalogAsync(AiServiceMode mode, CancellationToken token) =>
        mode == AiServiceMode.Official
            ? Task.Run(() => AiOfficialMemeCatalog.LoadFromDirectory(mode,
                Path.Combine(LauncherPaths.DataDir, "ai-meme-packs")), token)
            : Task.FromResult(AiOfficialMemeCatalog.Empty);

    private async Task RenderOfficialMemesAsync(IReadOnlyList<AiOfficialMemeAsset> assets, Panel panel, int generation, CancellationToken token)
    {
        foreach (var asset in assets)
        {
            if (_settings.Mode != AiServiceMode.Official || generation != _conversationGeneration) return;
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                using var writer = new DataWriter(stream);
                writer.WriteBytes(asset.PngBytes.ToArray());
                await writer.StoreAsync();
                writer.DetachStream();
                stream.Seek(0);
                var bitmap = new BitmapImage { DecodePixelWidth = 256 };
                await bitmap.SetSourceAsync(stream);
                if (generation != _conversationGeneration || _settings.Mode != AiServiceMode.Official) return;
                var image = new Image { Source = bitmap, MaxWidth = 132, MaxHeight = 132, HorizontalAlignment = HorizontalAlignment.Left };
                string credits = $"{asset.Caption} · {asset.Attribution} · {asset.License}";
                ToolTipService.SetToolTip(image, credits);
                AutomationProperties.SetName(image, credits);
                panel.Children.Add(image);
                AnimateMessageEntry(image);
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }
    }
}
