using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly MultiplayerSession _multiplayer;
    private CancellationTokenSource? _lobbyArt;
    private CancellationTokenSource? _lobbyMovie;
    private MultiplayerPreview? _lobbyVideo;
    private MultiplayerListing? _lobbyListing;
    private readonly Dictionary<MultiplayerListing, Task<BitmapImage?>> _lobbyIcons = new(ReferenceEqualityComparer.Instance);
    private MultiplayerPresentation _lobbyPresentation = new();
    private Storyboard? _lobbyTransition;
    private Storyboard? _lobbyCoverFade;
    private bool AnimateLobby => ShellMotion && !_reduceMotion && PagePreset != SkinMotionPreset.None;
    private bool MpVisible => !_closed && _visiblePage == ShellPage.Multiplayer;
    private bool MpBusy => _launchInFlight || _admission.Waiting || AnyGameRunning || _settingsSession.Game.IsRunning ||
        _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || RequiredUpdateBlocking;
    private LauncherDialogTheme MpTheme => LauncherDialogTheme.FromPalette(_shellPalette, LauncherCornerStyle.RoundedFor(Root));
    private string MpText(string key) => _text.Get("mp" + key);
    private string MpLocal(Dictionary<string, string>? values) => MultiplayerListing.Local(values, _text.Language);
    private void MpError(string key)
    {
        if (MpVisible) ShowLauncherNotice("multiplayer." + key, _text.Get("shellMultiplayer"), MpText(key));
    }

    private void MultiplayerActionAsync(string operation, Func<CancellationToken, Task> action)
    {
        if (!MpVisible || MainInteractionBlocked || _multiplayer.Working) return;
        _ = _multiplayer.RunAsync(operation, action, () =>
        {
            if (!MpVisible) return;
            if (_multiplayer.PageToken.IsCancellationRequested) OpenLobby();
            else PaintMultiplayer();
        });
    }

    private void OpenLobby()
    {
        StyleLobby();
        if (_multiplayer.PageToken.IsCancellationRequested && !_multiplayer.Working)
            _multiplayer.Enter();
        else PaintMultiplayer();
    }

    private void ObserveLobbyNetwork()
    {
        var dispatcher = DispatcherQueue;
        var session = _network.NetworkToken;
        _network.Subscribe(_modules.GameLaunch, () => dispatcher.TryEnqueue(() =>
            _modules.GameLaunch.TryRun("lobby.network", RefreshLobby)));

        void RefreshLobby()
        {
            var current = _network.NetworkToken;
            if (current == session) return;
            session = current;
            if (!MpVisible) return;
            if (_network.ManualOffline)
            {
                if (ServerPickerPanel.IsOpen) ServerPickerPanel.Dismiss();
                StopLobbyVideo();
                PaintMultiplayer();
                return;
            }
            // A new connection needs a fresh directory and client inspection.
            // An operation still exiting the old page will reopen it on completion.
            CloseLobby();
            OpenLobby();
        }
    }

    private void CloseLobby()
    {
        if (ServerPickerPanel.IsOpen) ServerPickerPanel.Dismiss();
        _multiplayer.Leave();
        StopLobbyVideo();
        _ = _modules.Theme.CancelOwnedAsync("lobby.cancel", ref _lobbyArt);
        _lobbyListing = null;
        _lobbyTransition?.Stop();
        _lobbyTransition = null;
        LobbyBackdrop.Visibility = Visibility.Collapsed;
        _lobbyIcons.Clear();
        ClearLobbyCover();
        LobbyServerIcon.Source = LobbyBadge.Source = null;
        LobbyAvatar.ProfilePicture = null;
    }

    private void PaintMultiplayer(string? progress = null)
    {
        if (!MpVisible) return;
        var server = _multiplayer.Target;
        var listing = server.Listing;
        bool empty = server == MultiplayerServer.Empty;
        bool checking = _multiplayer.Loading || _multiplayer.Result is null || _multiplayer.PageToken.IsCancellationRequested;
        bool available = !checking && !_multiplayer.Working;
        var labels = _multiplayer.Labels();
        var title = _lobbyPresentation.Title;
        var name = empty ? MpText(checking ? "checking" : labels.Status) : MultiplayerListing.SafeText(server.Name);
        LobbyServerName.Text = name;
        LobbyWordmark.Text = empty ? _text.Get("shellMultiplayer") :
            title.Length > 0 ? title : listing?.IsUrsa == true ? "URSA" : name;
        LobbyWordmark.FontFamily = DisplayFace(_highContrast ? "Segoe UI" : _lobbyPresentation.Font switch
        {
            "wide" => RepositoryColors.Wide,
            "racing" => RepositoryColors.Speed,
            "condensed" => RepositoryColors.Narrow,
            "serif" => RepositoryColors.Serif,
            _ => RepositoryColors.Display
        });
        ShowLobbyIcon();
        AutomationProperties.SetName(LobbyServerIcon, name);
        AutomationProperties.SetName(LobbyBadge, LobbyWordmark.Text);
        var action = progress ?? (checking ? "checking" : _multiplayer.PrimaryLabel);
        LobbyCall.Text = MpText(action);
        LobbyPlay.Glyph = action switch
        {
            "switch" => "\uE72C", "signIn" => "\uE77B", "game" => "\uE896",
            "serverOffline" => "\uF384", // Segoe Fluent Icons: NetworkOffline
            "notOpen" => "\uE72E",
            "maintenance" => "\uE90F", _ => "\uE768"
        };
        E5Join.IsEnabled = available && _multiplayer.PrimaryEnabled;
        E5Server.IsEnabled = available;
        E5Details.IsEnabled = available && !empty;
        E5News.IsEnabled = available && !empty;
        E5Profile.IsEnabled = !_multiplayer.Working && !_multiplayer.PageToken.IsCancellationRequested;
        LobbyNoticeHeading.Text = MpText("notice");
        string news = MultiplayerNotices.Summary(listing, _text.Language);
        LobbyNoticeTitle.Text = news.Length == 0 ? MpText("noNotice") : news;
        NameCommand(E5Server, MpText("changeServer") + " · " + name);
        NameCommand(E5Join, LobbyCall.Text);
        NameCommand(E5Details, MpText("details"));
        NameCommand(E5News, LobbyNoticeHeading.Text + " · " + LobbyNoticeTitle.Text);
        UpdateLobbyProfile();
        LayoutLobby();
        static void NameCommand(Button button, string text)
        {
            AutomationProperties.SetName(button, text);
            ToolTipService.SetToolTip(button, text);
        }
    }

    private void UpdateLobbyProfile()
    {
        var listing = _multiplayer.Target.Listing;
        string player = _account is null ? _text.Get("guest") :
            string.IsNullOrWhiteSpace(_account.Nickname) ? _text.Get("accountNoNickname") : _account.Nickname;
        LobbyPlayer.Text = player;
        LobbyAvatar.ProfilePicture = GreetingAvatar.ProfilePicture;
        LobbyAvatar.DisplayName = GreetingAvatar.DisplayName;
        LobbyAvatar.Initials = GreetingAvatar.Initials;
        var presence = _multiplayer.Presence(listing);
        LobbyOnlineDot.Visibility = presence.Count is not null ? Visibility.Visible : Visibility.Collapsed;
        LobbyBusyDot.Visibility = presence.Busy ? Visibility.Visible : Visibility.Collapsed;
        LobbyAwayDot.Visibility = !presence.Busy && presence.Count is null ? Visibility.Visible : Visibility.Collapsed;
        LobbyPopulation.Text = presence.Text(MpText, _highContrast);
        AutomationProperties.SetName(E5Profile, player + " · " + presence.Accessible(MpText));
    }

    // The picker, server name and optional large badge share one decoded image per directory entry.
    private async Task<BitmapImage?> LobbyIconAsync(MultiplayerListing listing, CancellationToken token)
    {
        if (!_lobbyIcons.TryGetValue(listing, out var load) || load.IsCanceled || load.IsFaulted)
        {
            // Keep only a small set of recent entries while browsing a long directory.
            if (_lobbyIcons.Count >= 12) _lobbyIcons.Remove(_lobbyIcons.Keys.First());
            _lobbyIcons[listing] = load = MultiplayerArtwork.LoadAsync(listing, true, token, 384);
        }
        try { return await load.WaitAsync(token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && load.IsCanceled)
        {
            // A selection can outlive the picker that started the first request.
            if (_lobbyIcons.GetValueOrDefault(listing) == load) _lobbyIcons.Remove(listing);
            return await LobbyIconAsync(listing, token);
        }
    }

    private void ShowLobbyIcon()
    {
        bool loaded = !_highContrast && LobbyServerIcon.Source is not null;
        LobbyServerIcon.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        LobbyServerFallback.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        bool badge = loaded && _lobbyPresentation.Mode == "icon";
        LobbyBadge.Source = badge ? LobbyServerIcon.Source : null;
        LobbyBadge.Visibility = badge ? Visibility.Visible : Visibility.Collapsed;
        LobbyWordmarkFit.Visibility = badge ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncLobbyArtwork()
    {
        if (!MpVisible) return;
        var listing = _multiplayer.Target.Listing;
        if (ReferenceEquals(_lobbyListing, listing) && _lobbyArt is { IsCancellationRequested: false } &&
            !_highContrast && !_network.ManualOffline)
        {
            SyncLobbyVideo();
            return;
        }
        StopLobbyVideo();
        _ = _modules.Theme.CancelOwnedAsync("lobby.replace", ref _lobbyArt);
        // A directory refresh replaces the listing even when the verified cover is unchanged.
        bool keepCover = !_highContrast && !_network.ManualOffline && LobbyCover.Source is not null &&
            listing is { CoverHash: { Length: 64 } hash, CoverUri: { } uri } &&
            _lobbyListing is { } previous && previous.Id == listing.Id &&
            previous.CoverHash == hash && previous.CoverUri == uri;
        _lobbyListing = listing;
        _lobbyPresentation = listing?.Presentation ?? new();
        if (keepCover) CropLobbyPhoto();
        else ClearLobbyCover();
        LobbyServerIcon.Source = null;
        ShowLobbyIcon();
        _lobbyTransition?.Stop();
        if (AnimateLobby)
        {
            _lobbyTransition = new Storyboard { FillBehavior = FillBehavior.Stop };
            ShellTween(_lobbyTransition, LobbyBrand, "Opacity", 0, 1, 250);
            _lobbyTransition.Begin();
        }
        if (listing is null || _highContrast || _network.ManualOffline) return;
        var source = _lobbyArt = CancellationTokenSource.CreateLinkedTokenSource(_multiplayer.PageToken,
            _modules.Theme.Token, _network.NetworkToken);
        var token = source.Token;
        if (!keepCover && listing.CoverUri is not null) Fetch(false);
        if (listing.IconUri is not null) Fetch(true);
        SyncLobbyVideo();

        void Fetch(bool icon)
        {
            _ = _modules.Theme.RunAsync(icon ? "lobby.icon" : "lobby.cover", async () =>
            {
                var image = icon ? await LobbyIconAsync(listing, token) :
                    await MultiplayerArtwork.LoadAsync(listing, false, token);
                if (image is null || token.IsCancellationRequested || !MpVisible || source != _lobbyArt ||
                    !ReferenceEquals(listing, _multiplayer.Target.Listing)) return;
                if (icon)
                {
                    LobbyServerIcon.Source = image;
                    ShowLobbyIcon();
                }
                else
                {
                    // The bitmap has already been decoded. ImageOpened may not fire again
                    // when a ready bitmap is attached to the Image control.
                    LobbyCover.Source = image;
                    CropLobbyPhoto();
                    if (!AnimateLobby) return;
                    _lobbyCoverFade = new Storyboard { FillBehavior = FillBehavior.Stop };
                    ShellTween(_lobbyCoverFade, LobbyCover, "Opacity", 0, 1, 300);
                    _lobbyCoverFade.Begin();
                }
            });
        }
    }

    private void StopLobbyVideo()
    {
        _ = _modules.Theme.CancelOwnedAsync("lobby.video.cancel", ref _lobbyMovie);
        _lobbyVideo?.Dispose();
        _lobbyVideo = null;
    }

    private void SyncLobbyVideo()
    {
#if DEBUG
        if (_listener.NotificationProbe) return;
#endif
        if (!MpVisible || _highContrast || !SkinMotionAllowed || _network.ManualOffline ||
            _lobbyListing is not { VideoUri: { } uri } listing || _lobbyArt is not { IsCancellationRequested: false })
        {
            StopLobbyVideo();
            return;
        }
        if (_lobbyMovie is not null) return;
        var source = _lobbyMovie = CancellationTokenSource.CreateLinkedTokenSource(_lobbyArt.Token);
        var token = source.Token;
        bool Current() => !token.IsCancellationRequested && _lobbyMovie == source && MpVisible &&
            ReferenceEquals(listing, _multiplayer.Target.Listing);
        _ = _modules.Theme.RunAsync("lobby.video", async () =>
        {
            MultiplayerPreview? movie = null;
            void Fallback()
            {
                if (_lobbyVideo == movie) _lobbyVideo = null;
                movie?.Dispose();
            }
            try
            {
                var bytes = await MultiplayerMediaClient.FetchAsync(uri, true, token, listing.VideoHash);
                if (!Current()) return;
                movie = _lobbyVideo = new MultiplayerPreview(LobbyVideoHost, _modules.Theme);
                await movie.TrailerAsync(bytes, Fallback, token);
                if (!Current()) { Fallback(); return; }
                movie.Show(ShellMotion && PagePreset != SkinMotionPreset.None);
                UpdateSkinPlaybackState();
            }
            catch (Exception error) when (MultiplayerPreview.Recoverable(error)) { Fallback(); }
        });
    }

    private void StyleLobby()
    {
        var palette = _shellPalette;
        var ground = LauncherPalette.WithAlpha(palette.Background, 255);
        LobbyBackdrop.Visibility = Visibility.Visible;
        LobbyBackdrop.Background = new SolidColorBrush(ground);
        LobbyPhotoFrame.Visibility = _highContrast ? Visibility.Collapsed : Visibility.Visible;
        var wash = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(.72, .05) };
        var edges = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        void Stop(LinearGradientBrush brush, double at, byte alpha) => brush.GradientStops.Add(
            new GradientStop { Offset = at, Color = LauncherPalette.WithAlpha(ground, alpha) });
        Stop(wash, 0, 255);
        Stop(wash, .24, 238);
        Stop(wash, .44, 175);
        Stop(wash, .72, 0);
        Stop(edges, 0, 250);
        Stop(edges, .18, 190);
        Stop(edges, .38, 0);
        Stop(edges, .65, 0);
        Stop(edges, .94, palette.IsDark ? (byte)190 : (byte)220);
        Stop(edges, 1, 246);
        LobbyHaze.Background = wash;
        LobbyVignette.Background = edges;
        if (!_multiplayer.PageToken.IsCancellationRequested) SyncLobbyArtwork();
        ShowLobbyIcon();
        UpdateLobbyProfile();
        LayoutLobby();
    }

    private void Lobby_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutLobby();

    private void LayoutLobby()
    {
        if (!MpVisible || MultiplayerPane.ActualWidth <= 0 || MultiplayerPane.ActualHeight <= 0) return;
        double w = MultiplayerPane.ActualWidth, h = MultiplayerPane.ActualHeight;
        bool compact = w < 820 || h < 450;
        double left = Math.Clamp(.052 * w, 16, 90);
        LobbyLayout.Margin = new Thickness(left, compact ? 4 : h * .04, .035 * w, compact ? h * .05 : h * .09);
        E5News.MaxWidth = Math.Clamp(w * .29, 185, 360);
        E5Server.MaxWidth = w * .65;
        E5Profile.MaxWidth = w * .40;
        LobbyPlayer.FontSize = compact ? 14 : 16;
        LobbyPopulation.FontSize = compact ? 12 : 14;
        LobbyAvatar.Width = LobbyAvatar.Height = compact ? 36 : 44;
        E5Join.Width = Math.Min(Math.Clamp(w * .215, compact ? 202 : 248, 348), w * .45);
        E5Join.Height = compact ? 48 : 60;
        LobbyCall.FontSize = compact ? 15 : 18;
        var scale = _lobbyPresentation.Scale / 100d;
        double em = Math.Min(Math.Clamp(w * .07, 48, 136) * scale, h * .24);
        double limit = w * .60;
        LobbyBrand.MaxHeight = Math.Max(32, h * .31);
        LobbyBrand.MaxWidth = limit;
        LobbyBrand.Margin = new Thickness(0, 0, 0, compact ? 6 : h * .038);
        LobbyBadge.Height = em * 1.18;
        LobbyBadge.MaxWidth = limit;
        LobbyWordmark.FontSize = em;
        LobbyWordmark.MaxWidth = Math.Min(limit * 2.75, em * 22);
        LobbyWordmarkFit.MaxWidth = limit;
    }

    private void ClearLobbyCover()
    {
        _lobbyCoverFade?.Stop();
        _lobbyCoverFade = null;
        LobbyCover.Source = null;
    }

    private void LobbyCover_Opened(object sender, RoutedEventArgs e) => CropLobbyPhoto();
    private void LobbyBackdrop_SizeChanged(object sender, SizeChangedEventArgs e) => CropLobbyPhoto();
    private void CropLobbyPhoto()
    {
        if (LobbyCover.Source is not BitmapImage { PixelWidth: > 0, PixelHeight: > 0 } image) return;
        double w = LobbyBackdrop.ActualWidth, h = LobbyBackdrop.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double zoom = Math.Max(w / image.PixelWidth, h / image.PixelHeight);
        LobbyCover.Width = image.PixelWidth * zoom;
        LobbyCover.Height = image.PixelHeight * zoom;
        Canvas.SetLeft(LobbyCover, (w - LobbyCover.Width) * _lobbyPresentation.FocusX / 100d);
        Canvas.SetTop(LobbyCover, (h - LobbyCover.Height) * _lobbyPresentation.FocusY / 100d);
        LobbyPhotoFrame.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
    }
}
