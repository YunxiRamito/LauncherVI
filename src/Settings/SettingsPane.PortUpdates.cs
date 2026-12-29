using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Settings → Updates: port (deployed repository) update checking and silent updates.
///
/// This is the C# counterpart of the source launcher's "cloud control" panel: it
/// lists every deployed port that has a newer catalog version, lets the user apply
/// them one at a time or all at once, and exposes the auto-check / silent-update
/// switches plus the recheck interval.
/// </summary>
public sealed partial class SettingsPane
{
    internal event EventHandler? PortUpdateCheckRequested;
    internal event EventHandler? PortUpdateApplyAllRequested;
    internal event Action<string>? PortUpdateApplyRequested;
    internal event Action<bool>? PortAutoCheckChanged;
    internal event Action<bool>? PortAutoApplyChanged;
    internal event Action<int>? PortIntervalChanged;
    internal event Action<int>? PortMaxConcurrencyChanged;

    private bool _portUpdateReady;
    private bool _portUpdatesWorking;
    private int _portUpdateTotal;
    private int _portUpdateDone;
    private Microsoft.UI.Xaml.Media.Brush? _portRowSurface;
    private Microsoft.UI.Xaml.Media.Brush? _portRowLine;
    private Microsoft.UI.Xaml.Media.Brush? _portRowText;
    private Microsoft.UI.Xaml.Media.Brush? _portRowMuted;
    private Microsoft.UI.Xaml.Media.Brush? _portRowAccent;
    private Microsoft.UI.Xaml.Media.Brush? _portRowAccentSoft;

    /// <summary>Row brushes for the port update list; rows are built in code so they need these.</summary>
    internal void ApplyPortUpdatePalette(Microsoft.UI.Xaml.Media.Brush surface, Microsoft.UI.Xaml.Media.Brush line,
        Microsoft.UI.Xaml.Media.Brush text, Microsoft.UI.Xaml.Media.Brush muted,
        Microsoft.UI.Xaml.Media.Brush accentSoft, Microsoft.UI.Xaml.Media.Brush onAccentSoft)
    {
        _portRowSurface = surface;
        _portRowLine = line;
        _portRowText = text;
        _portRowMuted = muted;
        _portRowAccent = onAccentSoft;
        _portRowAccentSoft = accentSoft;
    }

    private Microsoft.UI.Xaml.Media.Brush RowBrush(Microsoft.UI.Xaml.Media.Brush? value, string key, Windows.UI.Color fallback) =>
        value ?? (Application.Current.Resources.TryGetValue(key, out object? found) && found is Microsoft.UI.Xaml.Media.Brush brush
            ? brush
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(fallback));

