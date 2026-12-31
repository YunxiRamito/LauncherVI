using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void MultiplayerPicker_Click(object sender, RoutedEventArgs e)
    {
        if (_mpWorking) return;
        PickMultiplayerPort();
    }

    private void PickMultiplayerPort()
    {
        if (!MpVisible || MainInteractionBlocked || MpBusy) return;
        _mpPickingRepository = true;
        RepositoryPickerPanel.Show(SelectedRepository);
    }

    private void MultiplayerRepositoryClosed()
    {
        if (!_mpPickingRepository) return;
        _mpPickingRepository = false;
        if (!MpVisible || _mpSession is not { } current) return;
        if (!_mpLoading)
        {
            var token = current.Token;
            _ = _modules.GameLaunch.RunAsync("multiplayer.repository", () => InspectMultiplayerAsync(token));
        }
        var target = _mpView == MultiplayerView.Official ? MultiplayerPicker : MpActiveRepo;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (MpVisible && _mpSession == current && !MainInteractionBlocked) target.Focus(FocusState.Programmatic);
        });
    }

    private async Task<bool> SaveMultiplayerAsync(Func<MultiplayerCatalog, MultiplayerCatalog> change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool saved = await _multiplayerStore.UpdateAsync(change, token);
        token.ThrowIfCancellationRequested();
        if (!saved) { MpError("saveFailed"); return false; }
        PlayThemeSound("select");
        _mpActiveKey = _multiplayerStore.Snapshot.Current.Key;
        await InspectMultiplayerAsync(token);
        return true;
    }

    private void RecordMultiplayerLaunch(MultiplayerServer server)
    {
        _ = _modules.GameLaunch.RunAsync("multiplayer.history", async () =>
        {
            if (!await _multiplayerStore.UpdateAsync(s => s.Servers.Any(item => item.Key == server.Key)
                ? s with { LastLaunch = server.Key } : s, _modules.GameLaunch.Token)) MpError("saveFailed");
        });
    }

    private async Task AddMultiplayerServerAsync(string endpoint, CancellationToken token)
    {
        if (Root.XamlRoot is not { } root) return;
        var saved = _multiplayerStore.Snapshot;
        if (saved.Servers.FirstOrDefault(item => item.Listing is null && SameId(item.Address, endpoint)) is { } known)
        {
            if (!await SaveMultiplayerAsync(s => s with { Selected = known.Key }, token)) return;
        }
        else
        {
            if (saved.LocalOnly().Servers.Length >= 50) { SetMultiplayerProblem("fullList"); return; }
            var theme = MpTheme;
            var name = new TextBox { MaxLength = 48, Header = MpText("name") };
            AutomationProperties.SetAutomationId(name, "MultiplayerName");
            AutomationProperties.SetName(name, MpText("name"));
            var message = LauncherDialog.Text(MpText("unverified"), theme);
            var content = new StackPanel { Spacing = 12, Children = { name, message } };
            var dialog = LauncherDialog.Create(root, theme, MpText("customName"), content,
                primaryButtonText: MpText("continue"), closeButtonText: _text.Get("cancel"), useNativeTitle: true);
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (_multiplayerStore.Snapshot.CanName(name.Text.Trim(), endpoint)) return;
                args.Cancel = true;
                message.Text = MpText("nameInvalid");
                name.Focus(FocusState.Programmatic);
            };
            if (await LauncherDialog.ShowSerializedAsync(dialog, "multiplayer") != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            if (!await SaveMultiplayerAsync(s => s.Add(name.Text.Trim(), endpoint), token)) return;
        }
        MpAddress.Text = MpSearch.Text = "";
        token.ThrowIfCancellationRequested();
        if (MpTarget.Key == _mpActiveKey && _mpResult is not null) await JoinSelectedMultiplayerAsync(token);
    }

    private void MpRemove_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("remove", async token =>
        {
            var current = MpTarget;
            if (current.Listing is not null || current == MultiplayerServer.Empty) return;
            var result = await MpDialogAsync("remove", current.Name + " · " + MpText("community") +
                "\n\n" + MpText("forget"), "remove");
            if (result != ContentDialogResult.Primary) return;
            if (await SaveMultiplayerAsync(s => s.Current.Key == current.Key ? s.RemoveCurrent() : s, token))
                _mpActiveKey = null;
        });

    private Task<ContentDialogResult> MpDialogAsync(string title, string message, string? primary = null,
        string? secondary = null)
    {
        if (!MpVisible || Root.XamlRoot is not { } root) return Task.FromResult(ContentDialogResult.None);
        var theme = MpTheme;
        var dialog = LauncherDialog.Create(root, theme, MpText(title), LauncherDialog.Scroll(LauncherDialog.Text(message, theme)),
            primaryButtonText: primary is null ? null : MpText(primary),
            secondaryButtonText: secondary is null ? null : MpText(secondary),
            closeButtonText: _text.Get(primary is null ? "close" : "cancel"), defaultButton: ContentDialogButton.Close);
        return LauncherDialog.ShowSerializedAsync(dialog, "multiplayer");
    }

    private void MultiplayerDetails_Click(object sender, RoutedEventArgs e) =>
        ShowMultiplayerDetails(MpTarget);

    private void ShowMultiplayerDetails(MultiplayerServer server) =>
        MultiplayerActionAsync("details", async token =>
        {
            if (server.Listing is not { } listing)
            {
                await MpDialogAsync("details", server.Name + " · " + MpText("community") + "\n\n" + MpText("unverified"));
                return;
            }
            string body = string.Join("\n\n", new[]
            {
                server.Name + " · " + MultiplayerPopulation(listing) + " · " + MpText(listing.Access),
                MpLocal(listing.Summary), MpLocal(listing.Announcement) is { Length: > 0 } notice
                    ? MpText("notice") + "\n" + notice : "",
                MpLocal(listing.Description), MpLocal(listing.Rules),
                MpText("repos") + "\n" + string.Join(" / ", listing.Repos),
                "FasterMP · Protocol " + listing.Protocol + " · Build " + string.Join(" / ", listing.Builds),
                string.Join(" / ", listing.RequiredPacks)
            }.Where(value => value.Length > 0));
            var result = await MpDialogAsync("details", MultiplayerListing.SafeText(body),
                listing.Access == "whitelist" ? "application" : null);
            if (result == ContentDialogResult.Primary) await ShowAccessAsync(listing, token);
        });

    private async Task RefreshListingAsync(CancellationToken token)
    {
        PaintMultiplayer("checking");
        await LoadMultiplayerDirectoryAsync(token);
        await InspectMultiplayerAsync(token);
        if (_mpUnavailable) MpError("unavailable");
    }

    private void MultiplayerStatus_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("status", async token =>
        {
            var build = _mpResult?.Build is int value ? "\nFasterMP · Build " + value : "";
            var result = await MpDialogAsync("environment", (SelectedRepository ?? "") + build + "\n\n" +
                MpText(MultiplayerLabels().Status), "check", "change");
            token.ThrowIfCancellationRequested();
            if (result == ContentDialogResult.Primary) await RefreshListingAsync(token);
            if (result == ContentDialogResult.Secondary) PickMultiplayerPort();
        });

    private void MultiplayerJoin_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("join", JoinSelectedMultiplayerAsync);

    private async Task JoinSelectedMultiplayerAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = MpTarget;
        var action = MultiplayerLabels().Action;
        if (action == "checking") return;
        if (action == "refresh") { await RefreshListingAsync(token); return; }
        if (action == "signIn") { await SignInMultiplayerAsync(token); return; }
        if (server.Listing is { Joinable: false } or { Supported: false }) return;
        if (action == "game") { PickMultiplayerPort(); return; }
        if (action == "workshop") { await NavigateToAsync(ShellPage.Workshop); return; }
        if (action == "retry" || _mpExe is not { } exe) { await InspectMultiplayerAsync(token); return; }
        if (MpBusy) { MpError("busy"); return; }
        if (action is "install" or "switch")
        {
            await InstallMultiplayerAsync(server, exe, token);
            return;
        }
        if (server.Listing is null && await MpDialogAsync("community", server.Name + "\n" + MpText("unverified") +
            "\n\n" + MpText("trust"), "join") != ContentDialogResult.Primary) return;
        token.ThrowIfCancellationRequested();
        if (MpBusy || !SameId(exe, await ResolveMultiplayerExeAsync(token) ?? ""))
        {
            MpError("recheck");
            await InspectMultiplayerAsync(token);
            return;
        }
        token.ThrowIfCancellationRequested();
        PaintMultiplayer("progress");
        if (server.Listing is { Access: "whitelist" } restricted && !await ShowAccessAsync(restricted, token, joining: true))
            return;
        token.ThrowIfCancellationRequested();
        server = await MultiplayerClient.ConnectAsync(server, _mpResult?.Build ?? 0, token);
        token.ThrowIfCancellationRequested();
        await LaunchMultiplayerAsync(server, exe);
    }

    private async Task InstallMultiplayerAsync(MultiplayerServer server, string exe, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(directory)) { MpError("unsafe"); return; }
        var prompt = MpText("prompt") + "\n\n" + directory;
        int? required = server.Listing?.Builds switch
        {
            null => null,
            var builds when !builds.Contains(215) => 214,
            var builds when !builds.Contains(214) => 215,
            _ => null
        };
        if (required == 214) prompt += "\n\n" + MpText("need214");
        var result = await MpDialogAsync("confirm", prompt, "local", required == 214 ? null : "download");
        if (result == ContentDialogResult.None) return;
        token.ThrowIfCancellationRequested();
        string? source = null;
        if (result == ContentDialogResult.Primary)
        {
            var picker = new FileOpenPicker { FileTypeFilter = { ".zip" } };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return;
            source = file.Path;
        }
        token.ThrowIfCancellationRequested();
        using (var operation = _portOperation.TryEnter())
        {
            if (operation is null || MpBusy || _jobs.Active().Count > 0) { MpError("busy"); return; }
            if (!SameId(exe, await ResolveMultiplayerExeAsync(token) ?? "")) { MpError("recheck"); return; }
            token.ThrowIfCancellationRequested();
            PaintMultiplayer("prepare");
            await MultiplayerComponentInstaller.InstallAsync(directory, source, required, token);
        }
        await InspectMultiplayerAsync(token);
    }
}
