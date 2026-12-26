using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// 账号弹幕偏好（颜色 + 身份标签）多久以内不重复问服务器。
    ///
    /// 这份数据和弹幕插件改的是同一份（<c>/api/launcher/preferences</c> 的 <c>color</c> / <c>rankTags</c>），
    /// 所以两边都不能长期攥着自己那份：设置页开着时用短 TTL（玩家就在眼前，改完要立刻看见），
    /// 关着时用长 TTL（只为了让账号色块 / 昵称徽章跟上插件里的改动，省请求）。
    /// </summary>
    private const int AccountPreferencesOpenTtlSeconds = 10;
    private const int AccountPreferencesIdleTtlSeconds = 120;

    private DateTimeOffset _accountPreferencesFetchedAt = DateTimeOffset.MinValue;
    private bool _accountPreferencesRefreshing;
    private bool _accountPreferencesRefreshQueued;

    private async void AccountPreferencesLoadRequested(object? sender, EventArgs args)
    {
        if (_account is null || LauncherOnlineStatus.AccountsDisabled)
        {
            PreferencesPane.SetAccountPreferences(null);
            return;
        }
        long accountUid = _account.Uid;
        var session = LauncherAccountClient.CurrentSession;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceLoading"));
        try
        {
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (_closed || _account?.Uid != accountUid || !session.SameLogin(LauncherAccountClient.CurrentSession)) return;
            _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
            ApplyAccountPreferences(result, pushToPane: true);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or LauncherAuthorizationUnavailableException
                                          or OperationCanceledException or TimeoutException)
        {
            if (!_closed && session.SameLogin(LauncherAccountClient.CurrentSession))
                PreferencesPane.SetAccountPreferences(null, _text.Get("accountPreferenceUnavailable"));
        }
        catch (Exception error)
        {
            LauncherLog.Write("account", $"加载账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
            if (!_closed && session.SameLogin(LauncherAccountClient.CurrentSession))
                PreferencesPane.SetAccountPreferences(null, _text.Get("accountPreferenceUnavailable"));
        }
    }

    private async void AccountPreferencesSaveRequested(object? sender, LauncherAccountPreferenceSelection selection)
    {
        if (_closed || LauncherOnlineStatus.AccountsDisabled || _account is null) return;
        long accountUid = _account.Uid;
        var session = LauncherAccountClient.CurrentSession;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceSaving"));
        try
        {
            var saved = await LauncherAccountClient.SavePreferencesAsync(selection.Color, selection.RankTags, CancellationToken.None);
            if (_closed || _account?.Uid != accountUid || !session.SameLogin(LauncherAccountClient.CurrentSession)) return;
            _account = _account with
            {
                DanmakuStyle = saved.DanmakuStyle,
                RankTags = _account.RankTags,
            };
            _wornRankTags = saved.Preferences.RankTags;
            // 账号换了身份 / 颜色：插件订阅的 IPluginAccount.Changed 在这一次里通知出去，
            // 插件会作废它自己的偏好缓存并按新值重读（谁改都一样，只有一个真相源）。
            UpdateAccountDisplay();
            ApplyAppearance();
            PreferencesPane.SetAccountDanmakuStyle(saved.DanmakuStyle);

            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (!_closed && _account?.Uid == accountUid && session.SameLogin(LauncherAccountClient.CurrentSession))
            {
                _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
                ApplyAccountPreferences(result, pushToPane: true, _text.Get("accountPreferenceSaved"));
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or LauncherAuthorizationUnavailableException
                                          or OperationCanceledException or TimeoutException)
        {
            if (!_closed && session.SameLogin(LauncherAccountClient.CurrentSession))
                PreferencesPane.SetAccountPreferencesSaving(false, _text.Get("accountPreferenceSaveFailed"));
        }
        catch (Exception error)
        {
            LauncherLog.Write("account", $"保存账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
            if (!_closed && session.SameLogin(LauncherAccountClient.CurrentSession))
                PreferencesPane.SetAccountPreferencesSaving(false, _text.Get("accountPreferenceSaveFailed"));
        }
    }

    /// <summary>
    /// 重新读一份账号弹幕偏好：设置面板刚打开时强制读一次，其余按 TTL 到点才读。
    ///
    /// <para>失败<b>静默</b>：这是后台对齐，界面上留着上一次的值就够；玩家主动打开账号页那条路径
    /// （<see cref="AccountPreferencesLoadRequested"/>）才会把"读取失败"写进状态行。</para>
    /// </summary>
    private async void RefreshAccountPreferences(bool force)
    {
        if (_closed || LauncherOnlineStatus.AccountsDisabled || LauncherOnlineStatus.ManualOffline || _account is null || !LauncherAccountClient.CanEditPreferences)
            return;
        if (_accountPreferencesRefreshing)
        {
            // A swatch or badge save may finish while the previous GET is still in flight.
            _accountPreferencesRefreshQueued |= force;
            return;
        }

        int ttlSeconds = PreferencesPane.IsOpen ? AccountPreferencesOpenTtlSeconds : AccountPreferencesIdleTtlSeconds;
        if (!force && DateTimeOffset.UtcNow - _accountPreferencesFetchedAt < TimeSpan.FromSeconds(ttlSeconds))
            return;

        long uid = _account.Uid;
        var session = LauncherAccountClient.CurrentSession;
        _accountPreferencesRefreshing = true;
        try
        {
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (_closed || LauncherOnlineStatus.AccountsDisabled || _account?.Uid != uid || _accountPreferencesRefreshQueued ||
                !session.SameLogin(LauncherAccountClient.CurrentSession)) return;
            _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
            // 玩家手上还有没保存的选择时，控件归他，别被一次外部刷新悄悄改回去。
            ApplyAccountPreferences(result, pushToPane: !PreferencesPane.AccountPreferencesDirty);
        }
        catch (OperationCanceledException)
        {
            // 关窗口 / 取消：什么都不用做。
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // 后台偏好同步收到 401：走统一静默续期 / 过期退登对账，避免界面长期假装在线。
            if (!_closed && session.Token is { } failedToken && ReferenceEquals(session, LauncherAccountClient.CurrentSession))
                _ = HandlePluginAuthRejectedAsync(failedToken, _lifetime.Token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or LauncherAuthorizationUnavailableException
                                          or InvalidOperationException)
        {
            // 后台对齐失败不发提示：下一次到点会再试。
        }
        catch (Exception error)
        {
            // 这是"顺手对齐"不是主流程：任何意外都不许把启动器带走，只记一行日志。
            LauncherLog.Write("account", $"后台刷新账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
        }
        finally
        {
            _accountPreferencesRefreshing = false;
            if (_accountPreferencesRefreshQueued)
            {
                _accountPreferencesRefreshQueued = false;
                RefreshAccountPreferences(force: true);
            }
        }
    }

    /// <summary>
    /// 把一份偏好落到界面：账号样式（色块 / 账号主题色）、昵称旁的徽章、设置页的控件。
    /// <paramref name="pushToPane"/> 为假时只更新主窗口，不动玩家正在编辑的那张卡。
    /// </summary>
    private void ApplyAccountPreferences(LauncherAccountPreferencesResponse result, bool pushToPane, string? status = null)
    {
        if (_account is null) return;

        // RankTags = 账号**拥有**的（用于设置页列可选）；装备的那几个单独记在 _wornRankTags。
        // null 表示站点自动档 —— 别拿它去覆盖装备列表，否则界面会把全部称号都挂上。
        LauncherDanmakuStyle? style = LauncherAccountClient.StyleFromPreferences(result);
        bool styleChanged = style is not null && !Equals(style, _account.DanmakuStyle);
        _account = _account with
        {
            RankTags = result.RankTags,
            DanmakuStyle = style ?? _account.DanmakuStyle,
        };
        _wornRankTags = result.Preferences.RankTags;
        RefreshNicknameRankBadges();
        PreferencesPane.SetAccountDanmakuStyle(_account.DanmakuStyle);
        if (styleChanged)
            ApplyAppearance();
        if (pushToPane)
            PreferencesPane.SetAccountPreferences(result, status);
    }
}
