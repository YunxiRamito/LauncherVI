using LauncherVI.Engine;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly WindowAccount _identity;
    private readonly SignInFlow _signIn;
    private readonly PersonalCenter _personalCenter;
    private readonly AccountAvatar _avatar = new();
    private byte[]? _accountAvatarPng;
    private ImageSource? _greetingAvatarSource;
    private (int Greeting, int Details) _accountAvatarSampleSize;
    private readonly AccountRenewal _renewal;
    private readonly ModuleEvent<long?> _accountChanged = new();
    private LauncherAccount? _rememberedAccount => _identity.Remembered;

    private void AccountActionRequested(object? sender, EventArgs args) =>
        _ = _modules.Account.RunAsync("account.action", AccountActionAsync);

    private async Task AccountActionAsync()
    {
        if (_closed)
            return;
        if (_signIn.Busy)
        {
            await _signIn.CancelAsync();
            return;
        }
        if (_account is not null)
        {
            // Explicit sign-out only. A redraw or expired token must never revoke a later login.
            var previous = _account.Uid;
            var expected = _identity.Active;
            _identity.Clear();
            if (expected != null)
                _ = _modules.Account.RunAsync("account.revoke", () => _signIn.SignOutAsync(expected));
            _accountAvatar = null;
            _greetingAvatarSource = null;
            _accountAvatarPng = null;
            _accountAvatarSampleSize = default;
            _accountStatus = null;
            PublishAccountTransition(previous, signedOut: true);
            return;
        }

        await SignInAccountAsync(_modules.Account.Token);
    }

    private async Task SignInAccountAsync(CancellationToken lifetime)
    {
        if (_closed || _signIn.Busy || _account is not null || lifetime.IsCancellationRequested) return;
        var dispatcher = DispatcherQueue;
        var callback = new LauncherSignInCallback(_text.Language, _text.Get("accountReturn"),
            _text.Get("accountDenied"), _text.Get("accountUnavailable"));
        try
        {
            await _signIn.RunAsync(callback, lifetime, work => dispatcher.TryEnqueue(() => work()),
                () => SetSignInStatus("accountConnecting"), () =>
                {
                    SetSignInStatus("accountWaiting");
                    PreferencesPane.SetAuthorizationPageReady(true);
                    RequestAuthorizationPage();
                }, ShowSignedInAccountAsync, failure =>
                {
                    _accountStatus = failure?.Status;
                    if (!_closed && failure != null)
                        ShowLauncherNotice(failure.Id, _text.Get("noticeAccount"), _text.Get(failure.Notice));
                }, work => _ = _modules.Account.RunAsync("account.revoke", work));
        }
        finally
        {
            if (!_closed)
            {
                PreferencesPane.SetAuthorizationPageReady(false);
                UpdateAccountDisplay();
            }
        }
    }

    private async Task ShowSignedInAccountAsync(LauncherAccount account, LauncherSessionState.Snapshot session,
        CancellationToken token)
    {
        if (_closed) return;
        PreferencesPane.SetAuthorizationPageReady(false);
        try { ShowFromTray(); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            LauncherLog.Write("account", "登录后无法前置窗口，继续刷新账号资料。");
        }
        if (!await ApplyAccountAsync(account, session, token) || _closed) return;
        var nickname = string.IsNullOrWhiteSpace(account.Nickname) ? account.Username : account.Nickname;
        ShowLauncherNotice("account.welcome", _text.Get("noticeAccount"), string.Format(_text.Get("noticeWelcome"), nickname));
    }

    private void SetSignInStatus(string status)
    {
        if (_closed || _accountStatus == status) return;
        _accountStatus = status;
        UpdateAccountDisplay();
    }

    private void AuthorizationPageRequested(object? sender, EventArgs args) => RequestAuthorizationPage();

    private void RequestAuthorizationPage() =>
        _ = _modules.Account.RunAsync("account.browser", async () =>
        {
            if (await _signIn.OpenAsync() is { } opened)
                SetSignInStatus(opened ? "accountWaiting" : "accountOpenFailed");
        });

    private Task OpenPersonalCenterAsync() => _modules.Account.RunAsync("account.center", async () =>
    {
        var result = await _personalCenter.OpenAsync(_text.Language,
            () => _closed || _exitRequested ? null : _identity.DisplayedUid(_account), _modules.Account.Token);
        if (result == PersonalCenter.Result.Failed)
            ShowLauncherNotice("account.center", _text.Get("noticeAccount"), _text.Get("noticeCenter"));
    });

    private void PublishAccountTransition(long? previous, bool signedOut = false) =>
        AccountTransition.Publish(_modules, previous, _account?.Uid, signedOut,
            () => _network.Clear(OnlineFeature.Account), _infoWindowClient.ResetAccount,
            ApplyAppearance, RenderAccountDisplay, NotifyAccountConsumers);

    private void UpdateAccountDisplay() =>
        AccountTransition.Refresh(_modules, RenderAccountDisplay, NotifyAccountConsumers);

    private void RenderAccountDisplay()
    {
        string? nickname = _account is null ? null : string.IsNullOrWhiteSpace(_account.Nickname)
            ? _text.Get("accountNoNickname") : _account.Nickname;

        _modules.Account.TryRun("account.greeting", () => UpdateAccountGreeting(nickname));
        _modules.Widgets.TryRun("account.danmaku", RefreshDanmakuBrushes);
        _modules.Account.TryRun("account.details", () => UpdateAccountDetails(nickname));
        _modules.Account.TryRun("account.avatar", RequestAccountAvatarResample);
    }

    private void UpdateAccountGreeting(string? nickname)
    {
        var nextName = nickname ?? string.Empty;
        bool nameChanged = NicknameText.Text != nextName;
        NicknameText.Text = nextName;
        bool badgesChanged = RefreshNicknameRankBadges();
        UpdateGreetingProfile(nickname, _account?.Uid);
        bool changed = nameChanged || badgesChanged;
        if (nameChanged) FitGreetingBadge();
        if (nickname is not null && changed && NicknameText.IsLoaded && !_reduceMotion)
            AnimateEntrance(GreetingIdentity, TimeSpan.Zero, fadeFrom: 1);

    }

    private void UpdateAccountDetails(string? nickname)
    {
        string? statusTextOverride = null;
        if (_account is null && _rememberedAccount is { } remembered && _accountStatus == "accountNeedsSignIn")
        {
            string rememberedName = string.IsNullOrWhiteSpace(remembered.Nickname)
                ? remembered.Username
                : remembered.Nickname;
            statusTextOverride = string.Format(
                CultureInfo.CurrentCulture,
                _text.Get("accountNeedsSignInNamed"),
                rememberedName,
                remembered.Uid);
        }

        PreferencesPane.SetAccountDanmakuStyle(_account?.DanmakuStyle);
        PreferencesPane.SetAccountDetails(nickname, _account?.Username, _account?.Uid.ToString(CultureInfo.InvariantCulture),
            _accountAvatar, _signIn.Busy, _identity.CanEdit, _accountStatus, AccountExpiryText(),
            statusTextOverride);

    }

    private void NotifyAccountConsumers() =>
        _accountChanged.Publish(_identity.CanEdit ? _account?.Uid : null);

    private void BindCloudSaves(LauncherRepositoryPane pane)
    {
        pane.SaveLifetime = _modules.Save.Token;
        pane.CaptureCloudSaves = _captureCloud;
        pane.ShowCloudBackup = _infoWindowClient.BeginCloudBackup;
        pane.ReadCloudSavesEnabled = _cloud.Enabled;
        pane.SetCloudSavesEnabled = enabled => _ = _modules.Save.RunAsync("saves.preference",
            () => _cloud.SetAsync(enabled, _modules.Save.Token));
        pane.RefreshCloudSaveAccess();
    }

    private void BindAccountConsumers()
    {
        var multiplayerLogin = _identity.Active?.Login;
        _accountChanged.Subscribe(_modules.GameLaunch, "account.multiplayer", _ =>
        {
            var current = _identity.Active?.Login;
            if (ReferenceEquals(multiplayerLogin, current)) return;
            multiplayerLogin = current;
            _multiplayer.AccountChanged();
        });
        var cloudDispatcher = DispatcherQueue;
        _network.Subscribe(_modules.Save, () => cloudDispatcher.TryEnqueue(() =>
            _modules.Save.TryRun("saves.route", () => _checkCloudDialog?.Invoke())));
        _accountChanged.Subscribe(_modules.Save, "account.saves", _ =>
        {
            _checkCloudDialog?.Invoke();
            PreferencesPane.RefreshCloudSaveAccess();
            if (SavePickerPanel.IsOpen) RefreshPickerCloud();
        });
        _accountChanged.Subscribe(_modules.Plugin, "account.plugins", _ => _pluginHost?.NotifyAccountChanged());
        _accountChanged.Subscribe(_modules.AI, "account.preferences", _ => PreferencesPane.NotifyAccountStateChanged());
        _accountChanged.Subscribe(_modules.AI, "account.ai", uid =>
        {
            AiChatDrawer.NotifyAccountStateChanged(uid);
#if MODULE_FAULT_TESTS
            LauncherLog.Write("probe", "account.ai received");
#endif
        });
    }

    private (int Greeting, int Details) GetAccountAvatarSampleSize()
    {
        // The Viewbox applies UiScale after layout. Convert those DIPs to the monitor's physical pixels.
        double pixelsPerDip = EffectiveUiScaleFactor() * (Root.XamlRoot?.RasterizationScale ?? 1);
        int SampleSize(double diameter) => Math.Clamp((int)Math.Round(diameter * pixelsPerDip,
            MidpointRounding.AwayFromZero), 1, AccountAvatar.SourcePixels);
        return (SampleSize(GreetingAvatar.Width),
            PreferencesPane.FindName("AccountAvatar") is FrameworkElement { Width: > 0 } details
                ? SampleSize(details.Width) : AccountAvatar.SourcePixels);
    }

    private void RequestAccountAvatarResample()
    {
        AccountAvatar.Request? Next()
        {
            if (_closed || _accountAvatarPng is not { } png) return null;
            var size = GetAccountAvatarSampleSize();
            return size == _accountAvatarSampleSize ? null : new(png, size);
        }

        _ = _modules.Account.RunAsync("ResampleAccountAvatar", () => _avatar.RefreshAsync(Next,
            request => DecodeAccountAvatarAsync(request.Png, request.Size), (request, pictures) =>
            {
                _accountAvatarSampleSize = request.Size;
                if (pictures.Details is null) return;
                (_greetingAvatarSource, _accountAvatar) = pictures;
                UpdateAccountDisplay();
            }));
    }

    private static async Task<(ImageSource? Greeting, ImageSource? Details)> DecodeAccountAvatarAsync(
        byte[] png, (int Greeting, int Details) size)
    {
        try
        {
            using var memory = new MemoryStream(png, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            var greeting = await SampleAccountAvatarAsync(decoder, size.Greeting);
            var details = size.Details == size.Greeting ? greeting : await SampleAccountAvatarAsync(decoder, size.Details);
            return (greeting, details);
        }
        catch (Exception error) when (error is COMException or ArgumentException or IOException)
        {
            var original = await DecodeImageAsync(png, AccountAvatar.SourcePixels);
            return (original, original);
        }
    }

    private static async Task<ImageSource> SampleAccountAvatarAsync(BitmapDecoder decoder, int pixels)
    {
        // Area averaging retains thin outlines when shrinking; premultiplied BGRA preserves alpha in XAML.
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)pixels,
            ScaledHeight = (uint)pixels,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var source = new WriteableBitmap(pixels, pixels);
        bitmap.CopyToBuffer(source.PixelBuffer);
        source.Invalidate();
        return source;
    }

    /// <summary>把账号应用到界面：登录成功与启动恢复共用这一段。</summary>
    private async Task<bool> ApplyAccountAsync(LauncherAccount account, LauncherSessionState.Snapshot session,
        CancellationToken cancellation)
    {
        var png = AccountAvatar.Read(account.Avatar);
        var sampleSize = GetAccountAvatarSampleSize();
        (ImageSource? Greeting, ImageSource? Details) pictures = png is null
            ? default : await DecodeAccountAvatarAsync(png, sampleSize);
        cancellation.ThrowIfCancellationRequested();
        var previous = _account?.Uid;
        if (!_identity.Bind(account, session)) return false;
        _accountAvatarPng = pictures.Details is null ? null : png;
        _accountAvatarSampleSize = sampleSize;
        (_greetingAvatarSource, _accountAvatar) = pictures;
        _accountStatus = _identity.CanEdit ? null : "accountPreferencesReadOnly";
        PublishAccountTransition(previous);
        _modules.Account.TryRun("account.refresh", () => RefreshAccountPreferences(force: true));
        _ = _modules.Account.RunAsync("account.scout", () => _scout.SyncAsync());
        return true;
    }

    /// <summary>
    /// 启动时续用上次的登录（本地会话解不开或没存过就当游客）。
    /// <para>
    /// 令牌可能已经过期（站点 12 小时有效），也可能压根没有（旧部署只回资料）。两种情况都先
    /// 走一次**静默续期**：后台请求，不弹网页、不弹提示。续不上就回到未登录，但资料留在会话
    /// 文件里，账号页只多一句"需要重新登录"。
    /// </para>
    /// </summary>
    private async Task RestoreAccountAsync()
    {
        try
        {
            await _signIn.RestoreAsync(_modules.Account.Token, () => !_closed && _account is null,
                () => GreetingSignedOutText.Text = _text.Get("greetingRestoring"), profile =>
                {
                    if (!_identity.Remember(profile)) return;
                    _accountStatus = "accountNeedsSignIn";
                    UpdateAccountDisplay();
                }, ApplyAccountAsync);
        }
        finally
        {
            if (!_closed && !_signIn.Restoring && _account is null)
                GreetingSignedOutText.Text = _text.Get("greetingSignedOut");
        }
    }

    private void ExpireAccountSession(LauncherAccount account, LauncherSessionState.Snapshot session)
    {
        // 续不上 / 服务端明确拒绝（401）：把令牌从内存和会话文件清掉，资料留着，界面与插件同步退出登录态。
        if (!_identity.Expire(session, account)) return;
        _accountStatus = "accountNeedsSignIn";
        if (!_closed) PublishAccountTransition(account.Uid);
    }

    private void AccountRenewalTick()
    {
        if (!_closed && _identity.NeedsRenewal)
            _ = _modules.Account.RunAsync("account.renew", _renewal.TickAsync);
    }

    internal Task<bool> HandlePluginAuthRejectedAsync(string failedToken, CancellationToken cancellation) =>
        _renewal.ForPluginAsync(failedToken, cancellation);

    private void PublishRenewal(LauncherAccount profile, LauncherSessionState.Snapshot session, LauncherRenewalOutcome result)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !ReferenceEquals(session.Login, _identity.Active?.Login)) return;
            _modules.Account.TryRun("account.display", () =>
            {
                if (result == LauncherRenewalOutcome.Renewed) UpdateAccountDisplay();
                else ExpireAccountSession(profile, session);
            });
        });
    }

    /// <summary>账号页上那句"已登录，有效期至 …"；临时网络异常等待自动续期时给友好提示。</summary>
    private string? AccountExpiryText()
    {
        if (_account is null || !_identity.CanEdit)
            return null;
        if (_identity.Active?.ExpiresAt is not { } expiresAt)
            return null;
        if (expiresAt <= DateTimeOffset.UtcNow)
            return _text.Get("accountPendingRenewal");
        string local = expiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        return string.Format(CultureInfo.CurrentCulture, _text.Get("accountExpiresAt"), local);
    }
}
