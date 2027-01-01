using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ShowLobbyNoticesAsync(CancellationToken token)
    {
        var server = _multiplayer.Target;
        var entries = MultiplayerNotices.Read(server.Listing, _text.Language);
        if (entries.Count == 0)
        {
            await ShowLobbyDialogAsync(LobbyMessage(MpText("notice"), MpText("noNotice")), token);
            return;
        }

        bool Current() => MpVisible && ReferenceEquals(_multiplayer.Target, server);
        var theme = MpTheme;
        var body = new StackPanel { Spacing = 12 };
        var pictures = new List<(Image View, Uri Source)>();
        for (int index = 0; index < entries.Count; index++)
        {
            if (index > 0)
                body.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(theme.Line) });
            var entry = entries[index];
            var paragraph = LauncherDialog.Text("", theme, fontSize: 14);
            AutomationProperties.SetAutomationId(paragraph, "E5Notice" + index);
            foreach (var part in entry.Parts)
            {
                var run = new Run { Text = part.Text };
                if (part.Href is null) paragraph.Inlines.Add(run);
                else
                {
                    var link = new Hyperlink { NavigateUri = part.Href };
                    link.Inlines.Add(run);
                    paragraph.Inlines.Add(link);
                }
            }
            body.Children.Add(paragraph);
            if (entry.Image is not { } source) continue;
            var picture = new Image { Visibility = Visibility.Collapsed, MaxHeight = 230, Stretch = Stretch.Uniform };
            AutomationProperties.SetName(picture, MpText("noticeImage") + " " + (index + 1));
            body.Children.Add(picture);
            pictures.Add((picture, source));
        }

        var scroll = LauncherDialog.Scroll(body, Math.Clamp(Root.XamlRoot.Size.Height - 220, 110, 360));
        AutomationProperties.SetAutomationId(scroll, "E5NoticeScroll");
        AutomationProperties.SetName(scroll, MpText("notice"));
        var dialog = LauncherDialog.Create(Root.XamlRoot, theme, MpText("notice"), scroll,
            closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        using var images = CancellationTokenSource.CreateLinkedTokenSource(token, _network.NetworkToken);
        Task loading = Task.CompletedTask;
        dialog.Opened += (_, _) =>
        {
            if (!_network.ManualOffline && Current()) loading = LoadPicturesAsync(images.Token);
        };
        try { await ShowLobbyDialogAsync(dialog, token, Current); }
        finally
        {
            images.Cancel();
            try { await loading; }
            catch (OperationCanceledException) when (images.IsCancellationRequested) { }
        }

        // Text and links stay usable while images load. Limit decoding to one picture at a time.
        async Task LoadPicturesAsync(CancellationToken cancellation)
        {
            foreach (var (picture, source) in pictures)
            {
                var bitmap = await MultiplayerArtwork.LoadNoticeAsync(source, cancellation);
                if (cancellation.IsCancellationRequested || !Current()) return;
                if (bitmap is null) continue;
                picture.Source = bitmap;
                picture.Visibility = Visibility.Visible;
                if (ShellMotion && picture.IsLoaded) AnimateEntrance(picture, TimeSpan.Zero);
            }
        }
    }
}
