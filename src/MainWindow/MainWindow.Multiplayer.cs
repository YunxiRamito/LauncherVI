using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly MultiplayerSession _multiplayer;
    private bool _mpPickingRepository;
    private string MpText(string key) => _text.Get("mp" + key);
    private LauncherDialogTheme MpTheme => LauncherDialogTheme.FromPalette(_shellPalette,
        EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
    private bool MpVisible => !_closed && _visiblePage == ShellPage.Multiplayer;
    private bool MpBusy => _launchInFlight || _admission.Waiting || AnyGameRunning || _settingsSession.Game.IsRunning ||
        _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || RequiredUpdateBlocking;

    private void LeaveMultiplayerPage()
    {
        _mpPickingRepository = false;
        _multiplayer.Leave();
        StopMultiplayerPresentation();
    }

    private void RefreshMultiplayerPage()
    {
        if (!MpVisible) return;
        ConfigureMultiplayerPresentation();
        if (_multiplayer.PageToken.IsCancellationRequested && !_multiplayer.Working)
            _multiplayer.Enter();
        else PaintMultiplayer();
    }

    private void MultiplayerBody_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (MpVisible && MpDirectory is not null) SizeMultiplayer();
    }

    private string MpLocal(Dictionary<string, string>? values) => MultiplayerListing.Local(values, _text.Language);
    private string MultiplayerPopulation(MultiplayerListing listing)
    {
        string status = MpText(listing.EffectiveState);
        if (listing.EffectiveState is not ("online" or "full") || listing.Players is not int players) return status;
        return status + " " + players + (listing.Capacity is int capacity ? " / " + capacity : "");
    }

    private void ShowMultiplayerSelection()
    {
        var saved = _multiplayer.Snapshot;
        _mpActiveKey = saved.Selected == saved.Current.Key && saved.Current != MultiplayerServer.Empty
            ? saved.Selected : null;
    }

    private void PaintMultiplayer(string? progress = null)
    {
        if (!MpVisible) return;
        var server = _multiplayer.Target;
        var listing = server.Listing;
        var labels = _multiplayer.Labels();
        bool locked = _multiplayer.Working || _multiplayer.Result is null || _multiplayer.PageToken.IsCancellationRequested;
        bool blocked = listing is { Joinable: false } or { Supported: false };
        string detail = MpText(labels.Status);
        if (labels.Status == "mismatch" && listing is not null)
            detail += " · Build " + string.Join(" / ", listing.AllowedBuilds);
        if (labels.Status == "supported" && listing is not null)
        {
            string compatible = string.Join(" / ", listing.Repos.Where(MultiplayerServer.SupportsRepository).Select(RepositoryColors.Label));
            if (compatible.Length != 0) detail = MpText("repos") + " · " + compatible;
        }
        var repo = SelectedRepository;
        var version = RepositoryPickerPanel.SelectedVersion;
        string selection = string.IsNullOrEmpty(repo) ? MpText("selectRepo") :
            RepositoryColors.Label(repo).ToUpperInvariant() + (string.IsNullOrEmpty(version) ? "" : "   " + version);
        MpRepository.Text = selection;
        var account = _account;
        MpAccountName.Text = account is null ? _text.Get("guest") :
            string.IsNullOrWhiteSpace(account.Nickname) ? _text.Get("accountNoNickname") : account.Nickname;
        string official = server.IsOfficial ? server.Name : "Ursa";
        // The catalog also carries a translated description after the name.
        MultiplayerTitle.Text = "URSA";
        MultiplayerServerName.Text = official;
        MultiplayerHint.Text = detail;
        MultiplayerAction.Text = MpText(progress ?? (labels.Action == "join" || blocked ? "start" : labels.Action));
        MpStartIcon.Glyph = labels.Action == "refresh" ? "\uE72C" : "\uE768";
        MultiplayerPicker.IsEnabled = MpActiveRepo.IsEnabled =
            !_multiplayer.Working && !_multiplayer.PageToken.IsCancellationRequested && !MpBusy;
        MultiplayerStatus.IsEnabled = !locked;
        MultiplayerDetails.IsEnabled = !locked && server.IsOfficial;
        MultiplayerJoin.IsEnabled = !locked && !blocked;
        DescribeMp(MultiplayerPicker, MpText("selectRepo") + " · " + selection);
        DescribeMp(MultiplayerJoin, MultiplayerAction.Text + " · " + detail);
        DescribeMp(MultiplayerStatus, MpText("environment") + " · " + detail);
        DescribeMp(MultiplayerDetails, MpAccountName.Text + " · " + official + " · " + detail + " · " + MpText("details"));
        ToolTipService.SetToolTip(MultiplayerHint, detail);

        MpRefresh.IsEnabled = MpConnect.IsEnabled = MpRemove.IsEnabled = !locked;
        MpActive.Visibility = server != MultiplayerServer.Empty && !server.IsOfficial && _mpActiveKey == server.Key
            ? Visibility.Visible : Visibility.Collapsed;
        MpSelected.Text = server.Name + "  ·  " + selection + "  ⌃";
        DescribeMp(MpActiveRepo, server.Name + " · " + selection + " · " + detail);
        MpRemove.Visibility = listing is null ? Visibility.Visible : Visibility.Collapsed;
        MpContinue.Content = MpText(progress ?? labels.Action);
        MpContinue.IsEnabled = !locked && !blocked;
        DescribeMp(MpContinue, MpText(progress ?? labels.Action) + " · " + detail);
        if (_mpView == MultiplayerView.Explore) RefreshMultiplayerRows(locked);
        else if (_mpView == MultiplayerView.Official) SyncOfficialMedia(_multiplayer.Loading ? null : listing);
        _spatialCentersValid = false;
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
