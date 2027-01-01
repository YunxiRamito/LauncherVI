using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace LauncherVI;

// Both background previews and the official player wait for decoded media.
// Transport controls are reserved for the separate, interactive player.
internal sealed class MultiplayerPreview(Grid host, ModuleLifetime theme) : IDisposable
{
    // MediaFailed can arrive on a media thread. Only read the XAML host on its UI thread.
    private readonly DispatcherQueue _dispatcher = host.DispatcherQueue;
    private FrameworkElement? _face;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _stream;
    private bool _failed, _disposed;
    private readonly MultiplayerPlayback _playback = new();
    private Action? _fallback;
    internal bool HasVideo => _player is not null;
    internal bool Paused => _playback.Paused;
    internal bool Playing => _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    private void Attach(FrameworkElement face)
    {
        _face = face;
        face.Opacity = 0;
        face.IsHitTestVisible = false;
        host.Children.Add(face);
    }

    internal static async Task<int> InspectPosterAsync(IRandomAccessStream stream, CancellationToken token)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        if (decoder.FrameCount != 1 || decoder.PixelWidth is 0 or > 8192 || decoder.PixelHeight is 0 or > 8192 ||
            (long)decoder.PixelWidth * decoder.PixelHeight > 16_777_216) throw new InvalidDataException();
        stream.Seek(0);
        return (int)Math.Min(2560, decoder.PixelWidth);
    }

    internal static Task<byte[]> ReadBundledPosterAsync(CancellationToken token) =>
        File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Resources", "Multiplayer", "Ursa.png"), token);

    internal async Task PosterAsync(byte[] bytes, CancellationToken token)
    {
        using var memory = new MemoryStream(bytes, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var image = new BitmapImage { DecodePixelWidth = await InspectPosterAsync(stream, token) };
        await image.SetSourceAsync(stream).AsTask(token);
        token.ThrowIfCancellationRequested();
        if (_disposed || image.PixelWidth == 0) throw new InvalidDataException();
        var face = new Image { Source = image, Stretch = Stretch.UniformToFill };
        AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        Attach(face);
    }

    internal async Task TrailerAsync(byte[] bytes, Action fallback, CancellationToken token, string? playerLabel = null)
    {
        token.ThrowIfCancellationRequested();
        _stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        _source = MediaSource.CreateFromStream(_stream, "video/mp4");
        bool framed = playerLabel is not null;
        var player = _player = new MediaPlayer();
        player.AutoPlay = false;
        player.IsMuted = true;
        player.Volume = framed ? 1 : 0;
        player.IsLoopingEnabled = !framed;
        player.CommandManager.IsEnabled = false;
        player.MediaFailed += Failed;
        var surface = new MediaPlayerElement
        {
            Stretch = framed ? Stretch.Uniform : Stretch.UniformToFill, AreTransportControlsEnabled = false,
            IsTabStop = false, AutoPlay = false
        };
        Attach(surface);
        if (playerLabel is not null)
        {
            AutomationProperties.SetName(surface, playerLabel);
            surface.TransportControls = new MediaTransportControls { IsCompact = true, IsZoomButtonVisible = false };
        }
        else AutomationProperties.SetAccessibilityView(surface, AccessibilityView.Raw);
        surface.SetMediaPlayer(player);
        surface.Source = _source;
        player.Play();
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(50, token);
            if (_disposed || _failed) break;
            var session = player.PlaybackSession;
            if (session.NaturalVideoWidth > 4096 || session.NaturalVideoHeight > 2304) break;
            if (session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0 &&
                session.Position.TotalMilliseconds > 16 && Playing)
            {
                _fallback = fallback;
                return;
            }
        }
        throw new InvalidDataException();
    }

    private void Failed(MediaPlayer player, MediaPlayerFailedEventArgs args)
    {
        try
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (player == _player) Fail();
            });
        }
        catch (Exception error) when (Recoverable(error)) { theme.Report("multiplayer.media.dispatch", error); }
    }

    private void Fail()
    {
        if (_disposed || _failed) return;
        _failed = true;
        var fallback = _fallback;
        _fallback = null;
        if (fallback is not null) theme.TryRun("multiplayer.media.fallback", fallback);
    }

    internal void Show(bool animate, bool interactive = false)
    {
        if (_face is null) return;
        if (interactive && _face is MediaPlayerElement surface)
        {
            surface.AreTransportControlsEnabled = true;
            surface.IsTabStop = true;
            surface.IsHitTestVisible = true;
        }
        _face.OpacityTransition = animate ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(320) } : null;
        _face.Opacity = 1;
    }

    // Native transport controls own the user's pause choice. A foreground
    // transition must only resume a movie that this window suspended.
    internal void SetPlayerVisible(bool visible, bool reduceMotion = false)
    {
        if (_disposed || _failed || _player is null) return;
        try
        {
            bool playing = _player.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering;
            switch (_playback.Official(visible, reduceMotion, playing))
            {
                case true: _player.Play(); break;
                case false: _player.Pause(); break;
            }
        }
        catch (Exception error) when (Recoverable(error)) { Fail(); }
    }

    internal void SetPlayback(bool visible, bool toggle = false)
    {
        if (_disposed || _failed || _player is null) return;
        try
        {
            if (_playback.Preview(visible, toggle)) _player.Play();
            else _player.Pause();
        }
        catch (Exception error) when (Recoverable(error)) { Fail(); }
    }

    internal static bool Recoverable(Exception e) => e is IOException or InvalidDataException or
        OperationCanceledException or ArgumentException or InvalidOperationException or NotSupportedException or
        System.Runtime.InteropServices.COMException or UnauthorizedAccessException or System.Net.Http.HttpRequestException;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fallback = null;
        void Release(Action action) => theme.Cleanup("multiplayer.media.release", action);
        if (_player is { } player)
        {
            Release(() => player.MediaFailed -= Failed);
            Release(player.Pause);
            if (_face is MediaPlayerElement surface)
            {
                Release(() => surface.AreTransportControlsEnabled = false);
                Release(() => surface.Source = null);
                Release(() => surface.SetMediaPlayer(null));
            }
            Release(player.Dispose);
        }
        if (_source is { } source) Release(source.Dispose);
        if (_stream is { } stream) Release(stream.Dispose);
        if (_face is { } face) Release(() => host.Children.Remove(face));
        _face = null;
        _source = null;
        _stream = null;
        _player = null;
    }
}
