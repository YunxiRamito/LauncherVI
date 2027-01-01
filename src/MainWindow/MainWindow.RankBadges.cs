using LauncherVI.Plugins;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherRankBadgeData[] _nicknameRankBadges = [];
    private readonly AccountRankStyles _rankStyles = new();

    private async Task RefreshRankStylesAsync()
    {
        if (_closed || _network.ManualOffline ||
            !await _rankStyles.RefreshAsync(() => _network.PublicClient, _modules.Account.Token, _network.NetworkToken) ||
            _closed) return;
        RefreshNicknameRankBadges();
        PreferencesPane.RefreshRankStyles();
    }

    /// <summary>
    /// 账号**当前装备**的称号（站点 preferences.rankTags）。
    /// null = 站点自动档，显示管理身份、创作者与共创。
    /// 而不是把账号拥有的全部称号一股脑摆出来。
    /// </summary>
    private string[]? _wornRankTags => _identity.WornRankTags;

    private bool RefreshNicknameRankBadges()
    {
        bool follow = _account is { Uid: > 0 } account &&
            SponsorBadgePreference.Read(_pluginHost?.SettingsFor(PluginStartupPolicy.DanmakuId), account.Uid);
        var badges = LauncherRankBadgeData.Create(AccountRankStyles.Worn(_account?.RankTags ?? [], _wornRankTags), _text.Get,
            SponsorBadgePreference.Color(follow, _account?.DanmakuStyle?.Id),
            _highContrast, _reduceMotion, _text.Language);
        if (_nicknameRankBadges.SequenceEqual(badges)) return false;

        _nicknameRankBadges = badges;
        GreetingRankBadge.DataContext = badges.FirstOrDefault();
        FitGreetingBadge();
        PreferencesPane.SetWornRankBadges(badges);
        UpdateAccountIdentityDescription(_account?.Nickname);
        return true;
    }

    private void UpdateAccountIdentityDescription(string? nickname)
    {
        var description = string.Join(" · ", _nicknameRankBadges.Select(b => b.Label).Prepend(nickname)
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        RefreshAvatarAvailability();
        AutomationProperties.SetName(GreetingIdentity, description);
        string menu = _text.Get("accountMenu");
        AutomationProperties.SetName(GreetingAvatarButton, description.Length == 0 ? menu : $"{menu} · {description}");
    }
}