    /// <summary>Fill the port update card from the persisted check result.</summary>
    internal void SetPortUpdateState(UpdateCheckResult? result, UpdateSettings settings, bool working,
        string? progressNote, double? progressPercent)
    {
        _portUpdatesWorking = working;

        _portUpdateReady = false;
        PortAutoCheckToggle.IsOn = settings.AutoCheck;
        PortAutoApplyToggle.IsOn = settings.AutoApply;
        SelectInterval(settings.IntervalMinutes);
        SelectConcurrency(UpdateSettings.NormalizeMaxConcurrency(settings.MaxConcurrency));
        _portUpdateReady = true;

        SetUpdateCheckActivity();
        PortUpdateProgressBar.Visibility = progressPercent is null ? Visibility.Collapsed : Visibility.Visible;
        if (progressPercent is { } percent)
            PortUpdateProgressBar.Value = Math.Clamp(percent, 0, 100);

        int count = result?.Updates.Count ?? 0;
        _repositoryUpdateCount = count;
        PortUpdateAllButton.Visibility = count > 1 && !working ? Visibility.Visible : Visibility.Collapsed;
        PortUpdateAllButton.IsEnabled = count > 0 && !working;

        string summary = progressNote ?? string.Empty;
        if (summary.Length == 0 && result is not null)
            summary = result.WithSkipped(string.Format(_text("portUpdateSummaryFormat"), count, result.CheckedCount,
                DescribeCheckedAt(result.CheckedAt)), _text);
        PortUpdateSummaryText.Text = summary;

        PortUpdatesPanel.Children.Clear();
        PortUpdateEmptyText.Visibility = count == 0 && (!working || summary.Length == 0) ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0)
        {
            PortUpdateEmptyText.Text = working
                ? _text("portUpdateChecking")
                : result is null
                    ? _text("portUpdateNeverChecked")
                    : result.EmptySummary(_text);
        }
        else
        {
            foreach (var update in result!.Updates)
                PortUpdatesPanel.Children.Add(BuildPortUpdateRow(update, working));
        }
        RefreshUpdateFilters();
    }

    /// <summary>Show live progress while a silent update pass is redeploying ports.</summary>
    internal void SetPortUpdateProgress(int total, int done, string note)
    {
        _portUpdateTotal = total;
        _portUpdateDone = done;
        PortUpdateRing.IsActive = true;
        PortUpdateRing.Visibility = Visibility.Visible;
        PortUpdateProgressBar.Visibility = Visibility.Visible;
        PortUpdateProgressBar.Value = total <= 0 ? 0 : Math.Clamp(done * 100.0 / total, 0, 100);
        PortUpdateSummaryText.Text = note;
        PortCheckNowButton.IsEnabled = false;
        PortUpdateAllButton.IsEnabled = false;
    }

    private FrameworkElement BuildPortUpdateRow(UpdateCandidate update, bool working)
    {
        string title = update.Title.Length > 0 ? update.Title : update.Repo;
        string current = update.CurrentLabel.Length > 0 ? update.CurrentLabel : update.CurrentVersion;
        string latest = update.LatestLabel.Length > 0 ? update.LatestLabel : update.LatestVersion;
        return BuildContentUpdateRow(title, current, latest, update.AssetSize, update.Repo,
            "RepoUpdate_" + update.Repo, !working, () => PortUpdateApplyRequested?.Invoke(update.Repo));
    }

    private FrameworkElement BuildContentUpdateRow(string title, string currentText, string latestText,
        long size, string context, string id, bool enabled, Action onApply, string companion = "",
        string? actionLabel = null)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = RowBrush(_portRowText, "TextBrush", Windows.UI.Color.FromArgb(255, 0x30, 0x21, 0x2D)),
            TextWrapping = TextWrapping.Wrap,
        });
        string versions = latestText.Length > 0
            ? string.Format(_text("portUpdateVersionFormat"), currentText, latestText)
            : currentText;
        if (size > 0)
            versions += " · " + LauncherPaths.FormatBytes(size);
        text.Children.Add(new TextBlock
        {
            Text = versions,
            FontSize = 11,
            Foreground = RowBrush(_portRowMuted, "MutedBrush", Windows.UI.Color.FromArgb(255, 0x73, 0x58, 0x69)),
            TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = context,
            FontSize = 11,
            Visibility = string.IsNullOrEmpty(context) ? Visibility.Collapsed : Visibility.Visible,
            Opacity = 0.75,
            Foreground = RowBrush(_portRowMuted, "MutedBrush", Windows.UI.Color.FromArgb(255, 0x73, 0x58, 0x69)),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (companion.Length != 0)
            text.Children.Add(new TextBlock
            {
                Text = companion,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AccentStrongBrush"],
                FontSize = 12, Margin = new Thickness(0, 2, 0, 0)
            });
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var apply = new Button
        {
            Content = actionLabel ?? _text("portUpdateApply"),
            MinHeight = 32,
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = RowBrush(_portRowLine, "LineBrush", Windows.UI.Color.FromArgb(255, 0xE6, 0xCB, 0xD6)),
            Background = RowBrush(_portRowAccentSoft, "AccentSoftBrush", Windows.UI.Color.FromArgb(255, 0xF9, 0xE6, 0xEE)),
            Foreground = RowBrush(_portRowAccent, "OnAccentSoftBrush", Windows.UI.Color.FromArgb(255, 0x30, 0x21, 0x2D)),
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(apply, $"{actionLabel ?? _text("portUpdateApply")} · {title}");
        AutomationProperties.SetAutomationId(apply, id);
        apply.Click += (_, _) => onApply();
        Grid.SetColumn(apply, 1);
        grid.Children.Add(apply);

        var card = new Border
        {
            Padding = new Thickness(12, 9, 10, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = RowBrush(_portRowLine, "LineBrush", Windows.UI.Color.FromArgb(255, 0xE6, 0xCB, 0xD6)),
            Background = RowBrush(_portRowSurface, "SurfaceBrush", Microsoft.UI.Colors.White),
            Child = grid,
        };
        // 端口更新行是代码 new 的，卡片 8 / 按钮 6 的圆角跟着窗口风格走（Win10 档直角）。
        // 按钮还没进可视树，Sweep 可能走不到它，所以单独登记一次。
        LauncherCornerStyle.Apply(apply, Control.CornerRadiusProperty, new CornerRadius(6));
        LauncherCornerStyle.Sweep(card);
        if (!_reduceMotion) LauncherButtonMotion.AttachFade(card);
        return card;
    }

    private void SelectInterval(int minutes)
    {
        int best = 60;
        foreach (var item in PortIntervalComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) &&
                (value == minutes || Math.Abs(value - minutes) < Math.Abs(best - minutes)))
                best = value;
        }
        foreach (var item in PortIntervalComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) && value == best)
            {
                PortIntervalComboBox.SelectedItem = item;
                return;
            }
        }
    }

    private void SelectConcurrency(int count)
    {
        int normalized = UpdateSettings.NormalizeMaxConcurrency(count);
        int best = 4;
        foreach (var item in PortConcurrencyComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) &&
                (value == normalized || Math.Abs(value - normalized) < Math.Abs(best - normalized)))
                best = value;
        }
        foreach (var item in PortConcurrencyComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) && value == best)
            {
                PortConcurrencyComboBox.SelectedItem = item;
                return;
            }
        }
    }

    private static string DescribeCheckedAt(string value)
    {
        if (value.Length == 0)
            return string.Empty;
        return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var at)
            ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture)
            : value;
    }

    internal void ApplyPortUpdateLocalization()
    {
        PortUpdateOptionsLabel.Text = _text("portUpdateOptions");
        PortAutoCheckLabel.Text = _text("portAutoCheck");
        PortAutoApplyLabel.Text = _text("portAutoApply");
        PortIntervalLabel.Text = _text("portCheckInterval");
        PortConcurrencyLabel.Text = _text("portUpdateConcurrency");
        AutomationProperties.SetName(ContentFilters, _text("updatesContentTitle"));
        UpdatePortOptionsLabel();
        string checkContentLabel = _text("portCheckContentScope");
        if (string.Equals(checkContentLabel, "portCheckContentScope", StringComparison.Ordinal))
        {
            checkContentLabel = (_launcherText?.Language ?? "zh-CN") switch
            {
                "zh-Hant" => "檢查倉庫與工坊",
                "en" => "Check repos & workshop",
                "ja" => "リポジトリ・工坊を確認",
                _ => "检查仓库与工坊",
            };
        }
        PortCheckNowText.Text = checkContentLabel;
        PortUpdateAllText.Text = _text("portUpdateAll");
        for (int i = 0; i < PortIntervalComboBox.Items.Count; i++)
        {
            if (PortIntervalComboBox.Items[i] is not ComboBoxItem item)
                continue;
            string minutes = item.Tag as string ?? string.Empty;
            item.Content = string.Format(_text("portIntervalFormat"), minutes);
        }
        for (int i = 0; i < PortConcurrencyComboBox.Items.Count; i++)
        {
            if (PortConcurrencyComboBox.Items[i] is not ComboBoxItem item)
                continue;
            string count = item.Tag as string ?? string.Empty;
            item.Content = string.Format(_text("portConcurrencyFormat"), count);
        }
        AutomationProperties.SetName(PortAutoCheckToggle, _text("portAutoCheck"));
        AutomationProperties.SetName(PortAutoApplyToggle, _text("portAutoApply"));
        AutomationProperties.SetName(PortIntervalComboBox, _text("portCheckInterval"));
        AutomationProperties.SetName(PortConcurrencyComboBox, _text("portUpdateConcurrency"));
        AutomationProperties.SetName(PortCheckNowButton, checkContentLabel);
        ToolTipService.SetToolTip(PortCheckNowButton, _text("updatesCheckHint"));
        AutomationProperties.SetName(PortUpdateAllButton, _text("portUpdateAll"));
    }

    private void PortAutoCheckToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_portUpdateReady)
            return;
        PortAutoCheckChanged?.Invoke(PortAutoCheckToggle.IsOn);
    }

    private void PortAutoApplyToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_portUpdateReady)
            return;
        PortAutoApplyChanged?.Invoke(PortAutoApplyToggle.IsOn);
    }

    private void PortIntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_portUpdateReady || PortIntervalComboBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out int minutes))
            return;
        PortIntervalChanged?.Invoke(minutes);
    }

    private void PortConcurrencyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_portUpdateReady || PortConcurrencyComboBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out int count))
            return;
        PortMaxConcurrencyChanged?.Invoke(count);
    }

    private void PortCheckNowButton_Click(object sender, RoutedEventArgs args)
    {
        if (PortUpdateCheckRequested is null)
        {
            ShowContentCheckStatus(_text("contentCheckStarting"));
            return;
        }
        _workshopFailure = "";
        PortUpdateCheckRequested.Invoke(this, EventArgs.Empty);
    }

    private void PortUpdateAllButton_Click(object sender, RoutedEventArgs args) =>
        PortUpdateApplyAllRequested?.Invoke(this, EventArgs.Empty);
}
