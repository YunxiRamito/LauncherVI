using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly MultiplayerStore _multiplayerStore = new();
    private CancellationTokenSource? _mpSession;
    private MultiplayerEnvironmentResult? _mpResult;
    private string? _mpExe;
    private bool _mpWorking;
    private bool _mpUnavailable;
    private CancellationTokenSource? _mpCheck;
    private bool _mpLoading;
    private bool _mpPickingRepository;
    private MultiplayerServer MpTarget => _mpView == MultiplayerView.Official
        ? _multiplayerStore.Snapshot.Servers.FirstOrDefault(item => item.IsOfficial) ?? MultiplayerServer.Empty
        : _multiplayerStore.Snapshot.Current;
    private string MpText(string key) => _text.Get("mp" + key);
    private LauncherDialogTheme MpTheme => LauncherDialogTheme.FromPalette(_shellPalette,
        EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
    private bool MpVisible => !_closed && _visiblePage == ShellPage.Multiplayer;
    private bool MpBusy => _launchInFlight || LauncherProcess.IsRunningNoPump(_gameProcess) ||
        _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || RequiredUpdateBlocking;

    private void LeaveMultiplayerPage()
    {
        _mpPickingRepository = false;
        var session = _mpSession;
        _mpSession = null;
        CancelMultiplayerCheck();
        session?.Cancel();
        session?.Dispose();
        StopMultiplayerPresentation();
    }

    private void CancelMultiplayerCheck()
    {
        var check = _mpCheck;
        _mpCheck = null;
        check?.Cancel();
        check?.Dispose();
    }

    private void RefreshMultiplayerPage()
    {
        if (!MpVisible) return;
        ConfigureMultiplayerPresentation();
        if (_mpSession is not null)
        {
            PaintMultiplayer();
            return;
        }
        _mpSession = CancellationTokenSource.CreateLinkedTokenSource(_modules.GameLaunch.Token);
        var token = _mpSession.Token;
        _mpResult = null;
        _mpLoading = true;
        _mpUnavailable = false;
        PaintMultiplayer();
        _ = _modules.GameLaunch.RunAsync("multiplayer.inspect", async () =>
        {
            try
            {
                bool loaded = await _multiplayerStore.UpdateAsync(null, token);
                token.ThrowIfCancellationRequested();
                await LoadMultiplayerDirectoryAsync(token);
                await InspectMultiplayerAsync(token);
                if (!loaded && !token.IsCancellationRequested) MpError("saveFailed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    _mpLoading = false;
                    PaintMultiplayer();
                }
            }
        });
    }

    private void MultiplayerBody_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (MpVisible && MpDirectory is not null) SizeMultiplayer();
    }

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

    private async Task<string?> ResolveMultiplayerExeAsync(CancellationToken token)
    {
        if (SelectedRepository is not { } repo || !MpTarget.Compatible(repo) ||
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
        CancelMultiplayerCheck();
        _mpCheck = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = _mpCheck.Token;
        var server = MpTarget;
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
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (token.IsCancellationRequested) return;
            _mpResult = new(MultiplayerEnvironmentIssue.Inaccessible);
        }
        PaintMultiplayer();
    }

    private (string Action, string Status) MultiplayerLabels()
    {
        var server = MpTarget;
        if (_mpLoading || _mpResult is null) return ("checking", "checking");
        if (server == MultiplayerServer.Empty) return ("refresh", _mpUnavailable ? "unavailable" :
            _mpView == MultiplayerView.Official ? "notListed" : "empty");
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
        if (!MpVisible) return;
        var server = MpTarget;
        var listing = server.Listing;
        var labels = MultiplayerLabels();
        bool locked = _mpWorking || _mpLoading || _mpResult is null;
        bool blocked = listing is { Joinable: false } or { Supported: false };
        string detail = MpText(labels.Status);
        if (labels.Status == "mismatch" && listing is not null)
            detail += " · Build " + string.Join(" / ", listing.Builds);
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
        MpAccountName.Text = _account is null ? _text.Get("guest") :
            string.IsNullOrWhiteSpace(_account.Nickname) ? _text.Get("accountNoNickname") : _account.Nickname;
        string official = server.IsOfficial ? server.Name : "Ursa";
        // The catalog also carries a translated description after the name.
        MultiplayerTitle.Text = "URSA";
        MultiplayerServerName.Text = official;
        MultiplayerHint.Text = detail;
        MultiplayerAction.Text = MpText(progress ?? (labels.Action == "join" || blocked ? "start" : labels.Action));
        MpStartIcon.Glyph = labels.Action == "refresh" ? "\uE72C" : "\uE768";
        MultiplayerPicker.IsEnabled = MpActiveRepo.IsEnabled = !_mpWorking && !MpBusy;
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
        else if (_mpView == MultiplayerView.Official) SyncOfficialMedia(listing);
        _spatialCentersValid = false;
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
