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
        if (_highContrast || _mpSession is null || _mpPoster is not { } poster ||
            _mpView != MultiplayerView.Official || !MpVisible) return;
        var sources = listing?.OfficialMedia ?? default;
        if (sources == _mpOfficialSources) return;
        ClearOfficialMedia();
        if (sources == default) return;

        _mpOfficialSources = sources;
        var work = _mpOfficialWork = CancellationTokenSource.CreateLinkedTokenSource(_mpSession.Token);
        var token = work.Token;
        bool Current() => !token.IsCancellationRequested && _mpOfficialWork == work && _mpPoster == poster &&
            MpVisible && !_highContrast && _mpView == MultiplayerView.Official;

        // The two requests are independent. In particular, a broken movie must
        // never remove the background, block the launch controls or leave a box.
        if (sources.Background is { } image)
            _ = _modules.Theme.RunAsync("multiplayer.official.background", async () =>
            {
                try
                {
                    var bytes = await MultiplayerClient.PreviewAsync(image, false, token);
                    if (Current()) await poster.SetOfficialBackgroundAsync(bytes, PosterMotionEnabled, token);
                    if (Current() && !PosterMotionEnabled) poster.FinishBackgroundFade();
                }
                catch (Exception e) when (MultiplayerPreview.Recoverable(e)) { }
            });

        if (sources.Trailer is not { } movie) return;
        _ = _modules.Theme.RunAsync("multiplayer.official.trailer", async () =>
        {
            var candidate = new MultiplayerPreview(MpOfficialFilmHost);
            bool attached = false;
            try
            {
                var bytes = await MultiplayerClient.PreviewAsync(movie, true, token);
                if (!Current()) return;
                await candidate.TrailerAsync(bytes, () =>
                {
                    if (Current() && candidate == _mpOfficialPlayer) HideOfficialPlayer();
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
        MpOfficialFilm.Visibility = Visibility.Visible;
        MpOfficialFilm.OpacityTransition = PosterMotionEnabled
            ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(280) } : null;
        player.Show(false);
        MpOfficialFilm.Opacity = 1;
        MpOfficialFilm.IsHitTestVisible = true;
        _spatialCentersValid = false;
    }

    private void HideOfficialPlayer()
    {
        var player = _mpOfficialPlayer;
        _mpOfficialPlayer = null;
        MpOfficialFilm.IsHitTestVisible = false;
        MpOfficialFilm.Visibility = Visibility.Collapsed;
        MpOfficialFilm.OpacityTransition = null;
        MpOfficialFilm.Opacity = 0;
        player?.Dispose();
        _spatialCentersValid = false;
    }

    private void ClearOfficialMedia(bool returning = false)
    {
        var work = _mpOfficialWork;
        _mpOfficialWork = null;
        _mpOfficialSources = default;
        work?.Cancel();
        work?.Dispose();
        HideOfficialPlayer();
        // The poster fades its image with the closing clip, then releases it.
        if (!returning || !PosterMotionEnabled || _mpFrame.Official == 0)
            _mpPoster?.DropOfficialBackground();
    }
}
