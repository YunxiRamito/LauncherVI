using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mpPreviewWork;
    private MultiplayerPreview? _mpPreview, _mpDismissingPreview;
    private MultiplayerServer? _mpPreviewServer;
    private bool _mpLoadingTrailer, _mpPreviewPending;
    private bool MpMediaVisible => MpVisible && !_themeSurfaceSuspended && !_hiddenInTray && !_waitingForShellPaint &&
        !_settingsSession.Game.IsRunning && !_themePlaybackHidesCaption && !_highContrast;
    private bool MpPreviewVisible => MpMediaVisible && _mpView == MultiplayerView.Explore &&
        !_mpPreviewPending && PosterMotionEnabled;

    private void SyncMultiplayerPlayback()
    {
        _mpPreview?.SetPlayback(MpPreviewVisible);
        _mpOfficialPlayer?.SetPlayerVisible(MpMediaVisible && _mpView == MultiplayerView.Official);
    }

    private void MarkPreviewRows()
    {
        foreach (Grid row in MpRows.Children)
        {
            var item = (MultiplayerServer)row.Tag;
            bool selected = item == _mpPreviewServer;
            row.Background = new SolidColorBrush(selected ? Windows.UI.Color.FromArgb(39, 255, 222, 166)
                : Microsoft.UI.Colors.Transparent);
            DescribeMultiplayerRow(row, item);
        }
    }

    private void SizePreviewName()
    {
        double w = MultiplayerPane.ActualWidth;
        double start = w * (w < 840 ? .385 : .465);
        double tools = !_mpPreviewPending && _mpPreview?.HasVideo == true ? 98 : 56;
        MpPreviewName.MaxWidth = Math.Max(58, start - MpPreviewTools.Margin.Left - tools);
    }

    private void UpdatePreviewControls()
    {
        MpPreviewTools.Visibility = _mpPreviewServer is null ? Visibility.Collapsed : Visibility.Visible;
        MpPreviewName.Text = (_mpPreviewServer?.Name ?? "") + (_mpPreviewPending ? " …" : "");
        MpPreviewToggle.Visibility = !_mpPreviewPending && _mpPreview?.HasVideo == true
            ? Visibility.Visible : Visibility.Collapsed;
        SizePreviewName();
        bool play = _mpPreview?.Paused == true;
        MpPreviewGlyph.Glyph = play ? "\uE768" : "\uE769";
        DescribeMp(MpPreviewToggle, MpText(play ? "playTrailer" : "pauseTrailer"));
        DescribeMp(MpPreviewClose, MpText("closePreview"));
    }

    private void MpPreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!MpPreviewVisible || _mpPreview?.HasVideo != true) return;
        _mpPreview.SetPlayback(true, toggle: true);
        UpdatePreviewControls();
    }

    private void MpPreviewClose_Click(object sender, RoutedEventArgs e)
    {
        var row = MpRows.Children.OfType<Grid>().FirstOrDefault(r => (MultiplayerServer)r.Tag == _mpPreviewServer);
        ClearMultiplayerPreview();
        if (row?.Children[0] is not Button { IsEnabled: true } name || !name.Focus(FocusState.Programmatic))
            MpSearch.Focus(FocusState.Programmatic);
    }

    private void CancelPreviewWork()
    {
        _ = _modules.Theme.CancelOwnedAsync("multiplayer.preview.cancel", ref _mpPreviewWork);
        _mpLoadingTrailer = _mpPreviewPending = false;
        _mpDismissingPreview?.Dispose();
        _mpDismissingPreview = null;
    }

    private void ClearMultiplayerPreview(bool immediate = false)
    {
        CancelPreviewWork();
        _mpPreviewServer = null;
        var old = _mpPreview;
        _mpPreview = null;
        if (!immediate && PosterMotionEnabled && MpVisible && old is not null)
        {
            _mpDismissingPreview = old;
            old.SetPlayback(false);
            _ = _modules.Theme.CompleteAsync("multiplayer.preview.dismiss", async () =>
            {
                try { await Task.Delay(265, _modules.Theme.Token); }
                finally
                {
                    old.Dispose();
                    if (_mpDismissingPreview == old)
                    {
                        _mpDismissingPreview = null;
                        if (!_closed) MpPreviewLayer.Visibility = Visibility.Collapsed;
                    }
                }
            });
            MpPreviewLayer.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(245) };
        }
        else
        {
            old?.Dispose();
            MpPreviewLayer.Visibility = Visibility.Collapsed;
            MpPreviewLayer.OpacityTransition = null;
        }
        MpPreviewLayer.Opacity = 0;
        MpPreviewTools.Visibility = Visibility.Collapsed;
        MarkPreviewRows();
    }

    private void PreviewServer(MultiplayerServer server, bool posterOnly = false)
    {
        var page = _multiplayer.PageToken;
        if (!MpVisible || page.IsCancellationRequested || _mpView != MultiplayerView.Explore || _highContrast ||
            !_multiplayer.Contains(server)) return;
        if (server.Listing?.Media is not { Available: true } media)
        {
            ClearMultiplayerPreview();
            return;
        }
        if (server == _mpPreviewServer && !posterOnly) return;
        CancelPreviewWork();
        var route = _network.NetworkToken;
        var work = _mpPreviewWork = CancellationTokenSource.CreateLinkedTokenSource(page, _modules.Theme.Token, route);
        var token = work.Token;
        _mpPreviewServer = server;
        _mpPreviewPending = true;
        _mpPreview?.SetPlayback(false);
        MarkPreviewRows();
        UpdatePreviewControls();
        _ = _modules.Theme.RunAsync("multiplayer.preview", async () =>
        {
            bool Current() => !token.IsCancellationRequested && work == _mpPreviewWork && _multiplayer.PageToken == page &&
                _network.NetworkToken == route &&
                _mpPreviewServer == server && MpVisible && _mpView == MultiplayerView.Explore && !_highContrast;
            async Task<bool> TryMedia(Uri? uri, bool video)
            {
                if (!Current() || uri is not null && _network.ManualOffline) return false;
                var next = new MultiplayerPreview(MpPreviewHost, _modules.Theme);
                bool handedOff = false;
                _mpLoadingTrailer = video;
                try
                {
                    var bytes = uri is not null
                        ? await MultiplayerMediaClient.FetchAsync(uri, video, token)
                        : await MultiplayerPreview.ReadBundledPosterAsync(token);
                    if (!Current()) return false;
                    if (video && !PosterMotionEnabled) return false;
                    if (video)
                        await next.TrailerAsync(bytes, () =>
                        {
                            // The previous frame can fail while a new selection is loading.
                            if (_mpPreview != next || _mpPreviewWork != work) return;
                            if (Current() && _mpPreviewServer is { } row && _multiplayer.Contains(row))
                                PreviewServer(row, posterOnly: true);
                            else ClearMultiplayerPreview(immediate: true);
                        }, token);
                    else await next.PosterAsync(bytes, token);
                    if (!Current() || video && !PosterMotionEnabled) return false;
                    var previous = _mpPreview;
                    bool animate = PosterMotionEnabled;
                    MpPreviewLayer.Visibility = Visibility.Visible;
                    MpPreviewLayer.OpacityTransition = animate && previous is null
                        ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(340) } : null;
                    MpPreviewLayer.Opacity = 1;
                    next.Show(animate && previous is not null);
                    _mpPreview = next;
                    handedOff = true;
                    _mpLoadingTrailer = _mpPreviewPending = false;
                    try
                    {
                        UpdatePreviewControls();
                        if (!MpPreviewVisible) next.SetPlayback(false);
                        if (animate && previous is not null) await Task.Delay(350, token);
                    }
                    finally { previous?.Dispose(); }
                    return true;
                }
                catch (Exception e) when (!handedOff && MultiplayerPreview.Recoverable(e)) { return false; }
                finally
                {
                    // After the hand-off only the next transition owns this frame.
                    if (!handedOff) next.Dispose();
                    if (work == _mpPreviewWork) _mpLoadingTrailer = false;
                }
            }

            if (!posterOnly && PosterMotionEnabled && media.Trailer is { } movie && await TryMedia(movie, true)) return;
            if (media.Poster is { } poster && await TryMedia(poster, false)) return;
            if (media.Ursa && await TryMedia(null, false)) return;
            // A route change cancels this work without selecting another row.
            if (work == _mpPreviewWork) ClearMultiplayerPreview();
        });
    }
}
