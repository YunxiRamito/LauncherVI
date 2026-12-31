using LauncherVI.Engine;
using System.Buffers.Binary;
using System.ComponentModel;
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
    private Uri? _authorizationPage;
    private Uri? _openingAuthorizationPage;
    private bool _personalCenterOpening;
    private const int AccountAvatarSourcePixels = 128;
    private byte[]? _accountAvatarPng;
    private ImageSource? _greetingAvatarSource;
    private (int Greeting, int Details) _accountAvatarSampleSize;
    private bool _accountAvatarResampling;
    private readonly AccountRenewal _renewal;
    private readonly ModuleEvent<long?> _accountChanged = new();
    private LauncherAccount? _rememberedAccount;

    private void AccountActionRequested(object? sender, EventArgs args) =>
        _ = _modules.Account.RunAsync("account.action", AccountActionAsync);

    private async Task AccountActionAsync()
    {
        if (_closed)
            return;
        if (_signIn is not null)
        {
            await _signIn.CancelAsync();
            return;
        }
        if (_account is not null)
        {
            // Explicit sign-out only. A redraw or expired token must never revoke a later login.
            var session = LauncherAccountClient.CurrentSession;
            _ = _modules.Account.RunAsync("account.revoke", () => LauncherAccountClient.RevokeAsync(session));
            LauncherOnlineStatus.Clear(OnlineFeature.Account);
            _infoWindowClient.ResetAccount();
            _account = null;
            _rememberedAccount = null;
            _wornRankTags = null;
            _accountAvatar = null;
            _greetingAvatarSource = null;
            _accountAvatarPng = null;
            _accountAvatarSampleSize = default;
            _accountStatus = null;
            ApplyAppearance();
            UpdateAccountDisplay();
            return;
        }

        await SignInAccountAsync(_modules.Token);
    }

    private async Task SignInAccountAsync(CancellationToken lifetime)
    {
        if (_closed || _signIn is not null || _account is not null || lifetime.IsCancellationRequested) return;
        var network = LauncherOnlineStatus.NetworkToken;
        if (LauncherOnlineStatus.AccountsDisabled || network.IsCancellationRequested) return;
        using var attempt = new SignInAttempt(lifetime, network);
        var signInToken = attempt.Token;
        var dispatcher = DispatcherQueue;
        LauncherSessionState.Snapshot? signedInSession = null;
        _signIn = attempt;
        try
        {
            _accountStatus = "accountConnecting";
            UpdateAccountDisplay();
            var callback = new LauncherSignInCallback(_text.Language, _text.Get("accountReturn"),
                _text.Get("accountDenied"), _text.Get("accountUnavailable"));
            var result = await LauncherAccountClient.SignInAsync(callback, signInToken, uri =>
            {
                // The network continuation can run off-thread; the page and WinRT launcher cannot.
                if (!dispatcher.TryEnqueue(() =>
                {
                    if (_closed || LauncherOnlineStatus.AccountsDisabled || signInToken.IsCancellationRequested || !ReferenceEquals(_signIn, attempt))
                        return;
                    _authorizationPage = uri;
                    _accountStatus = "accountWaiting";
                    UpdateAccountDisplay();
                    PreferencesPane.SetAuthorizationPageReady(true);
                    _ = _modules.Account.RunAsync("account.browser", () => OpenPendingAuthorizationPageAsync(uri));
                }))
                    throw new InvalidOperationException("The launcher dispatcher is shutting down.");
            });
            var account = result.Account;
            signedInSession = result.Session;
            signInToken.ThrowIfCancellationRequested();
            if (!signedInSession.SameLogin(LauncherAccountClient.CurrentSession)) return;

            // The browser no longer needs to launch a second process via a custom URI.
            // Only return to this window after the authorization code was actually exchanged.
            if (!_closed)
            {
                try { ShowFromTray(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    LauncherLog.Write("account", "登录后无法前置窗口，继续刷新账号资料。");
                }
            }
            if (!await ApplyAccountAsync(account, signedInSession, signInToken).ConfigureAwait(true)) return;
            var nickname = string.IsNullOrWhiteSpace(account.Nickname) ? account.Username : account.Nickname;
            if (!_closed)
                ShowLauncherNotice("account.welcome", _text.Get("noticeAccount"), string.Format(_text.Get("noticeWelcome"), nickname));
        }
        catch (OperationCanceledException)
        {
            if (signedInSession is not null && !_closed && !network.IsCancellationRequested && !LauncherOnlineStatus.AccountsDisabled)
                _ = _modules.Account.RunAsync("account.revoke", () => LauncherAccountClient.RevokeAsync(signedInSession));
            _accountStatus = attempt.TimedOut ? "accountTimedOut" : null;
            if (attempt.TimedOut && !_closed)
                ShowLauncherNotice("account.timeout", _text.Get("noticeAccount"), _text.Get("noticeTimeout"));
        }
        catch (Exception error) when (SignInFailure.From(error) is { } failure)
        {
            _accountStatus = failure.Status;
            if (!_closed)
                ShowLauncherNotice(failure.Id, _text.Get("noticeAccount"), _text.Get(failure.Notice));
        }
        finally
        {
            _signIn = null;
            _authorizationPage = null;
            if (!_closed)
            {
                PreferencesPane.SetAuthorizationPageReady(false);
                UpdateAccountDisplay();
            }
        }
    }

    private async void AuthorizationPageRequested(object? sender, EventArgs args)
    {
        if (_authorizationPage is { } uri)
            await OpenPendingAuthorizationPageAsync(uri);
    }

    private async Task OpenPendingAuthorizationPageAsync(Uri uri)
    {
        if (_closed || LauncherOnlineStatus.AccountsDisabled || _signIn is not { IsCancellationRequested: false } || ReferenceEquals(_openingAuthorizationPage, uri))
            return;

        _openingAuthorizationPage = uri;
        bool opened;
        try
        {
            opened = await LauncherAccountClient.OpenAuthorizationPageAsync(uri);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or COMException or OperationCanceledException)
        {
            opened = false;
        }
        finally
        {
            if (ReferenceEquals(_openingAuthorizationPage, uri))
                _openingAuthorizationPage = null;
        }

        if (_closed || !ReferenceEquals(_authorizationPage, uri) || _signIn is not { IsCancellationRequested: false })
            return;
        string status = opened ? "accountWaiting" : "accountOpenFailed";
        if (_accountStatus != status)
        {
            _accountStatus = status;
            UpdateAccountDisplay();
        }
    }

    private async Task OpenPersonalCenterAsync()
    {
        var network = LauncherOnlineStatus.NetworkToken;
        if (_closed || LauncherOnlineStatus.AccountsDisabled || network.IsCancellationRequested || _account is not { } account || _personalCenterOpening)
            return;

        var login = LauncherAccountClient.CurrentSession;
        _personalCenterOpening = true;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_modules.Token, network);
            Uri uri = await LauncherAccountClient.GetPersonalCenterUriAsync(_text.Language, linked.Token);
            if (LauncherOnlineStatus.AccountsDisabled || network.IsCancellationRequested ||
                !login.SameLogin(LauncherAccountClient.CurrentSession)) return;
            if (!_closed && _account?.Uid == account.Uid && !await LauncherAccountClient.OpenAuthorizationPageAsync(uri) && !_closed)
                ShowLauncherNotice("account.center", _text.Get("noticeAccount"), _text.Get("noticeCenter"));
        }
        catch (OperationCanceledException) when (_closed || LauncherOnlineStatus.AccountsDisabled || network.IsCancellationRequested) { }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or COMException or OperationCanceledException)
        {
            if (!_closed)
                ShowLauncherNotice("account.center", _text.Get("noticeAccount"), _text.Get("noticeCenter"));
        }
        finally
        {
            _personalCenterOpening = false;
        }
    }


    private void UpdateAccountDisplay()
    {
        string? nickname = _account is null ? null : string.IsNullOrWhiteSpace(_account.Nickname)
            ? _text.Get("accountNoNickname") : _account.Nickname;

        _modules.Account.TryRun("account.greeting", () => UpdateAccountGreeting(nickname));
        if (MpVisible) _modules.GameLaunch.TryRun("multiplayer.identity", () => PaintMultiplayer());
        _modules.Widgets.TryRun("account.danmaku", RefreshDanmakuBrushes);
        _modules.Account.TryRun("account.details", () => UpdateAccountDetails(nickname));
        _modules.Account.TryRun("account.avatar", RequestAccountAvatarResample);
        NotifyAccountConsumers();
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
            _accountAvatar, _signIn is not null, LauncherAccountClient.CanEditPreferences, _accountStatus, AccountExpiryText(),
            statusTextOverride);

    }

    private void NotifyAccountConsumers() =>
        _accountChanged.Publish(LauncherAccountClient.CanEditPreferences ? _account?.Uid : null);

    private void BindCloudSaves(LauncherRepositoryPane pane)
    {
        pane.SaveLifetime = _modules.Save.Token;
        pane.CaptureCloudSaves = () => LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync);
        pane.ShowCloudBackup = _infoWindowClient.BeginCloudBackup;
        pane.ReadCloudSavesEnabled = CloudSavesEnabled;
        pane.SetCloudSavesEnabled = enabled => _ = _modules.Save.RunAsync("saves.preference",
            () => SetCloudSavesAsync(enabled, _modules.Save.Token));
        pane.RefreshCloudSaveAccess();
    }

    private void BindAccountConsumers()
    {
        _accountChanged.Subscribe(_modules.Save, "account.saves", _ =>
        {
            _checkCloudDialog?.Invoke();
            PreferencesPane.RefreshCloudSaveAccess();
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

    private static byte[]? ReadAccountAvatar(string? data)
    {
        const string prefix = "data:image/png;base64,";
        const int maxBytes = 72 * 1024;
        if (data is null || data.Length > prefix.Length + ((maxBytes + 2) / 3 * 4) ||
            !data.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        byte[] png = new byte[maxBytes];
        if (!Convert.TryFromBase64Chars(data.AsSpan(prefix.Length), png, out int count) || count < 24 ||
            BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != AccountAvatarSourcePixels ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != AccountAvatarSourcePixels)
            return null;
        return png[..count];
    }

    private (int Greeting, int Details) GetAccountAvatarSampleSize()
    {
        // The Viewbox applies UiScale after layout. Convert those DIPs to the monitor's physical pixels.
        double pixelsPerDip = EffectiveUiScaleFactor() * (Root.XamlRoot?.RasterizationScale ?? 1);
        int SampleSize(double diameter) => Math.Clamp((int)Math.Round(diameter * pixelsPerDip,
            MidpointRounding.AwayFromZero), 1, AccountAvatarSourcePixels);
        return (SampleSize(GreetingAvatar.Width),
            PreferencesPane.FindName("AccountAvatar") is FrameworkElement { Width: > 0 } details
                ? SampleSize(details.Width) : AccountAvatarSourcePixels);
    }

    private void RequestAccountAvatarResample()
    {
        if (_closed || _accountAvatarResampling || _accountAvatarPng is not { } png)
            return;
        var size = GetAccountAvatarSampleSize();
        if (size != _accountAvatarSampleSize)
            _ = ResampleAccountAvatarAsync(png, size);
    }

    private async Task ResampleAccountAvatarAsync(byte[] png, (int Greeting, int Details) size)
    {
        _accountAvatarResampling = true;
        try
        {
            var pictures = await DecodeAccountAvatarAsync(png, size);
            if (_closed || !ReferenceEquals(_accountAvatarPng, png) || GetAccountAvatarSampleSize() != size)
                return;

            _accountAvatarSampleSize = size;
            if (pictures.Details is not null)
            {
                (_greetingAvatarSource, _accountAvatar) = pictures;
                UpdateAccountDisplay();
            }
        }
        finally
        {
            _accountAvatarResampling = false;
            // Coalesce layout changes and never apply a result to a different account or DPI.
            RequestAccountAvatarResample();
        }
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
            var original = await DecodeImageAsync(png, AccountAvatarSourcePixels);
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
        var png = ReadAccountAvatar(account.Avatar);
        var sampleSize = GetAccountAvatarSampleSize();
        (ImageSource? Greeting, ImageSource? Details) pictures = png is null
            ? default : await DecodeAccountAvatarAsync(png, sampleSize);
        cancellation.ThrowIfCancellationRequested();
        if (!session.SameLogin(LauncherAccountClient.CurrentSession)) return false;
        _accountAvatarPng = pictures.Details is null ? null : png;
        _accountAvatarSampleSize = sampleSize;
        (_greetingAvatarSource, _accountAvatar) = pictures;
        if (_account?.Uid != account.Uid) _infoWindowClient.ResetAccount();
        _account = account;
        _rememberedAccount = null;
        _wornRankTags = null;
        _accountStatus = LauncherAccountClient.CanEditPreferences ? null : "accountPreferencesReadOnly";
        ApplyAppearance();
        UpdateAccountDisplay();
        _modules.Account.TryRun("account.refresh", () => RefreshAccountPreferences(force: true));
        _ = _modules.Account.RunAsync("account.scout", () => SyncStarScoutAsync());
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
    private bool _restoringAccount;

    private async Task RestoreAccountAsync()
    {
        _restoringAccount = true;
        try { await RestoreStoredAccountAsync(); }
        finally
        {
            _restoringAccount = false;
            if (!_closed && _account is null) GreetingSignedOutText.Text = _text.Get("greetingSignedOut");
        }
    }

    private async Task RestoreStoredAccountAsync()
    {
        if (_closed || _account is not null || _signIn is not null)
            return;
        var restored = await AccountRestore.RunAsync(
            () => GreetingSignedOutText.Text = _text.Get("greetingRestoring"), _modules.Token);
        if (_closed || restored is null || _account is not null || _signIn is not null) return;
        if (restored.Session is not { } session)
        {
            _rememberedAccount = restored.Profile;
            _accountStatus = "accountNeedsSignIn";
            UpdateAccountDisplay();
            return;
        }
        if (session.SameLogin(LauncherAccountClient.CurrentSession))
            await ApplyAccountAsync(restored.Profile, session, _modules.Token);
    }

    private void ExpireAccountSession(LauncherAccount account, LauncherSessionState.Snapshot session)
    {
        // 续不上 / 服务端明确拒绝（401）：把令牌从内存和会话文件清掉，资料留着，界面与插件同步退出登录态。
        if (_account?.Uid != account.Uid || !LauncherAccountClient.TryForgetToken(session, account, "rejected")) return;
        _rememberedAccount = account;
        _infoWindowClient.ResetAccount();
        _account = null;
        _wornRankTags = null;
        _accountStatus = "accountNeedsSignIn";
        if (!_closed)
        {
            ApplyAppearance();
            UpdateAccountDisplay();
        }
    }

    private void AccountRenewalTick()
    {
        if (!_closed && LauncherAccountClient.TokenNeedsRenewal)
            _ = _modules.Account.RunAsync("account.renew", _renewal.TickAsync);
    }

    internal Task<bool> HandlePluginAuthRejectedAsync(string failedToken, CancellationToken cancellation) =>
        _renewal.ForPluginAsync(failedToken, cancellation);

    private void PublishRenewal(LauncherAccount profile, LauncherSessionState.Snapshot session, LauncherRenewalOutcome result)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !session.SameLogin(LauncherAccountClient.CurrentSession)) return;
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
        if (_account is null || !LauncherAccountClient.CanEditPreferences)
            return null;
        if (LauncherAccountClient.TokenExpiresAt is not { } expiresAt)
            return null;
        if (expiresAt <= DateTimeOffset.UtcNow)
            return _text.Get("accountPendingRenewal");
        string local = expiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        return string.Format(CultureInfo.CurrentCulture, _text.Get("accountExpiresAt"), local);
    }
}
