using System.Net.Http;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherRankBadgeData[] _nicknameRankBadges = [];
    private DateTimeOffset _nextRankStyleRefresh;

    private async Task RefreshRankStylesAsync()
    {
        if (_closed || LauncherOnlineStatus.ManualOffline || DateTimeOffset.UtcNow < _nextRankStyleRefresh) return;
        _nextRankStyleRefresh = DateTimeOffset.UtcNow.AddMinutes(10);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, LauncherOnlineStatus.NetworkToken);
            var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(OnlineOperation.Guard(handler))
            {
                Timeout = TimeSpan.FromSeconds(6),
                MaxResponseContentBufferSize = LauncherRankStyles.MaxBytes,
            };
            using var response = await client.GetAsync("https://vi.ramirinko.top/api/launcher/rank-styles", cancel.Token);
            if (!response.IsSuccessStatusCode || _closed || cancel.IsCancellationRequested) return;
            var data = await response.Content.ReadAsByteArrayAsync(cancel.Token);
            if (!LauncherRankStyles.TryApply(data)) return;
            _nextRankStyleRefresh = DateTimeOffset.UtcNow.AddHours(3);
            RefreshNicknameRankBadges();
            PreferencesPane.RefreshRankStyles();
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            // The built-in palette and the last complete validated style set remain available.
        }
    }

    /// <summary>
    /// 账号**当前装备**的称号（站点 preferences.rankTags）。
    /// null = 站点自动档，显示管理身份、创作者与共创。
    /// 而不是把账号拥有的全部称号一股脑摆出来。
    /// </summary>
    private string[]? _wornRankTags;

    /// <summary>
    /// 该显示哪几个称号：装备了就显示装备的那几个（可能是空 = 一个都不挂），
    /// 自动档则只显示默认身份。
    /// </summary>
    private string[] WornRankTagsOfAccount()
    {
        string[] granted = _account?.RankTags ?? [];
        if (_wornRankTags is { } worn)
            return worn.Intersect(granted, StringComparer.Ordinal).ToArray();
        var auto = new List<string>(3);
        // 站点 parseItem 只认一个 staff 角色，优先级 owner > admin > moderator。
        foreach (string staff in new[] { "owner", "admin", "moderator" })
        {
            if (granted.Contains(staff, StringComparer.Ordinal))
            {
                auto.Add(staff);
                break;
            }
        }
        // Owner may select all public badges. That choice does not make the account a creator.
        if (!granted.Contains("owner", StringComparer.Ordinal) && granted.Contains("creator", StringComparer.Ordinal))
            auto.Add("creator");
        if (granted.Contains("sponsor", StringComparer.Ordinal))
            auto.Add("sponsor");
        return [.. auto];
    }
    private bool RefreshNicknameRankBadges()
    {
        bool follow = _account is { Uid: > 0 } account &&
            SponsorBadgePreference.Read(_pluginHost?.SettingsFor(PluginStartupPolicy.DanmakuId), account.Uid);
        var badges = LauncherRankBadgeData.Create(WornRankTagsOfAccount(), _text.Get,
            SponsorBadgePreference.Color(follow, _account?.DanmakuStyle?.Id),
            _highContrast, _reduceMotion, _text.Language);
        if (_nicknameRankBadges.SequenceEqual(badges)) return false;

        _nicknameRankBadges = badges;
        GreetingIdentity.SetBadges(badges, (Brush)Root.Resources["MutedBrush"]);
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

// The outer button sizes to its content. Fit against the incoming constraint,
// never the previous ActualWidth, so a hidden badge cannot keep itself hidden.
public sealed class HomeAccountIdentityRow : Panel
{
    private const double Gap = 5;
    private int _total, _shown;
    private double _trailingWidth;

    internal void SetBadges(LauncherRankBadgeData[] badges, Brush muted)
    {
        // The first child is the permanent nickname. Measure at most two real
        // badges and the possible overflow labels using their actual UI fonts.
        while (Children.Count > 1) Children.RemoveAt(Children.Count - 1);
        _total = badges.Length;
        foreach (var data in badges.Take(2))
            Children.Add(new LauncherRankBadge { DataContext = data });
        for (int shown = 0; shown <= 2 && shown < _total; shown++)
        {
            var more = new TextBlock
            {
                Text = $"+{_total - shown}", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = muted, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(more, AccessibilityView.Raw);
            Children.Add(more);
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var unconstrained = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (var child in Children) child.Measure(unconstrained);
        double width = availableSize.Width;
        double reserved = Math.Min(Children[0].DesiredSize.Width, Math.Max(84, width * .55));
        _shown = Math.Min(2, _total);
        for (; _shown >= 0; _shown--)
        {
            _trailingWidth = 0;
            for (int i = 1; i < Children.Count; i++)
                if (Include(i)) _trailingWidth += Gap + Math.Ceiling(Children[i].DesiredSize.Width);
            if (_trailingWidth + (_shown == 0 ? Math.Min(42, reserved) : reserved) <= width) break;
        }
        if (_shown < 0) _trailingWidth = 0;
        Children[0].Measure(new Size(Math.Max(0, width - _trailingWidth), availableSize.Height));
        return new Size(Math.Min(width, Children[0].DesiredSize.Width + _trailingWidth),
            Children.Max(child => child.DesiredSize.Height));
    }

    private bool Include(int index) => _shown >= 0 && (index <= _shown ||
        (_total > _shown && index == 1 + Math.Min(_total, 2) + _shown));

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        double x = Math.Max(0, finalSize.Width - _trailingWidth);
        Children[0].Arrange(new Rect(0, 0, x, finalSize.Height));
        for (int i = 1; i < Children.Count; i++)
        {
            var child = Children[i];
            if (!Include(i))
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            x += Gap;
            double width = Math.Ceiling(child.DesiredSize.Width);
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
