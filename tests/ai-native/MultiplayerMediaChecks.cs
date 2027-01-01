using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

// Test the image decoder without opening the launcher,
// contacting a directory, or initializing a movie or audio device.
internal static class MultiplayerMediaChecks
{
    internal static async Task RunAsync(Window window)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var modules = new ModuleManager(fault => Program.Record(fault.ToString()));
        var stage = new Grid();
        window.Content = new Canvas { Children = { stage } };
        var host = window.AppWindow;
        host.IsShownInSwitchers = false;
        host.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 2048, 1280));
        if (host.Position.X + host.Size.Width >= 0 || host.Position.Y + host.Size.Height >= 0)
            throw new InvalidOperationException("Expected the isolated window to be off screen.");
        host.Show(false);

        var valid = new Uri("https://picui.ogmua.cn/notices/cover.webp");
        Require(MultiplayerMedia.TrustedArtwork(valid), "Notice images use the static cover allowlist");
        foreach (var invalid in new Uri?[] { null, new("file:///c:/notice.png"), new("https://example.org/notice.webp"),
            new("https://vi.ramirinko.top/notice.mp4"), new(valid, "?token=1"), new(valid, "#x") })
            Require(await MultiplayerArtwork.LoadNoticeAsync(invalid, token) is null, "Keep the notice without its image");
        await ExpectCancellationAsync(MultiplayerArtwork.LoadNoticeAsync(valid, new CancellationToken(true)), token);

        // Synthetic 2×2 RGB image. The media decoder must work without any bundled artwork.
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEklEQVR4nGP4z8DAAMIM/4EAAB/uBfsL2WiLAAAAAElFTkSuQmCC");
        foreach (var (width, height) in new[] { (1302, 732), (650, 365) })
        {
            stage.Width = width;
            stage.Height = height;
            await CheckPageAsync(stage, modules.Theme, png, token);
            Require(stage.Children.Count == 0 && modules.Theme.Health.Failures == 0, "Clean page teardown");
            Program.Record($"PASS multiplayer poster {width}x{height}");
        }
        Program.Record("PASS multiplayer media");
    }

    private static async Task CheckPageAsync(Grid stage, ModuleLifetime theme, byte[] png, CancellationToken token)
    {
        var layer = new Grid { IsHitTestVisible = false };
        try
        {
            using var obsolete = new CancellationTokenSource();
            obsolete.Cancel();
            stage.Children.Add(layer);
            using var first = new MultiplayerPreview(layer, theme);
            await first.PosterAsync(png, token);
            Require(layer.Children.Count == 1 && layer.Children[0].Opacity == 0, "Prepared image stays hidden");
            first.Show(false);
            stage.UpdateLayout();
            Require(Fits(layer, stage), "Preview fills the available space");
            Require(layer.Children[0] is Image
                {
                    IsHitTestVisible: false, Opacity: 1, Stretch: Stretch.UniformToFill,
                    Source: BitmapImage { PixelWidth: > 0, PixelHeight: > 0 }
                } image && AutomationProperties.GetAccessibilityView(image) == AccessibilityView.Raw,
                "The visible image is decorative and decoded");

            using var cancelled = new MultiplayerPreview(layer, theme);
            await ExpectCancellationAsync(cancelled.PosterAsync(png, obsolete.Token), token);
            Require(layer.Children.Count == 1, "Cancelled preview cannot replace the selected image");
            using var next = new MultiplayerPreview(layer, theme);
            await next.PosterAsync(png, token);
            next.Show(true);
            Require(layer.Children.Count == 2, "Crossfade owns both images");
            var active = layer.Children[1];
            first.Dispose();
            first.Dispose();
            Require(layer.Children.Count == 1 && ReferenceEquals(layer.Children[0], active),
                "Late disposal leaves the replacement attached");
            next.Dispose();
            Require(layer.Children.Count == 0, "Closing the preview detaches its image");
        }
        finally
        {
            stage.Children.Clear();
        }
    }

    private static bool Fits(FrameworkElement element, Grid stage) => element.IsLoaded &&
        Math.Abs(element.ActualWidth - stage.Width) <= 1 && Math.Abs(element.ActualHeight - stage.Height) <= 1;

    private static async Task ExpectCancellationAsync(Task task, CancellationToken timeout)
    {
        try { await task.WaitAsync(timeout); }
        catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { return; }
        throw new InvalidOperationException("A cancelled media request completed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
