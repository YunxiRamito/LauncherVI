using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mpPreviewWork;
    private MultiplayerPreview? _mpPreview;
    private MultiplayerServer? _mpPreviewServer;
    private bool _mpLoadingTrailer, _mpPreviewPending;
    private bool MpMediaVisible => MpVisible && !_themeSurfaceSuspended && !_hiddenInTray &&
        !GameSettingsSession.IsRunning && !_themePlaybackHidesCaption;

    private void MarkPreviewRows()
    {
        foreach (Grid row in MpRows.Children)
        {
            var item = (MultiplayerServer)row.Tag;
            bool selected = item == _mpPreviewServer;
            row.Background = new SolidColorBrush(selected ? Windows.UI.Color.FromArgb(39, 255, 222, 166)
                : Microsoft.UI.Colors.Transparent);
            AutomationProperties.SetItemStatus(row.Children[0],
                selected || item.Key == _mpActiveKey ? MpText("selected") : "");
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
        _mpPreview?.SetPlayback(MpMediaVisible, toggle: true);
        UpdatePreviewControls();
    }

    private void MpPreviewClose_Click(object sender, RoutedEventArgs e)
    {
        var row = MpRows.Children.OfType<Grid>().FirstOrDefault(r => (MultiplayerServer)r.Tag == _mpPreviewServer);
        ClearMultiplayerPreview();
        if (row?.Children[0] is Button name) name.Focus(FocusState.Programmatic);
    }

    private void CancelPreviewWork()
    {
        var work = _mpPreviewWork;
        _mpPreviewWork = null;
        _mpLoadingTrailer = _mpPreviewPending = false;
        work?.Cancel();
        work?.Dispose();
    }

    private void ClearMultiplayerPreview(bool immediate = false)
    {
        CancelPreviewWork();
        _mpPreviewServer = null;
        var old = _mpPreview;
        _mpPreview = null;
        old?.SetPlayback(false);
        MpPreviewTools.Visibility = Visibility.Collapsed;
        MarkPreviewRows();
        bool fade = !immediate && PosterMotionEnabled && MpVisible && old is not null;
        MpPreviewLayer.OpacityTransition = fade ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(245) } : null;
        MpPreviewLayer.Opacity = 0;
        if (!fade)
        {
            MpPreviewLayer.Visibility = Visibility.Collapsed;
            old?.Dispose();
            return;
        }
        _ = _modules.Theme.RunAsync("multiplayer.preview.dismiss", async () =>
        {
            try { await Task.Delay(265, _modules.Theme.Token); }
            finally
            {
                old?.Dispose();
                if (!_closed && _mpPreviewServer is null) MpPreviewLayer.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void PreviewServer(MultiplayerServer server, bool posterOnly = false)
    {
        if (!MpVisible || _mpSession is null || _mpView != MultiplayerView.Explore || _highContrast) return;
        if (server.Listing?.Media is not { Available: true } media)
        {
            ClearMultiplayerPreview();
            return;
        }
        if (server == _mpPreviewServer && !posterOnly) return;
        CancelPreviewWork();
        var work = _mpPreviewWork = CancellationTokenSource.CreateLinkedTokenSource(_mpSession.Token);
        var token = work.Token;
        _mpPreviewServer = server;
        _mpPreviewPending = true;
        _mpPreview?.SetPlayback(false);
        MarkPreviewRows();
        UpdatePreviewControls();
        _ = _modules.Theme.RunAsync("multiplayer.preview", async () =>
        {
            bool Current() => !token.IsCancellationRequested && work == _mpPreviewWork && MpVisible &&
                _mpView == MultiplayerView.Explore && !_highContrast;
            async Task<bool> TryMedia(Uri? uri, bool video)
            {
                if (!Current()) return false;
                var next = new MultiplayerPreview(MpPreviewHost);
                bool handedOff = false;
                _mpLoadingTrailer = video;
                try
                {
                    var bytes = uri is not null
                        ? await MultiplayerClient.PreviewAsync(uri, video, token)
                        : await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,
                            "Resources", "Multiplayer", "Ursa.png"), token);
                    if (!Current()) return false;
                    if (video && !PosterMotionEnabled) return false;
                    if (video)
                        await next.TrailerAsync(bytes, () =>
                        {
                            if (Current() && _mpPreview == next) PreviewServer(server, posterOnly: true);
                        }, token);
                    else await next.PosterAsync(bytes, token);
                    if (!Current() || video && !PosterMotionEnabled) return false;
                    _mpLoadingTrailer = _mpPreviewPending = false;

                    var previous = _mpPreview;
                    bool animate = PosterMotionEnabled;
                    MpPreviewLayer.Visibility = Visibility.Visible;
                    MpPreviewLayer.OpacityTransition = animate && previous is null
                        ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(340) } : null;
                    MpPreviewLayer.Opacity = 1;
                    next.Show(animate && previous is not null);
                    _mpPreview = next;
                    handedOff = true;
                    UpdatePreviewControls();
                    if (!MpMediaVisible) next.SetPlayback(false);
                    if (previous is not null)
                    {
                        try { if (animate) await Task.Delay(350, token); }
                        finally { previous.Dispose(); }
                    }
                    return true;
                }
                catch (Exception e) when (MultiplayerPreview.Recoverable(e)) { return false; }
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
            if (Current()) ClearMultiplayerPreview();
        });
    }
}
