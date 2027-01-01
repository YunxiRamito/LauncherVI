using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly MultiplayerSession _multiplayer;
    private MenuFlyout? _mpMenu;
    private string MpText(string key) => _text.Get("mp" + key);
    private LauncherDialogTheme MpTheme => LauncherDialogTheme.FromPalette(_shellPalette,
        EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
    private bool MpVisible => !_closed && _visiblePage == ShellPage.Multiplayer;
    private bool MpBusy => _launchInFlight || _admission.Waiting || AnyGameRunning || _settingsSession.Game.IsRunning ||
        _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || RequiredUpdateBlocking;

    private void LeaveMultiplayerPage()
    {
        _mpMenu?.Hide();
        _mpMenu = null;
        _multiplayer.Leave();
    }

    private void RefreshMultiplayerPage()
    {
        if (!MpVisible || _multiplayer.Working) return;
        LeaveMultiplayerPage();
        _multiplayer.Enter();
        MultiplayerPane.Background = (Brush)Root.Resources["SurfaceBrush"];
        MultiplayerArt.Visibility = MultiplayerShade.Visibility = _highContrast ? Visibility.Collapsed : Visibility.Visible;
        if (!_highContrast && MultiplayerArt.Source is null)
            MultiplayerArt.Source = new BitmapImage(new Uri("ms-appx:///Resources/Multiplayer/Coast.png"));
        var ink = _highContrast ? (Brush)Root.Resources["TextBrush"] : new SolidColorBrush(Microsoft.UI.Colors.White);
        foreach (var text in MultiplayerHeading.Children.OfType<TextBlock>().Append(MultiplayerHint))
            text.Foreground = ink;
        foreach (var button in new[] { MultiplayerDetails, MultiplayerPicker, MultiplayerJoin })
            button.CornerRadius = new CornerRadius(EffectiveWindowStyle == AppearanceWindowStyle.Windows11 ? 8 : 0);
        MultiplayerPane.SizeChanged -= MultiplayerBody_SizeChanged;
        MultiplayerPane.SizeChanged += MultiplayerBody_SizeChanged;
        SizeMultiplayer();
    }

    private void MultiplayerBody_SizeChanged(object sender, SizeChangedEventArgs args) => SizeMultiplayer();

    private string MpLocal(Dictionary<string, string>? values) => MultiplayerListing.Local(values, _text.Language);
    private string MultiplayerPopulation(MultiplayerListing listing)
    {
        string status = MpText(listing.EffectiveState);
        if (listing.EffectiveState is not ("online" or "full") || listing.Players is not int players) return status;
        return status + " " + players + (listing.Capacity is int capacity ? " / " + capacity : "");
    }

    private void SizeMultiplayer()
    {
        if (MultiplayerPane.ActualWidth < 1) return;
        bool compact = MultiplayerPane.ActualHeight < 480 || MultiplayerPane.ActualWidth < 750;
        double margin = compact ? 22 : Math.Clamp(MultiplayerPane.ActualWidth * .067, 36, 100);
        MultiplayerBody.Margin = new Thickness(margin, 16, margin, compact ? 18 : 44);
        MultiplayerBody.Width = Math.Clamp(MultiplayerPane.ActualWidth - 2 * margin, 1, 410);
        bool official = _multiplayer.Snapshot.Current.IsOfficial;
        MultiplayerTitle.FontSize = official ? (compact ? 62 : 88) : (compact ? 34 : 46);
        MultiplayerTitle.LineHeight = MultiplayerTitle.FontSize * 1.18;
        MultiplayerSubtitle.FontSize = compact ? 23 : 32;
    }

    private void ShowMultiplayerSelection()
    {
        var saved = _multiplayer.Snapshot;
        var server = saved.Current;
        var listing = server.Listing;
        bool empty = server == MultiplayerServer.Empty;
        MultiplayerBadge.Text = empty ? _text.Get("shellMultiplayer") :
            listing is null ? MpText("community") : MpText(listing.Access);
        MultiplayerTitle.Text = empty ? "FasterMP" : server.IsOfficial ? "URSA" : server.Name;
        MultiplayerTitle.FontFamily = server.IsOfficial
            ? new FontFamily("ms-appx:///Resources/fonts/RacingSansOne-Regular.ttf#Racing Sans One, Segoe UI")
            : MultiplayerSubtitle.FontFamily;
        MultiplayerSubtitle.Text = empty ? MpText(_multiplayer.Unavailable ? "unavailable" : "empty") :
            server.IsOfficial ? MpText("race") : "FasterMP";
        MultiplayerSummary.Text = empty ? MpText("add") : listing is null ? MpText("unverified") : MpLocal(listing.Summary);
        MultiplayerSummary.MaxLines = 3;
        MultiplayerSummary.TextTrimming = TextTrimming.CharacterEllipsis;
        MultiplayerServerName.Text = empty ? MpText("server") : server.Name;
        MultiplayerServerHint.Text = (empty ? MpText("add") : listing is null ? MpText("community") :
            MultiplayerPopulation(listing) + (MpLocal(listing.Announcement).Length > 0 ? " · " + MpText("notice") : "")) +
            (saved.LastLaunch == server.Key ? " · " + MpText("last") : "");
        MultiplayerDetails.Content = MpText("details");
        AutomationProperties.SetName(MultiplayerPicker, $"{MpText("server")} · {MultiplayerServerName.Text} · {MultiplayerServerHint.Text}");
        ToolTipService.SetToolTip(MultiplayerPicker, MpText("server"));
        SizeMultiplayer();
        if (!ShellMotion) return;
        var fade = new Storyboard();
        ShellTween(fade, MultiplayerHeading, "Opacity", 0, 1, 240);
        fade.Begin();
    }

    private void PaintMultiplayer(string? progress = null)
    {
        var labels = _multiplayer.Labels();
        MultiplayerAction.Text = MpText(progress ?? labels.Action);
        var name = SelectedRepository is { } repo ? RepositoryColors.Label(repo) + " · " : "";
        var server = _multiplayer.Snapshot.Current;
        var listing = server.Listing;
        string detail = labels.Status == "supported" && listing is not null
            ? string.Join(" / ", listing.Repos.Where(MultiplayerServer.SupportsRepository).Select(RepositoryColors.Label))
            : MpText(labels.Status);
        if (labels.Status == "mismatch" && listing is not null)
            detail += " · Build " + string.Join(" / ", listing.AllowedBuilds);
        MultiplayerHint.Text = (server == MultiplayerServer.Empty ? "" : name) + detail + "  ›";
        MultiplayerPicker.IsEnabled = MultiplayerStatus.IsEnabled = !_multiplayer.Working && _multiplayer.Result is not null;
        MultiplayerDetails.IsEnabled = MultiplayerPicker.IsEnabled && server != MultiplayerServer.Empty;
        MultiplayerJoin.IsEnabled = MultiplayerPicker.IsEnabled && listing is not { Joinable: false } && listing is not { Supported: false };
        AutomationProperties.SetName(MultiplayerJoin, MultiplayerAction.Text);
        AutomationProperties.SetName(MultiplayerStatus, MultiplayerHint.Text);
    }

    private void MpError(string key)
    {
        if (!_closed) ShowLauncherNotice("multiplayer." + key, _text.Get("shellMultiplayer"), MpText(key));
    }

    private void MultiplayerActionAsync(string operation, Func<CancellationToken, Task> action)
    {
        if (!MpVisible || MainInteractionBlocked) return;
        _ = _multiplayer.RunAsync(operation, action, () =>
        {
            if (!MpVisible) return;
            if (_multiplayer.PageToken.IsCancellationRequested) RefreshMultiplayerPage();
            else PaintMultiplayer();
        });
    }
}
