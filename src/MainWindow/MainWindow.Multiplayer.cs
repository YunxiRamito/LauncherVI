using System.IO;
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
                await InspectMultiplayerAsync(token);
                if (!loaded && !token.IsCancellationRequested) MpError("saveFailed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private void MultiplayerBody_SizeChanged(object sender, SizeChangedEventArgs args) => SizeMultiplayer();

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
        MultiplayerBadge.Text = MpText(server.IsOfficial ? "official" : "community");
        MultiplayerTitle.Text = server.IsOfficial ? "URSA" : server.Name;
        MultiplayerTitle.FontFamily = server.IsOfficial
            ? new FontFamily("ms-appx:///Resources/fonts/RacingSansOne-Regular.ttf#Racing Sans One, Segoe UI")
            : MultiplayerSubtitle.FontFamily;
        MultiplayerSubtitle.Text = server.IsOfficial ? MpText("race") : "FasterMP";
        MultiplayerSummary.Text = MpText(server.IsOfficial ? "free" : "unverified");
        MultiplayerServerName.Text = server.IsOfficial ? "Ursa · " + MpText("race") : server.Name;
        MultiplayerServerHint.Text = server.Address + (saved.LastLaunch == server.Address ? " · " + MpText("last") : "");
        MultiplayerDetails.Content = MpText("details");
        AutomationProperties.SetName(MultiplayerPicker, $"{MpText("server")} · {MultiplayerServerName.Text} · {server.Address}");
        ToolTipService.SetToolTip(MultiplayerPicker, MpText("server"));
        SizeMultiplayer();
        if (!ShellMotion) return;
        var fade = new Storyboard();
        ShellTween(fade, MultiplayerHeading, "Opacity", 0, 1, 240);
        fade.Begin();
    }

    private async Task<string?> ResolveMultiplayerExeAsync(CancellationToken token)
    {
        if (SelectedRepository is not { } repo || !MultiplayerServer.SupportsRepository(repo) ||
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
                : await Task.Run(() => MultiplayerEnvironment.Inspect(exe, server.IsOfficial, token), token);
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

    private (string Action, string Status) MultiplayerLabels() => _mpResult?.Issue switch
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
        MultiplayerHint.Text = name + MpText(labels.Status) + "  ›";
        MultiplayerPicker.IsEnabled = MultiplayerDetails.IsEnabled = !_mpWorking && _mpResult is not null;
        MultiplayerJoin.IsEnabled = MultiplayerStatus.IsEnabled = !_mpWorking && _mpResult is not null;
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
