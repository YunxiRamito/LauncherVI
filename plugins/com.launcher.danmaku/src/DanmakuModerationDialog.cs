using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherV.Danmaku;

/// <summary>
/// 禁言时长：站点 <c>parseMuteDuration</c>（<c>api/_danmaku-mutes.js:19-28</c>）认的那几档，
/// 外加自定义 <c>{1-4320}h</c> / <c>{1-180}d</c>。
///
/// <para>这里是<b>唯一</b>一份时长表：「实时弹幕右键」「历史卡片右键」「人工复核封禁」三处都从它取，
/// 发给服务端的也是它算出来的令牌串。</para>
/// </summary>
internal static class DanmakuMuteDuration
{
    internal const string DefaultToken = "30m";

    internal static readonly (string Token, string ZhCn, string ZhHant, string En, string Ja)[] Presets =
    [
        ("10m", "10 分钟", "10 分鐘", "10 min", "10 分"),
        ("30m", "30 分钟", "30 分鐘", "30 min", "30 分"),
        ("24h", "24 小时", "24 小時", "24 h", "24 時間"),
        ("3d", "3 天", "3 天", "3 days", "3 日"),
        ("7d", "7 天", "7 天", "7 days", "7 日"),
        ("30d", "30 天", "30 天", "30 days", "30 日"),
        ("180d", "180 天", "180 天", "180 days", "180 日"),
        ("permanent", "永久", "永久", "Permanent", "永久"),
    ];

    private static readonly HashSet<string> Tokens = new(Presets.Length, StringComparer.Ordinal)
    {
        "10m", "30m", "24h", "3d", "7d", "30d", "180d", "permanent",
    };

    /// <summary>自定义小时的合法区间（服务端 <c>amount &lt;= 4320</c>）。</summary>
    internal const int MinimumHours = 1;
    internal const int MaximumHours = 4320;
    internal const int MinimumDays = 1;
    internal const int MaximumDays = 180;

    /// <summary>
    /// 令牌合法吗：八个档位之一，或 <c>^[1-9]\d{0,3}[hd]$</c> 且 h ≤ 4320 / d ≤ 180。
    /// 和服务端同一个判据，避免「前端看着能选、服务端 400」。
    /// </summary>
    internal static bool IsValidToken(string? token)
    {
        string value = (token ?? string.Empty).Trim();
        if (value.Length == 0)
            return false;
        if (Tokens.Contains(value))
            return true;
        if (value.Length is < 2 or > 5)
            return false;
        char unit = value[^1];
        if (unit is not ('h' or 'd'))
            return false;
        string digits = value[..^1];
        if (digits.Length is < 1 or > 4 || digits[0] == '0')
            return false;
        foreach (char c in digits)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        int amount = int.Parse(digits, CultureInfo.InvariantCulture);
        return unit == 'h'
            ? amount >= MinimumHours && amount <= MaximumHours
            : amount >= MinimumDays && amount <= MaximumDays;
    }

    internal static string Hours(int hours) =>
        string.Format(CultureInfo.InvariantCulture, "{0}h", Math.Clamp(hours, MinimumHours, MaximumHours));

    internal static string Days(int days) =>
        string.Format(CultureInfo.InvariantCulture, "{0}d", Math.Clamp(days, MinimumDays, MaximumDays));

    /// <summary>给玩家看的时长：档位用四语名，自定义写成「120 小时」/「5 天」。</summary>
    internal static string Label(string? language, string? token)
    {
        string value = (token ?? string.Empty).Trim();
        foreach ((string key, string zhCn, string zhHant, string en, string ja) in Presets)
        {
            if (string.Equals(key, value, StringComparison.Ordinal))
                return DanmakuLocale.Pick(language, zhCn, zhHant, en, ja);
        }
        if (value.Length >= 2 && value[^1] is 'h' or 'd' &&
            int.TryParse(value[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount))
        {
            return value[^1] == 'h'
                ? DanmakuLocale.Pick(language, $"{amount} 小时", $"{amount} 小時", $"{amount} h", $"{amount} 時間")
                : DanmakuLocale.Pick(language, $"{amount} 天", $"{amount} 天", $"{amount} days", $"{amount} 日");
        }
        return value.Length > 0 ? value : "-";
    }
}

/// <summary>到期时间统一按北京时间（UTC+8）显示：站点与后台都按这个时区对账。</summary>
internal static class DanmakuModerationClock
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    internal static string Beijing(DateTimeOffset moment)
    {
        DateTimeOffset at = moment.ToOffset(Offset);
        DateTimeOffset now = DateTimeOffset.UtcNow.ToOffset(Offset);
        string pattern = at.Year == now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm";
        return at.ToString(pattern, CultureInfo.InvariantCulture);
    }
}

