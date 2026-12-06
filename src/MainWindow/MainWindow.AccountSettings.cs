using System.Net.Http;
using System.Text.Json;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async void AccountPreferencesLoadRequested(object? sender, EventArgs args)
    {
        if (_account is null) return;
        long accountUid = _account.Uid;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceLoading"));
        try
        {
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (_closed || _account?.Uid != accountUid) return;
            // RankTags = 账号**拥有**的（用于设置页列可选），装备的那几个单独记；
            // null 表示站点自动档 —— 别拿它去覆盖装备列表，否则界面会把全部称号都挂上。
            _account = _account with { RankTags = result.RankTags };
            _wornRankTags = result.Preferences.RankTags;
            UpdateAccountDisplay();
            PreferencesPane.SetAccountPreferences(result);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException or LauncherAuthorizationUnavailableException)
        {
            if (!_closed) PreferencesPane.SetAccountPreferences(null, _text.Get("accountPreferenceUnavailable"));
        }
    }

    private async void AccountPreferencesSaveRequested(object? sender, LauncherAccountPreferenceSelection selection)
    {
        if (_closed || _account is null) return;
        long accountUid = _account.Uid;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceSaving"));
        try
        {
            var saved = await LauncherAccountClient.SavePreferencesAsync(selection.Color, selection.RankTags, CancellationToken.None);
            if (_closed || _account?.Uid != accountUid) return;
            _account = _account with
            {
                DanmakuStyle = saved.DanmakuStyle,
                RankTags = _account.RankTags,
            };
            _wornRankTags = saved.Preferences.RankTags;
            UpdateAccountDisplay();
            ApplyAppearance();
            PreferencesPane.SetAccountDanmakuStyle(saved.DanmakuStyle);
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (!_closed && _account?.Uid == accountUid) PreferencesPane.SetAccountPreferences(result, _text.Get("accountPreferenceSaved"));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException or LauncherAuthorizationUnavailableException)
        {
            if (!_closed) PreferencesPane.SetAccountPreferencesSaving(false, _text.Get("accountPreferenceSaveFailed"));
        }
    }

    private void AccountPreferencesSignedOut()
    {
        _ = LauncherAccountClient.RevokeAsync();
    }
}
