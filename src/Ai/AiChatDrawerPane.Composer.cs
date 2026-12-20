using System.Globalization;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuotaPath = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Storage.Streams;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private long? _promptTokens;
    private double? _outputSpeed;
    private string? _reasoningEffort;
    private readonly TextBlock _group = new(), _shortWindow = new(), _week = new();
    private readonly TextBlock _groupLabel = new(), _shortLabel = new(), _weekLabel = new();
    private readonly TextBlock _siteLabel = new(), _siteAllowance = new();
    private const string MissingMetric = "—";

    private void InitializeComposerStatus()
    {
        var usage = new StackPanel { Width = 246, Spacing = 9 };
        void AddMetric(Grid row, TextBlock label, TextBlock value)
        {
            row.ColumnSpacing = 12;
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            label.TextWrapping = TextWrapping.Wrap;
            label.Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiTextBrush"];
            value.Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentStrongBrush"];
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
        ShortTrack.Data = QuotaArc(100, upper: true);
        WeekTrack.Data = QuotaArc(100, upper: false);
        AddMetric(new Grid(), _shortLabel, _shortWindow);
        AddMetric(new Grid(), _weekLabel, _week);
        AddMetric(new Grid(), _siteLabel, _siteAllowance);
        var flyout = new Flyout { Content = usage, FlyoutPresenterStyle = (Style)Resources["AiQuotaPresenter"] };
        ComposerQuotaButton.Flyout = flyout;
        flyout.Opening += (_, _) =>
        {
            usage.RequestedTheme = _dialogTheme;
            usage.Width = Math.Clamp(ActualWidth - 56, 184, 246);
        };
        var timer = _quotaTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(15);
        timer.Tick += (_, _) =>
        {
            if (!_isOpen || _isClosing || _settings.Mode != AiServiceMode.Official ||
                _lastQuota is not { HasQuotaDetails: true }) { timer.Stop(); return; }
            // While only the ring is visible, query the server at a personal reset, never on each tick.
            var now = DateTimeOffset.UtcNow;
            if (!_isStreaming && (flyout.IsOpen && now >= _refreshQuotaAfter || now >= _personalResetAt))
            {
                _refreshQuotaAfter = now.AddMinutes(1);
                if (now >= _personalResetAt) _personalResetAt = _refreshQuotaAfter;
                _ = RefreshHeaderQuotaAsync(preserveError: true);
            }
        };
        flyout.Opened += (_, _) =>
        {
            if (_lastQuota is not { HasQuotaDetails: true }) return;
            if (!_isStreaming) _ = RefreshHeaderQuotaAsync();
            timer.Start();
        };
        flyout.Closed += (_, _) => { if (_personalResetAt == DateTimeOffset.MaxValue) timer.Stop(); };
        Unloaded += (_, _) => { timer.Stop(); CancelReasoningLookup(); };
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _quotaTimer;
    private DateTimeOffset _refreshQuotaAfter;
    private DateTimeOffset _personalResetAt = DateTimeOffset.MaxValue;
    // Leave a gap at each side of the ring. Both arcs fill from left to right.
    private static PathGeometry QuotaArc(double percent, bool upper)
    {
        const double radius = 9, center = 11, gap = 14 * Math.PI / 180;
        Windows.Foundation.Point PointAt(double fraction)
        {
            double angle = gap + (Math.PI - 2 * gap) * fraction;
            return new(center - radius * Math.Cos(angle), center + (upper ? -radius : radius) * Math.Sin(angle));
        }
        var figure = new PathFigure { StartPoint = PointAt(0), IsFilled = false };
        figure.Segments.Add(new ArcSegment
        {
            Size = new Windows.Foundation.Size(radius, radius),
            Point = PointAt(percent / 100),
            SweepDirection = upper ? SweepDirection.Clockwise : SweepDirection.Counterclockwise
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void UpdateQuotaRows(AiQuotaStatus quota)
    {
        void Display(TextBlock value, string title, double? remaining, bool personal = true)
        {
            value.Text = quota.FormatRemaining(remaining, T, personal);
            AutomationProperties.SetName(value, title + " · " + value.Text);
        }
        Display(_shortWindow, _shortLabel.Text, quota.FiveHourPercent);
        Display(_week, _weekLabel.Text, quota.WeeklyPercent);
        Display(_siteAllowance, _siteLabel.Text, quota.GlobalDailyPercent, personal: false);

        void Draw(QuotaPath track, QuotaPath normal, QuotaPath low, double? percent, bool upper)
        {
            if (quota.IsUnlimited) percent = 100;
            // Dashes mean missing data. A depleted window retains its solid empty track.
            track.StrokeDashArray = percent.HasValue ? new DoubleCollection() : new DoubleCollection { 1, 2 };
            normal.Data = percent is > 10 ? QuotaArc(percent.Value, upper) : null;
            low.Data = percent is > 0 and <= 10 ? QuotaArc(percent.Value, upper) : null;
        }
        Draw(ShortTrack, ShortArc, ShortLowArc, quota.FiveHourPercent, upper: true);
        Draw(WeekTrack, WeekArc, WeekLowArc, quota.WeeklyPercent, upper: false);
    }

    private void UpdateComposerStatus()
    {
        bool official = _settings.Mode == AiServiceMode.Official;
        var quota = official && !OfficialPaused ? _lastQuota : null;
        UpdateReasoningSelector();
        long? window = official ? Math.Min(quota?.ContextWindow ?? AiConversationLimits.OfficialTokens, AiConversationLimits.OfficialTokens) : null;
        string Compact(long n) => n < 1000 ? $"{n}" : $"{n / 1000d:0.#}k";
        string context = window is > 0
            ? $"{(_promptTokens is long used ? Compact(used) : MissingMetric)}/{Compact(window.Value)}"
            : _promptTokens is long count ? $"{count:N0} tok" : MissingMetric;
        string rate = _outputSpeed is double speed && double.IsFinite(speed) ? $"{speed:0} tok/s" : MissingMetric;
        string percent = _promptTokens is long usedTokens && window is > 0
            ? AiQuotaStatus.FormatPercent(usedTokens * 100d / window.Value) : "";
        ComposerMetrics.Text = context + (percent.Length == 0 ? "" : $" · {percent}") +
            (_outputSpeed.HasValue ? $" · {rate}" : "");
        string contextDetails = window is > 0
            ? $"{(_promptTokens?.ToString("N0") ?? MissingMetric)} / {window.Value:N0} {percent}" : context;
        string details = string.Format(CultureInfo.CurrentCulture, T("aiComposerMetrics", "已用上下文 {0} · 输出 {1}"), contextDetails, rate);
        ToolTipService.SetToolTip(ContextStats, details);
        AutomationProperties.SetName(ComposerMetrics, details);
        bool hasQuota = quota is { HasQuotaDetails: true };
        ContextStats.Visibility = window is > 0 || hasQuota || _promptTokens.HasValue || _outputSpeed.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ComposerStatsRow.Visibility = ContextStats.Visibility == Visibility.Visible ||
            ComposerReasoningButton.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        ComposerQuotaButton.Visibility = hasQuota ? Visibility.Visible : Visibility.Collapsed;
        if (quota is not { HasQuotaDetails: true })
        {
            _quotaTimer?.Stop();
            ComposerQuotaButton.Flyout?.Hide();
            return;
        }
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
        _shortLabel.Text = T("aiQuotaFiveHours", "5 小时额度");
        _weekLabel.Text = T("aiQuotaSevenDays", "7 天额度");
        _siteLabel.Text = T("aiQuotaGlobalDay", "全站今日额度");
        UpdateQuotaRows(quota);
        var now = DateTimeOffset.UtcNow;
        _personalResetAt = DateTimeOffset.MaxValue;
        if (!quota.IsUnlimited && quota.HasFixedWindows)
        {
            foreach (var next in new[] { quota.FiveHourResetAt, quota.WeeklyResetAt })
                if (next is { } at && at < _personalResetAt) _personalResetAt = at;
        }
        if (_isOpen && _personalResetAt != DateTimeOffset.MaxValue) _quotaTimer?.Start();
        else if (ComposerQuotaButton.Flyout?.IsOpen != true) _quotaTimer?.Stop();
        _refreshQuotaAfter = now.AddMinutes(1);
        foreach (var next in new[] { quota.FiveHourResetAt, quota.WeeklyResetAt, quota.GlobalDailyResetAt })
            if (next is { } at && at > now && at < _refreshQuotaAfter) _refreshQuotaAfter = at;
        string label = quota.FormatPersonalSummary(T);
        AutomationProperties.SetName(ComposerQuotaButton, label);
        ToolTipService.SetToolTip(ComposerQuotaButton, label);
    }

    private LauncherAiSettings? _reasoningProvider;
    private AiReasoningCapabilities _reasoningCapabilities = AiReasoningCapabilities.Empty;
    private CancellationTokenSource? _reasoningLookup;
    private DateTimeOffset _reasoningRefreshAfter;

    private void CancelReasoningLookup()
    {
        _reasoningLookup?.Cancel();
        _reasoningLookup = null;
        _reasoningRefreshAfter = default;
    }

    private void UpdateReasoningSelector()
    {
        var settings = _settings;
        if (_reasoningProvider is not { } owner || !owner.SameConversationOwner(settings, null, null)
            || owner.CustomModel != settings.CustomModel)
        {
            CancelReasoningLookup();
            _reasoningProvider = settings;
            _reasoningCapabilities = AiReasoningCapabilities.Empty;
            _reasoningEffort = null;
            ComposerReasoningButton.Flyout?.Hide();
            ComposerReasoningButton.Flyout = null;
        }
        if (settings.Mode != AiServiceMode.Custom || string.IsNullOrWhiteSpace(settings.CustomModel) ||
            string.IsNullOrWhiteSpace(settings.CustomBaseUrl))
        {
            ComposerReasoningButton.Visibility = Visibility.Collapsed;
            return;
        }
        if (_isOpen && !_isClosing && !_isStreaming && _reasoningLookup is null && DateTimeOffset.UtcNow >= _reasoningRefreshAfter)
            _ = LoadReasoningOptionsAsync(settings);

        var metadata = _reasoningCapabilities;
        var choices = AiReasoningPolicy.Choices(settings.CustomProtocol, settings.CustomModel, metadata.HasMetadata ? metadata.Levels : null);
        if (_reasoningEffort is not null && !choices.Contains(_reasoningEffort)) _reasoningEffort = null;
        ComposerReasoningButton.Visibility = choices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ComposerReasoningButton.IsEnabled = !_isStreaming;
        string siteDefault = T("aiReasoningSite", "跟随站点");
        if (metadata.DefaultLevel is { } level && choices.Contains(level)) siteDefault += " · " + ReasoningLabel(level);
        ComposerReasoningButton.Content = _reasoningEffort is null ? siteDefault : ReasoningLabel(_reasoningEffort);
        var flyout = new MenuFlyout();
        foreach (string? effort in choices.Prepend<string?>(null))
        {
            var choice = new ToggleMenuFlyoutItem
            {
                Text = effort is null ? siteDefault : ReasoningLabel(effort),
                IsChecked = _reasoningEffort == effort
            };
            choice.Click += (_, _) =>
            {
                if (_isStreaming || _settings.Mode != AiServiceMode.Custom || ComposerReasoningButton.Flyout != flyout) return;
                _reasoningEffort = effort;
                UpdateComposerStatus();
            };
            flyout.Items.Add(choice);
        }
        ComposerReasoningButton.Flyout = flyout;
        ToolTipService.SetToolTip(ComposerReasoningButton, metadata.HasMetadata
            ? T("aiReasoningListed", "可用强度由当前站点提供")
            : T("aiReasoningManual", "站点未提供档位。手动选择前请确认模型支持。"));
    }

    private async Task LoadReasoningOptionsAsync(LauncherAiSettings settings)
    {
        using var lookup = new CancellationTokenSource();
        _reasoningLookup = lookup;
        AiReasoningCapabilities capabilities;
        try { capabilities = await AiProtocolClient.FetchReasoningCapabilitiesAsync(settings, lookup.Token); }
        catch (Exception) { capabilities = AiReasoningCapabilities.Empty; }
        if (_reasoningLookup != lookup || lookup.IsCancellationRequested) return;
        _reasoningLookup = null;
        _reasoningRefreshAfter = DateTimeOffset.UtcNow.AddMinutes(5);
        _reasoningCapabilities = capabilities;
        if (_isOpen && !_isClosing) UpdateComposerStatus();
    }

    private string ReasoningLabel(string? effort) => effort switch
    {
        "none" => T("aiReasoningNone", "关闭思考"),
        "minimal" => T("aiReasoningMinimal", "最低"),
        "low" => T("aiReasoningLow", "低"),
        "medium" => T("aiReasoningMedium", "中等"),
        "high" => T("aiReasoningHigh", "深入思考"),
        "xhigh" => T("aiReasoningXHigh", "极高"),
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