/// <summary>要封禁的是哪一条：<c>Message</c> 走禁言接口，<c>WordReview</c> 走人工复核决断。</summary>
internal enum DanmakuModerationTargetKind
{
    Message,
    WordReview,
}

/// <summary>
/// 一份「待封禁弹幕」的描述：作者 + 正文 +（人工复核才有）命中规则。
/// 只带字符，不带任何会话材料 —— 弹窗里显示什么，请求里就只发 <see cref="MessageId"/> + 时长。
/// </summary>
internal sealed record DanmakuModerationTarget(
    DanmakuModerationTargetKind Kind,
    string MessageId,
    string Author,
    string Text,
    string Rule,
    bool Guest);

/// <summary>禁言弹窗的结局：成功时 <see cref="Duration"/> 是真正提交上去的那一档。</summary>
internal sealed record DanmakuModerationOutcome(bool Ok, string Duration, string Detail);

/// <summary>
/// 统一的禁言时长弹窗（锚定 Flyout）：顶部被操作弹幕摘录 → 8 档快捷时长 → 自定义小时 / 天 →
/// 「确认封禁并禁言」。
///
/// <para><b>三处共用</b>：实时弹幕右键、历史卡片右键（都 <see cref="DanmakuModerationTargetKind.Message"/>）、
/// 人工复核封禁（<see cref="DanmakuModerationTargetKind.WordReview"/>）。</para>
///
/// <para><b>提交中禁按钮</b>：一次确认只发一个请求，失败<b>不关窗</b> —— 把服务端原话显示在下面，
/// 玩家可以换个时长再试，也可以取消。</para>
/// </summary>
internal sealed class DanmakuModerationDialog
{
    private readonly DanmakuTheme _theme;
    private readonly DanmakuActions _actions;
    private readonly IPluginLog _log;
    private readonly Func<string> _language;

    internal DanmakuModerationDialog(DanmakuTheme theme, DanmakuActions actions, IPluginLog log, Func<string> language)
    {
        _theme = theme;
        _actions = actions;
        _log = log;
        _language = language;
    }

    private Flyout? _activeFlyout;
    internal void Hide() => _activeFlyout?.Hide();

    /// <summary>弹窗正在显示（浮层据此推迟思考框与轻浮窗，避免三层叠在一起）。</summary>
    internal bool IsOpen { get; private set; }

