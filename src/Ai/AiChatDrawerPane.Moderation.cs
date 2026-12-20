using System.Globalization;
using LauncherVI.Ai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

internal static class AiModerationNotice
{
    internal static string? Restriction(AiQuotaStatus? quota, Func<string, string, string> t)
    {
        if (quota is null) return null;
        string? title = quota switch
        {
            { ErrorCode: "ai_machine_banned" } => t("aiMachineBan", "此设备无法使用官方 AI"),
            { ErrorCode: "ai_ip_banned" } => t("aiIpBan", "此 IP 无法使用官方 AI"),
            { ErrorCode: "ai_abuse_banned" } => t("aiAccountBan", "此账号无法使用官方 AI"),
            { Silenced: true } => t("aiQuotaSilencedTitle", "官方 AI 已禁言"),
            { Banned: true } => t("aiQuotaBannedTitle", "官方 AI 已暂时停用"),
            _ => null
        };
        string? end = quota.Silenced ? quota.SilencedUntil : quota.BannedUntil;
        if (title is null || !DateTimeOffset.TryParse(end, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var until))
            return title;

        var local = until.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        return title + " · " + string.Format(CultureInfo.CurrentCulture, t("aiUntil", "{0} 恢复"), local);
    }
}

public sealed partial class AiChatDrawerPane
{
    private int? _warningDays;
    private string? _dismissedRestriction;
    private Storyboard? _moderationFade;

    private void ModerationCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _dismissedRestriction = OfficialPaused ? IpDisabledHint : AiModerationNotice.Restriction(_lastQuota, T);
        _warningDays = null;
        SetModerationStrip(null);
        DeferFocus(InputBox.IsEnabled ? InputBox : OpenSettingsButton);
    }

    private void ClearModerationWarning()
    {
        if (_warningDays is null) return;
        _warningDays = null;
        SetModerationStrip(null);
    }

    private void ResetModeration()
    {
        _warningDays = null;
        _dismissedRestriction = null;
        SetModerationStrip(null, immediate: true);
    }

    private void UpdateModerationStrip(string? restriction)
    {
        if (restriction != _dismissedRestriction) _dismissedRestriction = null;
        if (restriction is not null) _warningDays = null;
        string? warning = _warningDays is int days
            ? string.Format(CultureInfo.CurrentCulture, T("aiWarningText", "使用警告 · 再次违规将禁言 {0} 天"), days)
            : null;
        SetModerationStrip(restriction == _dismissedRestriction ? warning : restriction, warning is not null);
    }

    private void SetModerationStrip(string? text, bool warning = false, bool immediate = false)
    {
        bool show = text is not null;
        if (!immediate && ModerationCloseButton.IsTabStop == show && (!show || ModerationText.Text == text)) return;
        double start = ModerationStrip.Visibility == Visibility.Visible ? ModerationStrip.Opacity : 0;
        _moderationFade?.Stop();
        _moderationFade = null;
        ModerationCloseButton.IsTabStop = show;
        ModerationStrip.IsHitTestVisible = show;
        if (show)
        {
            ModerationWarningIcon.Visibility = warning ? Visibility.Visible : Visibility.Collapsed;
            ModerationLockIcon.Visibility = warning ? Visibility.Collapsed : Visibility.Visible;
            ModerationStrip.Visibility = Visibility.Visible;
            ModerationText.Text = text!;
        }
        void Finish()
        {
            ModerationStrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            ModerationStrip.Opacity = 1;
            if (!show) ModerationText.Text = string.Empty;
        }
        if (immediate || _reduceMotion || !_isOpen)
        {
            Finish();
            return;
        }
        var fade = new DoubleAnimation
        {
            From = show ? Math.Min(start, .4) : start,
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 160 : 110),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fade, ModerationStrip);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            if (_moderationFade != storyboard) return;
            _moderationFade = null;
            storyboard.Stop();
            Finish();
        };
        _moderationFade = storyboard;
        storyboard.Begin();
    }
}
