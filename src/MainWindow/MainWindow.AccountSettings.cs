namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly AccountPreferences _preferences;

    private void AccountPreferencesLoadRequested(object? sender, EventArgs args)
    {
        if (_identity.DisplayedUid(_account) == null || _preferences.AccountsDisabled)
        {
            PreferencesPane.SetAccountPreferences(null);
            return;
        }
        RequestPreferences(null, background: false);
    }

    private void AccountPreferencesSaveRequested(object? sender, LauncherAccountPreferenceSelection selection) =>
        RequestPreferences(selection, background: false);

    private void RefreshAccountPreferences(bool force) => RequestPreferences(null, background: true, force);

    private void RequestPreferences(LauncherAccountPreferenceSelection? selection, bool background, bool force = false)
    {
        if (_closed || _identity.DisplayedUid(_account) is not { } uid) return;
        var login = _identity.LoginIdentity;
        _ = _modules.Account.RunAsync("account.preferences.request", () => _preferences.RequestAsync(
            selection, background, force, PreferencesPane.IsOpen,
            () => !_closed && _identity.DisplayedUid(_account) == uid,
            () => PreferencesPane.SetAccountPreferencesSaving(true,
                _text.Get(selection is null ? "accountPreferenceLoading" : "accountPreferenceSaving")),
            saved =>
            {
                if (_identity.ApplyPreferences(login, saved.DanmakuStyle, saved.Preferences.RankTags))
                    UpdateAccountDisplay();
            },
            result => ApplyAccountPreferences(login, result, !background || !PreferencesPane.AccountPreferencesDirty,
                selection is null ? null : _text.Get("accountPreferenceSaved")),
            failure =>
            {
                string? status = failure switch
                {
                    AccountPreferences.Failure.Load => _text.Get("accountPreferenceUnavailable"),
                    AccountPreferences.Failure.Save => _text.Get("accountPreferenceSaveFailed"),
                    _ => null,
                };
                if (selection is null) PreferencesPane.SetAccountPreferences(null, status);
                else PreferencesPane.SetAccountPreferencesSaving(false, status);
            },
            failed => _modules.Account.RunAsync("account.preferences.renew", () => HandlePluginAuthRejectedAsync(failed, _modules.Account.Token)),
            () => RefreshAccountPreferences(force: true), _modules.Account.Token));
    }

    /// <summary>
    /// 把一份偏好落到界面：弹幕样式、昵称旁的徽章、设置页的控件。
    /// <paramref name="pushToPane"/> 为假时只更新主窗口，不动玩家正在编辑的那张卡。
    /// </summary>
    private void ApplyAccountPreferences(object login, LauncherAccountPreferencesResponse result, bool pushToPane, string? status = null)
    {
        if (!_identity.ApplyPreferences(login, LauncherAccountClient.StyleFromPreferences(result),
            result.Preferences.RankTags, result.RankTags)) return;
        RefreshNicknameRankBadges();
        RefreshDanmakuBrushes();
        PreferencesPane.SetAccountDanmakuStyle(_account?.DanmakuStyle);
        if (pushToPane)
            PreferencesPane.SetAccountPreferences(result, status);
    }
}