    /// <summary>
    /// 打开弹窗并等玩家做决定。<paramref name="anchor"/> 是可见的输入栏或账号旁的弹幕按钮。
    /// 返回值 <see cref="DanmakuModerationOutcome.Ok"/> 为假时 <see cref="DanmakuModerationOutcome.Detail"/>
    /// 是给玩家看的原因（服务端原话优先）。
    /// </summary>
    internal async Task<DanmakuModerationOutcome> ShowAsync(DanmakuModerationTarget target, FrameworkElement anchor,
        CancellationToken cancel = default)
    {
        string lang = _language();
        var completion = new TaskCompletionSource<DanmakuModerationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        // —— 单选组：8 档 + 2 个自定义，同一个 GroupName，天然互斥 ——
        var radios = new List<(string Token, RadioButton Radio)>(DanmakuMuteDuration.Presets.Length);
        var presetGrid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        for (int column = 0; column < 4; column++)
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        presetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        int defaultIndex = 1;   // 30 分钟
        for (int index = 0; index < DanmakuMuteDuration.Presets.Length; index++)
        {
            (string token, string zhCn, string zhHant, string en, string ja) = DanmakuMuteDuration.Presets[index];
            var radio = new RadioButton
            {
                Content = DanmakuLocale.Pick(lang, zhCn, zhHant, en, ja),
                GroupName = "DanmakuMuteDurationGroup",
                FontSize = 11.5,
                MinWidth = 0,
                Padding = new Thickness(2, 4, 2, 4),
                IsChecked = index == defaultIndex,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(radio, $"DanmakuMutePreset_{token}");
            AutomationProperties.SetName(radio, DanmakuMuteDuration.Label(lang, token));
            Grid.SetColumn(radio, index % 4);
            Grid.SetRow(radio, index / 4);
            presetGrid.Children.Add(radio);
            radios.Add((token, radio));
        }

        var hoursRadio = new RadioButton
        {
            Content = DanmakuLocale.ModerationDialogHours(lang),
            GroupName = "DanmakuMuteDurationGroup",
            FontSize = 11.5,
            MinWidth = 0,
            Padding = new Thickness(2, 4, 2, 4),
        };
        var hoursBox = new NumberBox
        {
            Minimum = DanmakuMuteDuration.MinimumHours,
            Maximum = DanmakuMuteDuration.MaximumHours,
            Value = 24,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 96,
            FontSize = 11.5,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var daysRadio = new RadioButton
        {
            Content = DanmakuLocale.ModerationDialogDays(lang),
            GroupName = "DanmakuMuteDurationGroup",
            FontSize = 11.5,
            MinWidth = 0,
            Padding = new Thickness(2, 4, 2, 4),
        };
        var daysBox = new NumberBox
        {
            Minimum = DanmakuMuteDuration.MinimumDays,
            Maximum = DanmakuMuteDuration.MaximumDays,
            Value = 3,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 96,
            FontSize = 11.5,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(hoursRadio, "DanmakuMuteCustomHours");
        AutomationProperties.SetAutomationId(daysRadio, "DanmakuMuteCustomDays");
        AutomationProperties.SetAutomationId(hoursBox, "DanmakuMuteHoursBox");
        AutomationProperties.SetAutomationId(daysBox, "DanmakuMuteDaysBox");
        hoursRadio.Tag = hoursBox;
        daysRadio.Tag = daysBox;
        AutomationProperties.SetName(hoursBox, DanmakuLocale.ModerationDialogHours(lang));
        AutomationProperties.SetName(daysBox, DanmakuLocale.ModerationDialogDays(lang));
        foreach (var (_, radio) in radios)
            radio.Checked += (_, _) => hoursBox.IsEnabled = daysBox.IsEnabled = false;
        hoursRadio.Checked += (_, _) =>
        {
            hoursBox.IsEnabled = true;
            daysBox.IsEnabled = false;
        };
        daysRadio.Checked += (_, _) =>
        {
            daysBox.IsEnabled = true;
            hoursBox.IsEnabled = false;
        };

        var customGrid = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
        customGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        customGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        customGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(hoursRadio, 0);
        Grid.SetColumn(hoursRadio, 0);
        Grid.SetRow(hoursBox, 0);
        Grid.SetColumn(hoursBox, 1);
        hoursBox.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetRow(daysRadio, 1);
        Grid.SetColumn(daysRadio, 0);
        Grid.SetRow(daysBox, 1);
        Grid.SetColumn(daysBox, 1);
        daysBox.HorizontalAlignment = HorizontalAlignment.Left;
        customGrid.Children.Add(hoursRadio);
        customGrid.Children.Add(hoursBox);
        customGrid.Children.Add(daysRadio);
        customGrid.Children.Add(daysBox);

        // —— 顶部摘录：作者 + 正文 +（人工复核）命中规则 ——
        var excerpt = new StackPanel { Spacing = 2 };
        string author = target.Guest || target.Author.Length == 0
            ? DanmakuLocale.GuestName(lang)
            : target.Author;
        var sender = new TextBlock
        {
            Text = $"{DanmakuLocale.ModerationDialogSender(lang)}：{author}",
            FontSize = 11,
            Foreground = _theme.MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var body = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(target.Text) ? "…" : target.Text.Trim(),
            FontSize = 12.5,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        excerpt.Children.Add(sender);
        excerpt.Children.Add(body);
        if (target.Rule.Length > 0)
        {
            excerpt.Children.Add(new TextBlock
            {
                Text = DanmakuLocale.ModerationRule(lang, target.Rule),
                FontSize = 11,
                Foreground = new SolidColorBrush(DangerInk),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            });
        }

        var excerptBox = new Border
        {
            Background = new SolidColorBrush(DanmakuTheme.Mix(_theme.SurfaceColor, _theme.TextColor,
                _theme.IsHighContrast ? 0 : (_theme.IsDark ? 0.06 : 0.04))),
            BorderBrush = _theme.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.ControlRadius(),
            Padding = new Thickness(9, 7, 9, 7),
            Child = excerpt,
        };

        var errorText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = null,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(errorText, "DanmakuModerationError");

        var cancelButton = new Button
        {
            Content = DanmakuLocale.ModerationDialogCancel(lang),
            FontSize = 11.5,
            Padding = new Thickness(12, 3, 12, 3),
            MinHeight = 30,
            BorderThickness = new Thickness(1),
            BorderBrush = _theme.LineBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = _theme.TextBrush,
            CornerRadius = _theme.SmallRadius(),
        };
        var submitButton = new Button
        {
            Content = DanmakuLocale.ModerationDialogConfirm(lang),
            FontSize = 11.5,
            Padding = new Thickness(12, 3, 12, 3),
            MinHeight = 30,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(DangerInk),
            Foreground = new SolidColorBrush(_theme.IsHighContrast ? _theme.AccentLabelColor : Colors.White),
            CornerRadius = _theme.SmallRadius(),
        };
        AutomationProperties.SetAutomationId(cancelButton, "DanmakuModerationCancel");
        AutomationProperties.SetAutomationId(submitButton, "DanmakuModerationSubmit");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(submitButton);

        string title = target.Kind == DanmakuModerationTargetKind.WordReview
            ? DanmakuLocale.ModerationDialogReviewTitle(lang)
            : DanmakuLocale.ModerationDialogMessageTitle(lang);

        var panel = new StackPanel { Spacing = 8, Width = 314 };
        panel.Children.Add(excerptBox);
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = DanmakuLocale.ModerationDialogDuration(lang),
            FontSize = 11,
            Foreground = _theme.MutedBrush,
        });
        panel.Children.Add(presetGrid);
        panel.Children.Add(new TextBlock
        {
            Text = DanmakuLocale.ModerationDialogCustom(lang),
            FontSize = 11,
            Foreground = _theme.MutedBrush,
            Margin = new Thickness(0, 2, 0, 0),
        });
        panel.Children.Add(customGrid);
        panel.Children.Add(errorText);
        panel.Children.Add(buttons);

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = panel,
        };

        bool submitting = false;
        bool finished = false;

        void ShowError(string message)
        {
            errorText.Text = message;
            errorText.Foreground = new SolidColorBrush(DangerInk);
            errorText.Visibility = Visibility.Visible;
        }

        string ChosenToken()
        {
            foreach ((string token, RadioButton radio) in radios)
            {
                if (radio.IsChecked == true)
                    return token;
            }
            if (hoursRadio.IsChecked == true)
                return DanmakuMuteDuration.Hours(ReadNumber(hoursBox, 24, DanmakuMuteDuration.MinimumHours,
                    DanmakuMuteDuration.MaximumHours));
            if (daysRadio.IsChecked == true)
                return DanmakuMuteDuration.Days(ReadNumber(daysBox, 3, DanmakuMuteDuration.MinimumDays,
                    DanmakuMuteDuration.MaximumDays));
            return string.Empty;
        }

        cancelButton.Click += (_, _) =>
        {
            finished = true;
            IsOpen = false;
            try
            {
                flyout.Hide();
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            completion.TrySetResult(new DanmakuModerationOutcome(false, string.Empty, string.Empty));
        };

        submitButton.Click += async (_, _) =>
        {
            if (submitting || finished || cancel.IsCancellationRequested || !_actions.CanModerate)
                return;
            string token = ChosenToken();
            if (!DanmakuMuteDuration.IsValidToken(token))
            {
                ShowError(DanmakuLocale.ModerationDialogBadDuration(lang));
                return;
            }

            submitting = true;
            submitButton.IsEnabled = false;
            cancelButton.IsEnabled = false;
            string idleLabel = DanmakuLocale.ModerationDialogConfirm(lang);
            submitButton.Content = DanmakuLocale.ModerationDialogSubmitting(lang);
            errorText.Visibility = Visibility.Collapsed;
            try
            {
                DanmakuModerationOutcome outcome;
                if (target.Kind == DanmakuModerationTargetKind.WordReview)
                {
                    DanmakuWordDecisionResult decision =
                        await _actions.DecideWordReviewAsync(target.MessageId, "ban", token, cancel).ConfigureAwait(true);
                    outcome = decision.Ok
                        ? new DanmakuModerationOutcome(true, token, DescribeDecision(decision, token, lang))
                        : new DanmakuModerationOutcome(false, token, decision.Detail);
                }
                else
                {
                    DanmakuMuteActionResult mute =
                        await _actions.MuteMessageAsync(target.MessageId, token, cancel).ConfigureAwait(true);
                    outcome = mute.Ok
                        ? new DanmakuModerationOutcome(true, token, DanmakuMuteDuration.Label(lang, token))
                        : new DanmakuModerationOutcome(false, token, mute.Detail);
                }

                if (outcome.Ok)
                {
                    finished = true;
                    IsOpen = false;
                    try
                    {
                        flyout.Hide();
                    }
                    catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
                    {
                        _ = error;
                    }
                    completion.TrySetResult(outcome);
                    return;
                }
                ShowError(outcome.Detail);
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException
                                              or System.Runtime.InteropServices.COMException)
            {
                _log.Warn($"禁言弹窗请求失败（{error.GetType().Name}）：{error.Message}");
                ShowError(error is OperationCanceledException
                    ? DanmakuLocale.ModerationDialogCanceled(lang)
                    : DanmakuLocale.ModerationDialogRequestFailed(lang));
            }
            finally
            {
                submitting = false;
                submitButton.Content = idleLabel;
                submitButton.IsEnabled = true;
                cancelButton.IsEnabled = true;
            }
        };

        void Closed()
        {
            if (!ReferenceEquals(_activeFlyout, flyout)) return;
            _activeFlyout = null;
            IsOpen = false;
            if (finished)
                return;
            finished = true;
            completion.TrySetResult(new DanmakuModerationOutcome(false, string.Empty, string.Empty));
        }
        flyout.Closed += (_, _) => Closed();

        try
        {
            IsOpen = true;
            _activeFlyout = flyout;
            flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
            _log.Info($"禁言弹窗已打开：{target.Kind} · {target.MessageId}");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _activeFlyout = null;
            IsOpen = false;
            finished = true;
            completion.TrySetResult(new DanmakuModerationOutcome(false, string.Empty,
                DanmakuLocale.ModerationDialogOpenFailed(lang)));
            _log.Warn($"禁言弹窗打开失败（{error.GetType().Name}）：{error.Message}");
        }

        return await completion.Task.ConfigureAwait(true);
    }

    /// <summary>警示色：深色用站点管理红 <c>#ff687f</c>，浅色压暗到 <c>#c9263f</c>，高对比度跟随系统。</summary>
    private Color DangerInk =>
        _theme.IsHighContrast ? _theme.TextColor : _theme.IsDark
            ? DanmakuColors.Moderation.Accent
            : Color.FromArgb(255, 0xC9, 0x26, 0x3F);

    /// <summary>NumberBox 的数值可能是 NaN（玩家清空了输入框），一律夹到合法整数区间。</summary>
    private static int ReadNumber(NumberBox box, int fallback, int minimum, int maximum)
    {
        double value = box.Value;
        if (double.IsNaN(value) || double.IsInfinity(value))
            return fallback;
        return (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), minimum, maximum);
    }

    /// <summary>
    /// 人工复核封禁的回执文案：禁言成功就报时长；<c>sanction.muted:false</c> 时按服务端给的原因说清楚
    /// （保护账号 / 已在禁言中 / 拿不到对象三种，绝不糊成一句「已封禁」）。
    /// </summary>
    private static string DescribeDecision(DanmakuWordDecisionResult result, string chosen, string? lang)
    {
        if (!result.Muted)
        {
            return result.Note switch
            {
                "protected_sender" => DanmakuLocale.ModerationDialogProtected(lang),
                "already_muted" => DanmakuLocale.ModerationDialogAlreadyMuted(lang),
                _ => DanmakuLocale.ModerationDialogNoSubject(lang),
            };
        }
        if (result.Permanent || string.Equals(result.Duration, "permanent", StringComparison.Ordinal))
            return DanmakuLocale.ModerationDialogDonePermanent(lang);
        string span = DanmakuMuteDuration.Label(lang, result.Duration.Length > 0 ? result.Duration : chosen);
        return DanmakuLocale.ModerationDialogDone(lang, span);
    }
}
