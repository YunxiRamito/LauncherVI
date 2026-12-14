using System.Globalization;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private long? _promptTokens;
    private double? _outputSpeed;
    private string? _reasoningEffort;
    private readonly TextBlock _group = new(), _shortWindow = new(), _week = new();
    private readonly TextBlock _groupLabel = new(), _shortLabel = new(), _weekLabel = new();
    private readonly Grid _weekRow = new();
    private readonly TextBlock _usageLegend = new() { FontSize = 11, Opacity = .7, HorizontalAlignment = HorizontalAlignment.Right };
    private const string MissingMetric = "—";

    private void InitializeComposerStatus()
    {
        var usage = new StackPanel { Width = 238, Spacing = 10 };
        void AddMetric(Grid row, TextBlock label, TextBlock value)
        {
            row.ColumnSpacing = 12;
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            label.TextWrapping = TextWrapping.Wrap;
            value.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            value.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(value, 1);
            row.Children.Add(label);
            row.Children.Add(value);
            usage.Children.Add(row);
        }
        AddMetric(new Grid(), _groupLabel, _group);
        _groupLabel.Opacity = .75;
        usage.Children.Add(new Border { Height = 1, Background = (Microsoft.UI.Xaml.Media.Brush)Resources["AiLineBrush"] });
        usage.Children.Add(_usageLegend);
        AddMetric(new Grid(), _shortLabel, _shortWindow);
        AddMetric(_weekRow, _weekLabel, _week);
        var flyout = new Flyout { Content = usage };
        ComposerQuotaButton.Flyout = flyout;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(15);
        timer.Tick += (_, _) =>
        {
            if (!flyout.IsOpen || !_isOpen || _lastQuota is not { } quota) { timer.Stop(); return; }
            UpdateQuotaRows(quota);
            if (!_isStreaming && DateTimeOffset.UtcNow >= _refreshQuotaAfter)
            {
                _refreshQuotaAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                _ = RefreshHeaderQuotaAsync();
            }
        };
        flyout.Opened += (_, _) =>
        {
            if (_lastQuota is not { } quota) return;
            UpdateQuotaRows(quota);
            if (!_isStreaming) _ = RefreshHeaderQuotaAsync();
            if (!quota.IsUnlimited) timer.Start();
        };
        flyout.Closed += (_, _) => timer.Stop();
        Unloaded += (_, _) => timer.Stop();
    }

    private DateTimeOffset _refreshQuotaAfter;
    private void UpdateQuotaRows(AiQuotaStatus quota)
    {
        var now = DateTimeOffset.UtcNow;
        bool dual = quota.HasRollingLimits || quota.IsUnlimited;
        bool timed = false;
        void Display(TextBlock value, string title, double? remaining, DateTimeOffset? reset)
        {
            string label = QuotaLeft(quota, remaining);
            string compact = remaining.HasValue && !quota.IsUnlimited ? Percent(remaining.Value) : label;
            if (!quota.IsUnlimited && remaining is < 100 && reset is { } at && at > now)
            {
                compact += " · " + AiQuotaStatus.TimeLeft(at - now);
                label += " · " + string.Format(CultureInfo.CurrentCulture, T("aiQuotaRecovery", "下一批额度在 {0} 恢复"), at.ToLocalTime().ToString("g"));
                timed = true;
            }
            value.Text = compact;
            AutomationProperties.SetName(value, title + " · " + label);
            ToolTipService.SetToolTip(value, label);
        }
        DateTimeOffset? daily = DateTimeOffset.TryParse(quota.ResetAt, out var date) ? date : null;
        Display(_shortWindow, _shortLabel.Text, dual ? quota.FiveHourPercent : quota.LimitingPercent, dual ? quota.FiveHourResetAt : daily);
        if (dual) Display(_week, _weekLabel.Text, quota.WeeklyPercent, quota.WeeklyResetAt);
        _usageLegend.Text = T("aiQuotaLegend", "剩余 · 恢复时间");
        _usageLegend.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static string Percent(double value) =>
        value is > 0 and < 1 ? "<1%" : value is > 99 and < 100 ? ">99%" : $"{Math.Clamp(value, 0, 100):0}%";

    private string QuotaLeft(AiQuotaStatus quota, double? percent) => quota.IsUnlimited
        ? T("aiNoCap", "不限额")
        : percent is double value ? string.Format(CultureInfo.CurrentCulture,
            T("aiQuotaPercentLeft", "还剩 {0}"), Percent(value)) : MissingMetric;

    private string QuotaSummary(AiQuotaStatus quota) => quota.HasRollingLimits || quota.IsUnlimited
        ? $"{T("aiQuotaFiveHours", "5 小时额度")} {QuotaLeft(quota, quota.FiveHourPercent)} · {T("aiQuotaSevenDays", "7 天额度")} {QuotaLeft(quota, quota.WeeklyPercent)}"
        : $"{T("aiQuotaDay", "今日额度")} {QuotaLeft(quota, quota.LimitingPercent)}";

    private void UpdateComposerStatus()
    {
        bool official = _settings.Mode == AiServiceMode.Official;
        var quota = official ? _lastQuota : null;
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
        string context = _promptTokens is long used && quota?.ContextWindow is > 0
            ? Percent(used * 100d / quota.ContextWindow.Value)
            : _promptTokens is long count ? $"{count:N0} tok" : MissingMetric;
        string rate = _outputSpeed is double speed && double.IsFinite(speed) ? $"{speed:0} tok/s" : MissingMetric;
        ComposerMetrics.Text = $"{context} · {rate}";
        string contextDetails = _promptTokens is long tokens && quota?.ContextWindow is > 0
            ? $"{tokens:N0} / {quota.ContextWindow.Value:N0}" : context;
        string details = string.Format(CultureInfo.CurrentCulture, T("aiComposerMetrics", "已用上下文 {0} · 输出 {1}"), contextDetails, rate);
        ToolTipService.SetToolTip(ContextStats, details);
        AutomationProperties.SetName(ComposerMetrics, details);
        bool hasQuota = quota is { HasQuotaDetails: true };
        ContextStats.Visibility = hasQuota || _promptTokens.HasValue || _outputSpeed.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ComposerStatsRow.Visibility = ContextStats.Visibility == Visibility.Visible ||
            ComposerReasoningButton.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        ComposerQuotaButton.Visibility = hasQuota ? Visibility.Visible : Visibility.Collapsed;
        if (quota is not { HasQuotaDetails: true })
        {
            ComposerQuotaButton.Flyout?.Hide();
            return;
        }
        // The ring shows usable allowance. Whichever window runs out first limits the next request.
        ComposerQuotaRing.Value = quota.LimitingPercent ?? 0;
        _groupLabel.Text = T("aiQuotaGroup", "额度分组");
        _group.Text = (quota.QuotaGroup ?? quota.ExemptReason)?.ToLowerInvariant() switch
        {
            "owner" => T("aiGroupOwner", "站长"),
            "admin" => T("aiGroupAdmin", "管理员"),
            "cocreator" => T("aiGroupCocreator", "共创"),
            "plus" => "Plus",
            "free" => T("aiGroupFree", "免费"),
            null when !quota.IsUnlimited => T("aiGroupFree", "免费"),
            _ => MissingMetric
        };
        bool dual = quota.HasRollingLimits || quota.IsUnlimited;
        _shortLabel.Text = dual ? T("aiQuotaFiveHours", "5 小时额度") : T("aiQuotaDay", "今日额度");
        _weekRow.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        _weekLabel.Text = T("aiQuotaSevenDays", "7 天额度");
        UpdateQuotaRows(quota);
        _refreshQuotaAfter = DateTimeOffset.UtcNow.AddMinutes(1);
        foreach (var next in new[] { quota.FiveHourResetAt, quota.WeeklyResetAt })
            if (next is { } at && at > DateTimeOffset.UtcNow && at < _refreshQuotaAfter) _refreshQuotaAfter = at;
        string label = QuotaSummary(quota);
        AutomationProperties.SetName(ComposerQuotaButton, label);
        ToolTipService.SetToolTip(ComposerQuotaButton, label);
    }

    private string ReasoningLabel(string? effort) => effort switch
    {
        "none" => T("aiReasoningNone", "关闭思考"),
        "low" => T("aiReasoningLow", "低"),
        "high" => T("aiReasoningHigh", "深入思考"),
        "max" => T("aiReasoningMax", "最大思考"),
        _ => T("aiReasoningDefault", "默认思考")
    };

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
