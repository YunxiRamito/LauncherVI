using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mpOfficialWork;
    private (Uri? Background, Uri? Trailer) _mpOfficialSources;
    private MultiplayerPreview? _mpOfficialPlayer;

    // The split screen never owns remote art. Entering the official page can
    // precede the first directory response, so synchronise again on catalog updates.
    private void SyncOfficialMedia(MultiplayerListing? listing)
    {
        var page = _multiplayer.PageToken;
        if (_highContrast || page.IsCancellationRequested || _mpPoster is not { } poster ||
            _mpView != MultiplayerView.Official || !MpVisible) return;
        var sources = _network.ManualOffline ? default : listing?.OfficialMedia ?? default;
        if (sources == _mpOfficialSources && _mpOfficialWork?.IsCancellationRequested != true) return;
        ClearOfficialMedia();
        if (sources == default) return;

        _mpOfficialSources = sources;
        var route = _network.NetworkToken;
        var work = _mpOfficialWork = CancellationTokenSource.CreateLinkedTokenSource(page, _modules.Theme.Token, route);
        var token = work.Token;
        bool Current() => !token.IsCancellationRequested && _mpOfficialWork == work && _mpPoster == poster &&
            _multiplayer.PageToken == page && _network.NetworkToken == route && !_network.ManualOffline &&
            MpVisible && !_highContrast && _mpView == MultiplayerView.Official;

        // The two requests are independent. In particular, a broken movie must
        // never remove the background, block the launch controls or leave a box.
        if (sources.Background is { } image)
            _ = _modules.Theme.RunAsync("multiplayer.official.background", async () =>
            {
                try
                {
                    var bytes = await MultiplayerMediaClient.FetchAsync(image, false, token);
                    if (Current()) await poster.SetOfficialBackgroundAsync(bytes, PosterMotionEnabled, token);
                    if (Current() && !PosterMotionEnabled) poster.FinishBackgroundFade();
                }
                catch (Exception e) when (MultiplayerPreview.Recoverable(e)) { }
            });

        if (sources.Trailer is not { } movie) return;
        _ = _modules.Theme.RunAsync("multiplayer.official.trailer", async () =>
        {
            var candidate = new MultiplayerPreview(MpOfficialFilmHost, _modules.Theme);
            bool attached = false;
            try
            {
                var bytes = await MultiplayerMediaClient.FetchAsync(movie, true, token);
                if (!Current()) return;
                await candidate.TrailerAsync(bytes, () =>
                {
                    // Route cancellation must not leave an already attached, failed player visible.
                    if (candidate == _mpOfficialPlayer) HideOfficialPlayer();
                }, token, MpText("trailerTesting"));
                if (!Current()) return;
                _mpOfficialPlayer = candidate;
                attached = true;
                candidate.SetPlayerVisible(MpMediaVisible, reduceMotion: !PosterMotionEnabled);
                if (_mpFrame.Official >= .98f) RevealOfficialPlayer();
            }
            catch (Exception e) when (MultiplayerPreview.Recoverable(e))
            {
                if (attached && candidate == _mpOfficialPlayer) HideOfficialPlayer();
            }
            finally { if (!attached) candidate.Dispose(); }
        });
    }

    private void RevealOfficialPlayer()
    {
        if (_mpOfficialPlayer is not { } player || MpOfficialFilm.Visibility == Visibility.Visible) return;
        if (!_modules.Theme.TryRun("multiplayer.official.reveal", () =>
        {
            player.Show(false, interactive: true);
            MpOfficialFilm.OpacityTransition = PosterMotionEnabled
                ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(280) } : null;
            MpOfficialFilm.Visibility = Visibility.Visible;
            MpOfficialFilm.Opacity = 1;
            MpOfficialFilm.IsHitTestVisible = true;
            _spatialCentersValid = false;
        })) HideOfficialPlayer();
    }

    private void HideOfficialPlayer()
    {
        var player = _mpOfficialPlayer;
        _mpOfficialPlayer = null;
        player?.Dispose();
        MpOfficialFilm.IsHitTestVisible = false;
        MpOfficialFilm.Visibility = Visibility.Collapsed;
        MpOfficialFilm.OpacityTransition = null;
        MpOfficialFilm.Opacity = 0;
        _spatialCentersValid = false;
    }

    private void ClearOfficialMedia(bool returning = false)
    {
        _ = _modules.Theme.CancelOwnedAsync("multiplayer.official.cancel", ref _mpOfficialWork);
        _mpOfficialSources = default;
        HideOfficialPlayer();
        // The poster fades its image with the closing clip, then releases it.
        if (!returning || !PosterMotionEnabled || _mpFrame.Official == 0)
            _mpPoster?.DropOfficialBackground();
    }
}
