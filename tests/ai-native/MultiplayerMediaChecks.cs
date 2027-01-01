using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

// Test the real Win2D surface and image decoder without opening the launcher,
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

        var png = await MultiplayerPreview.ReadBundledPosterAsync(token);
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
        using var poster = new MultiplayerPoster(theme);
        var layer = new Grid { IsHitTestVisible = false };
        try
        {
            // A background requested before the host draws must be cancellable.
            // Cancelling this wait must not complete or poison the shared first frame.
            using var obsolete = new CancellationTokenSource();
            var pending = poster.SetOfficialBackgroundAsync(png, false, obsolete.Token);
            Require(!pending.IsCompleted, "Background waits for the first frame");
            obsolete.Cancel();
            await ExpectCancellationAsync(pending, token);
            Require(!poster.FirstPaint.IsCompleted, "First frame still belongs to the page");

            stage.Children.Add(poster.Surface);
            stage.Children.Add(layer);
            poster.SetTitleHeight(48);
            await poster.FirstPaint.WaitAsync(token);
            Require(poster.Ready && !poster.Surface.IsHitTestVisible, "Poster artwork decoded");
            Require(Fits(poster.Surface, stage) && Fits(layer, stage), "Poster and preview fill the available space");

            await DrawAsync(poster, PosterFrame.Dusk, token);
            await poster.SetOfficialBackgroundAsync(png, true, token);
            poster.FinishBackgroundFade();
            await DrawAsync(poster, PosterFrame.Sample(PosterFrame.Dusk, default, .55f), token);
            await DrawAsync(poster, default, token);
            await DrawAsync(poster, PosterFrame.Bay, token);

            using var first = new MultiplayerPreview(layer, theme);
            await first.PosterAsync(png, token);
            Require(layer.Children.Count == 1 && layer.Children[0].Opacity == 0, "Prepared image stays hidden");
            first.Show(false);
            stage.UpdateLayout();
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
            poster.Dispose();
            stage.Children.Clear();
        }
        Require(!poster.Ready && poster.FirstPaint.IsCompleted, "Closed poster released its artwork");
    }

    private static bool Fits(FrameworkElement element, Grid stage) => element.IsLoaded &&
        Math.Abs(element.ActualWidth - stage.Width) <= 1 && Math.Abs(element.ActualHeight - stage.Height) <= 1;

    private static async Task DrawAsync(MultiplayerPoster poster, PosterFrame frame, CancellationToken token)
    {
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDraw(CanvasControl sender, CanvasDrawEventArgs args) => drawn.TrySetResult();
        poster.Surface.Draw += OnDraw;
        try
        {
            poster.Present(frame);
            poster.Surface.Invalidate();
            await drawn.Task.WaitAsync(token);
            Require(poster.Ready, "Frame drawn after navigation");
        }
        finally { poster.Surface.Draw -= OnDraw; }
    }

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
