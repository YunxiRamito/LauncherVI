using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void MultiplayerPicker_Click(object sender, RoutedEventArgs e)
    {
        if (_multiplayer.Working || _multiplayer.PageToken.IsCancellationRequested) return;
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
        var current = _multiplayer.PageToken;
        if (!MpVisible || current.IsCancellationRequested) return;
        _multiplayer.Recheck();
        var target = _mpView == MultiplayerView.Official ? MultiplayerPicker : MpActiveRepo;
        int generation = _mpViewGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (MpVisible && _multiplayer.PageToken == current && !current.IsCancellationRequested &&
                _mpViewGeneration == generation && !MainInteractionBlocked && target.IsLoaded && target.IsEnabled)
                target.Focus(FocusState.Programmatic);
        });
    }

    private async Task AddMultiplayerServerAsync(string endpoint, CancellationToken token)
    {
        if (Root.XamlRoot is not { } root) return;
        var saved = _multiplayer.Snapshot;
        if (saved.Servers.FirstOrDefault(item => item.Listing is null && SameId(item.Address, endpoint)) is { } known)
        {
            if (!await _multiplayer.SelectAsync(known, token)) return;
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
                if (_multiplayer.Snapshot.CanName(name.Text.Trim(), endpoint)) return;
                args.Cancel = true;
                message.Text = MpText("nameInvalid");
                name.Focus(FocusState.Programmatic);
            };
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "multiplayer", () => MpVisible &&
                _mpView == MultiplayerView.Explore && token == _multiplayer.PageToken, token) != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            if (!await _multiplayer.SaveAsync(s => s.Add(name.Text.Trim(), endpoint), token)) return;
        }
        MpAddress.Text = MpSearch.Text = "";
        token.ThrowIfCancellationRequested();
        if (_multiplayer.Target.Listing is null && SameId(_multiplayer.Target.Key, endpoint) &&
            _multiplayer.Selected(_multiplayer.Target.Key)) await JoinSelectedMultiplayerAsync(token);
    }

    private void MpRemove_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("remove", async token =>
        {
            var current = _multiplayer.Target;
            if (current.Listing is not null || current == MultiplayerServer.Empty) return;
            var result = await MpDialogAsync("remove", current.Name + " · " + MpText("community") +
                "\n\n" + MpText("forget"), "remove");
            if (result != ContentDialogResult.Primary) return;
            if (await _multiplayer.SaveAsync(s => s.Current.Key == current.Key ? s.RemoveCurrent() : s, token))
                _mpActiveKey = null;
        });

    private async Task<ContentDialogResult> MpDialogAsync(string title, string message, string? primary = null,
        string? secondary = null, Func<bool>? current = null, CancellationToken? cancellation = null)
    {
        if (!MpVisible || Root.XamlRoot is not { } root) return ContentDialogResult.None;
        var theme = MpTheme;
        var dialog = LauncherDialog.Create(root, theme, MpText(title), LauncherDialog.Scroll(LauncherDialog.Text(message, theme)),
            primaryButtonText: primary is null ? null : MpText(primary),
            secondaryButtonText: secondary is null ? null : MpText(secondary),
            closeButtonText: _text.Get(primary is null ? "close" : "cancel"), defaultButton: ContentDialogButton.Close);
        return await LauncherDialog.TryShowSerializedAsync(dialog, "multiplayer",
            () => MpVisible && current?.Invoke() != false, cancellation ?? _multiplayer.PageToken) ?? ContentDialogResult.None;
    }

    private void MultiplayerDetails_Click(object sender, RoutedEventArgs e) =>
        ShowMultiplayerDetails(_multiplayer.Target);

    private void ShowMultiplayerDetails(MultiplayerServer server) =>
        MultiplayerActionAsync("details", async token =>
        {
            bool Current() => token == _multiplayer.PageToken && _multiplayer.Contains(server);
            if (!Current()) return;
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
                "FasterMP · Protocol " + listing.Protocol + " · Build " + string.Join(" / ", listing.AllowedBuilds),
                string.Join(" / ", listing.RequiredPacks)
            }.Where(value => value.Length > 0));
            var result = await MpDialogAsync("details", MultiplayerListing.SafeText(body),
                listing.Access == "whitelist" ? "application" : null, current: Current, cancellation: token);
            if (result == ContentDialogResult.Primary && Current()) await _multiplayer.ShowAccessAsync(server, token);
        });

    private void MultiplayerStatus_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("status", async token =>
        {
            var build = _multiplayer.Result?.Build is int value ? "\nFasterMP · Build " + value : "";
            var result = await MpDialogAsync("environment", (SelectedRepository ?? "") + build + "\n\n" +
                MpText(_multiplayer.Labels().Status), "check", "change");
            token.ThrowIfCancellationRequested();
            if (result == ContentDialogResult.Primary) await _multiplayer.RefreshAsync(token);
            if (result == ContentDialogResult.Secondary) PickMultiplayerPort();
        });

    private void MultiplayerJoin_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, MultiplayerJoin) ? _mpView != MultiplayerView.Official :
            _mpView != MultiplayerView.Explore || _mpActiveKey is null || !_multiplayer.Selected(_mpActiveKey)) return;
        MultiplayerActionAsync("join", JoinSelectedMultiplayerAsync);
    }

    private async Task JoinSelectedMultiplayerAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (_multiplayer.Labels().Action)
        {
            case "checking": return;
            case "refresh": await _multiplayer.RefreshAsync(token); break;
            case "signIn": await SignInMultiplayerAsync(token); break;
            case "game": PickMultiplayerPort(); break;
            case "workshop": await NavigateToAsync(ShellPage.Workshop); break;
            default: await _multiplayer.JoinAsync(token); break;
        }
    }

    private async Task<bool> TrustMultiplayerAsync(MultiplayerServer server, CancellationToken token) =>
        await MpDialogAsync("community", server.Name + "\n" + MpText("unverified") +
            "\n\n" + MpText("trust"), "join", cancellation: token) == ContentDialogResult.Primary;

    private async Task<MultiplayerSource?> PickMultiplayerSourceAsync(string directory, bool localOnly, CancellationToken token)
    {
        var prompt = MpText("prompt") + "\n\n" + directory;
        if (localOnly) prompt += "\n\n" + MpText("need214");
        var result = await MpDialogAsync("confirm", prompt, "local", localOnly ? null : "download", cancellation: token);
        if (result == ContentDialogResult.None) return null;
        token.ThrowIfCancellationRequested();
        string? source = null;
        if (result == ContentDialogResult.Primary)
        {
            var picker = new FileOpenPicker { FileTypeFilter = { ".zip" } };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrEmpty(file.Path)) return null;
            source = file.Path;
        }
        token.ThrowIfCancellationRequested();
        return new(source);
    }
}
