using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherRankBadgeData[] _nicknameRankBadges = [];

    /// <summary>
    /// 账号**当前装备**的称号（站点 preferences.rankTags）。
    /// null = 站点那个"自动"档：这时只该显示 staff + sponsor 两个，
    /// 而不是把账号拥有的全部称号一股脑摆出来。
    /// </summary>
    private string[]? _wornRankTags;

    /// <summary>
    /// 该显示哪几个称号：装备了就显示装备的那几个（可能是空 = 一个都不挂），
    /// 自动档则按站点的规则只给「staff + sponsor」，绝不把拥有的全列出来。
    /// </summary>
    private string[] WornRankTagsOfAccount()
    {
        if (_wornRankTags is { } worn)
            return worn;
        string[] granted = _account?.RankTags ?? [];
        var auto = new List<string>(2);
        // 站点 parseItem 只认一个 staff 角色，优先级 owner > admin > moderator。
        foreach (string staff in new[] { "owner", "admin", "moderator" })
        {
            if (granted.Contains(staff, StringComparer.Ordinal))
            {
                auto.Add(staff);
                break;
            }
        }
        if (granted.Contains("sponsor", StringComparer.Ordinal))
            auto.Add("sponsor");
        return [.. auto];
    }
    private bool RefreshNicknameRankBadges()
    {
        string[] ranks = RankIds.Where(id => WornRankTagsOfAccount().Contains(id, StringComparer.Ordinal)).ToArray();
        var badges = LauncherRankBadgeData.Create(ranks, _text.Get, _account?.DanmakuStyle?.Id, _highContrast, _reduceMotion);
        if (_nicknameRankBadges.SequenceEqual(badges)) return false;

        _nicknameRankBadges = badges;
        NicknameBadgesPanel.ItemsSource = badges;
        NicknameBadgesPanel.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreferencesPane.SetWornRankBadges(badges);
        FitNicknameColumn(GreetingPanel.ActualWidth);
        return true;
    }

    private void GreetingPanel_SizeChanged(object sender, SizeChangedEventArgs args) => FitNicknameColumn(args.NewSize.Width);

    private void FitNicknameColumn(double availableWidth)
    {
        if (availableWidth <= 0) return;

        bool compact = availableWidth < 330;
        bool hasBadges = _nicknameRankBadges.Length > 0;
        // Keep long runs of badges from raising the whole greeting into the hero area.
        double unit = _text.Language == "en" ? 90 : 42;
        double badgeRoom = Math.Min(3, _nicknameRankBadges.Length) * unit;
        bool stack = hasBadges && availableWidth < 166 + badgeRoom;
        GreetingText.FontSize = compact ? 31 : 36;
        NicknameText.FontSize = compact ? 37 : 44;

        // Leave room for at least a full badge next to the name. At very
        // narrow widths, wrap the whole group to the next line instead.
        Grid.SetColumnSpan(NicknameText, !hasBadges || stack ? 2 : 1);
        Grid.SetRow(NicknameBadgesPanel, stack ? 1 : 0);
        Grid.SetColumn(NicknameBadgesPanel, stack ? 0 : 1);
        Grid.SetColumnSpan(NicknameBadgesPanel, stack ? 2 : 1);
        var max = hasBadges && !stack
            ? availableWidth - badgeRoom - GreetingIdentity.ColumnSpacing
            : double.PositiveInfinity;
        if (NicknameColumn.MaxWidth != max) NicknameColumn.MaxWidth = max;
    }
}
