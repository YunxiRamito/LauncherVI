using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly MultiplayerStore _multiplayerStore = new();
    private CancellationTokenSource? _mpSession;
    private MultiplayerEnvironmentResult? _mpResult;
    private string? _mpExe;
    private bool _mpWorking;
    private bool _mpUnavailable;
    private MenuFlyout? _mpMenu;
    private string MpText(string key) => _text.Get("mp" + key);
    private LauncherDialogTheme MpTheme => LauncherDialogTheme.FromPalette(_shellPalette,
        EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
    private bool MpVisible => !_closed && _visiblePage == ShellPage.Multiplayer;
    private bool MpBusy => _launchInFlight || LauncherProcess.IsRunningNoPump(_gameProcess) ||
        _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || RequiredUpdateBlocking;

    private void LeaveMultiplayerPage()
    {
        _mpMenu?.Hide();
        _mpMenu = null;
        var session = _mpSession;
        _mpSession = null;
        session?.Cancel();
        session?.Dispose();
    }

    private void RefreshMultiplayerPage()
    {
        if (!MpVisible || _mpWorking) return;
        LeaveMultiplayerPage();
        _mpSession = CancellationTokenSource.CreateLinkedTokenSource(_modules.GameLaunch.Token);
        var token = _mpSession.Token;
        _mpResult = null;
        PaintMultiplayer();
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
        _ = _modules.GameLaunch.RunAsync("multiplayer.inspect", async () =>
        {
            try
            {
                bool loaded = await _multiplayerStore.UpdateAsync(null, token);
                if (token.IsCancellationRequested) return;
                await LoadMultiplayerDirectoryAsync(token);
                await InspectMultiplayerAsync(token);
                if (!loaded && !token.IsCancellationRequested) MpError("saveFailed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private void MultiplayerBody_SizeChanged(object sender, SizeChangedEventArgs args) => SizeMultiplayer();

    private async Task LoadMultiplayerDirectoryAsync(CancellationToken token)
    {
        MultiplayerListing[] items;
        bool failed = false;
        try { items = await MultiplayerClient.DirectoryAsync(token); }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or
            InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            items = [];
            failed = true;
        }
        token.ThrowIfCancellationRequested();
        _mpUnavailable = failed;
        _multiplayerStore.SetDirectory(items, _text.Language);
    }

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
        bool official = _multiplayerStore.Snapshot.Current.IsOfficial;
        MultiplayerTitle.FontSize = official ? (compact ? 62 : 88) : (compact ? 34 : 46);
        MultiplayerTitle.LineHeight = MultiplayerTitle.FontSize * 1.18;
        MultiplayerSubtitle.FontSize = compact ? 23 : 32;
    }

    private void ShowMultiplayerSelection()
    {
        var saved = _multiplayerStore.Snapshot;
        var server = saved.Current;
        var listing = server.Listing;
        bool empty = server == MultiplayerServer.Empty;
        MultiplayerBadge.Text = empty ? _text.Get("shellMultiplayer") :
            listing is null ? MpText("community") : MpText(listing.Access);
        MultiplayerTitle.Text = empty ? "FasterMP" : server.IsOfficial ? "URSA" : server.Name;
        MultiplayerTitle.FontFamily = server.IsOfficial
            ? new FontFamily("ms-appx:///Resources/fonts/RacingSansOne-Regular.ttf#Racing Sans One, Segoe UI")
            : MultiplayerSubtitle.FontFamily;
        MultiplayerSubtitle.Text = empty ? MpText(_mpUnavailable ? "unavailable" : "empty") :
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

    private async Task<string?> ResolveMultiplayerExeAsync(CancellationToken token)
    {
        if (SelectedRepository is not { } repo || !_multiplayerStore.Snapshot.Current.Compatible(repo) ||
            _settingsSession.Current.FindInstalled(repo) is not { } installed) return null;
        var version = RepositoryPickerPanel.SelectedVersion;
        if (version.Length > 0 && !LauncherRepositoryInstall.Same(version, installed.Version)) return null;
        var contract = VersionFor(repo, installed.Version);
        var settings = _settingsSession.Current.WithIsolatedParameters(repo);
        var adapter = _repositories.AdapterFor(repo);
        var catalog = _repositories.Current;
        return await Task.Run(() => LauncherLaunch.PlanFor(contract, settings, installed, adapter, catalog,
            false, out _)?.Exe, token);
    }

    private async Task InspectMultiplayerAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = _multiplayerStore.Snapshot.Current;
        ShowMultiplayerSelection();
        _mpResult = null;
        _mpExe = null;
        PaintMultiplayer();
        try
        {
            var exe = await ResolveMultiplayerExeAsync(token);
            var result = string.IsNullOrWhiteSpace(exe) ? new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.GameMissing)
                : await Task.Run(() => MultiplayerEnvironment.Inspect(exe, server.RequiresUrsa, token, server.Listing?.Builds), token);
            token.ThrowIfCancellationRequested();
            _mpResult = result;
            _mpExe = exe;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (token.IsCancellationRequested) return;
            _mpResult = new(MultiplayerEnvironmentIssue.Inaccessible);
        }
        PaintMultiplayer();
    }

    private (string Action, string Status) MultiplayerLabels()
    {
        var server = _multiplayerStore.Snapshot.Current;
        if (_mpResult is null) return ("checking", "checking");
        if (server == MultiplayerServer.Empty) return ("refresh", _mpUnavailable ? "unavailable" : "empty");
        if (server.Listing is { } listing)
        {
            if (!listing.Joinable) return (listing.EffectiveState, listing.EffectiveState);
            if (!listing.Supported) return ("unsupported", "unsupported");
            if (listing.Access != "public" && LauncherAccountClient.CurrentAccessToken is null)
                return ("signIn", listing.Access);
        }
        return EnvironmentLabels();
    }

    private (string Action, string Status) EnvironmentLabels() => _mpResult?.Issue switch
    {
        null => ("checking", "checking"),
        MultiplayerEnvironmentIssue.None => ("join", "ready"),
        MultiplayerEnvironmentIssue.GameMissing => ("game", "supported"),
        MultiplayerEnvironmentIssue.SixMMissing => ("install", "six"),
        MultiplayerEnvironmentIssue.BuildMismatch => ("switch", "mismatch"),
        MultiplayerEnvironmentIssue.LegacyConflict => ("workshop", "legacy"),
        MultiplayerEnvironmentIssue.SixMInvalid or MultiplayerEnvironmentIssue.Inaccessible => ("retry", "unsafe"),
        _ => ("workshop", "ursa")
    };

    private void PaintMultiplayer(string? progress = null)
    {
        var labels = MultiplayerLabels();
        MultiplayerAction.Text = MpText(progress ?? labels.Action);
        var name = SelectedRepository is { } repo ? RepositoryColors.Label(repo) + " · " : "";
        var server = _multiplayerStore.Snapshot.Current;
        var listing = server.Listing;
        string detail = labels.Status == "supported" && listing is not null
            ? string.Join(" / ", listing.Repos.Where(MultiplayerServer.SupportsRepository).Select(RepositoryColors.Label))
            : MpText(labels.Status);
        if (labels.Status == "mismatch" && listing is not null)
            detail += " · Build " + string.Join(" / ", listing.Builds);
        MultiplayerHint.Text = (server == MultiplayerServer.Empty ? "" : name) + detail + "  ›";
        MultiplayerPicker.IsEnabled = MultiplayerStatus.IsEnabled = !_mpWorking && _mpResult is not null;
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
        if (!MpVisible || _mpWorking || _mpSession is null || MainInteractionBlocked) return;
        var token = _mpSession.Token;
        _mpWorking = true;
        PaintMultiplayer();
        _ = _modules.GameLaunch.RunAsync("multiplayer." + operation, async () =>
        {
            try { await action(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (HttpRequestException e)
            {
                MpError(e.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "login",
                    HttpStatusCode.Forbidden => "denied",
                    HttpStatusCode.Conflict or HttpStatusCode.NotFound => "changed",
                    _ => "unavailable"
                });
                if (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound && !token.IsCancellationRequested)
                {
                    await LoadMultiplayerDirectoryAsync(token);
                    await InspectMultiplayerAsync(token);
                }
            }
            catch (Exception e) when (e is InvalidDataException or JsonException) { MpError("changed"); }
            catch (MultiplayerInstallException e)
            {
                MpError(e.Failure switch
                {
                    MultiplayerInstallFailure.InvalidPackage or MultiplayerInstallFailure.WrongBuild => "wrong",
                    MultiplayerInstallFailure.Conflict or MultiplayerInstallFailure.UnsafePath => "unsafe",
                    MultiplayerInstallFailure.RollbackFailed => "rollback",
                    MultiplayerInstallFailure.Busy => "busy",
                    MultiplayerInstallFailure.DownloadFailed => "network",
                    _ => "failed"
                });
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException
                or ArgumentException or System.Runtime.InteropServices.COMException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested) MpError("failed");
            }
            finally
            {
                _mpWorking = false;
                if (MpVisible && token.IsCancellationRequested) RefreshMultiplayerPage();
                else if (MpVisible) PaintMultiplayer();
            }
        });
    }
}
