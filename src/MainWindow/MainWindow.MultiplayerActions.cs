using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void MultiplayerPicker_Click(object sender, RoutedEventArgs e)
    {
        if (_multiplayer.Working || !MpVisible || MainInteractionBlocked || _multiplayer.Result is null) return;
        PlayThemeSound("select");
        var menu = new MenuFlyout();
        var saved = _multiplayer.Snapshot;
        int index = 0;
        foreach (var server in saved.Servers)
        {
            string kind = server.Listing is { } listing ? MultiplayerPopulation(listing) : MpText("community");
            var item = new MenuFlyoutItem { Text = $"{server.Name} · {kind}" };
            AutomationProperties.SetAutomationId(item, $"MultiplayerServer{index++}");
            if (server == saved.Current) item.Icon = new SymbolIcon(Symbol.Accept);
            item.Click += (_, _) => MultiplayerActionAsync("select", token =>
                _multiplayer.SaveAsync(s => s with { Selected = server.Key }, token));
            menu.Items.Add(item);
        }
        if (saved.Servers.Length != 0) menu.Items.Add(new MenuFlyoutSeparator());
        var refresh = new MenuFlyoutItem { Text = MpText("refresh"), Icon = new SymbolIcon(Symbol.Refresh) };
        refresh.Click += (_, _) => MultiplayerActionAsync("refresh", _multiplayer.RefreshAsync);
        menu.Items.Add(refresh);
        var add = new MenuFlyoutItem { Text = MpText("add"), Icon = new SymbolIcon(Symbol.Add) };
        AutomationProperties.SetAutomationId(add, "MultiplayerAddServer");
        add.Click += (_, _) => MultiplayerActionAsync("add", AddMultiplayerServerAsync);
        menu.Items.Add(add);
        if (saved.Current.Listing is { Access: "whitelist" } restricted)
        {
            var access = new MenuFlyoutItem { Text = MpText("application"), Icon = new SymbolIcon(Symbol.Contact) };
            access.Click += (_, _) => MultiplayerActionAsync("access", token => _multiplayer.ShowAccessAsync(restricted, token));
            menu.Items.Add(access);
        }
        if (saved.Current.Listing is null && saved.Current != MultiplayerServer.Empty)
        {
            var remove = new MenuFlyoutItem { Text = MpText("remove"), Icon = new SymbolIcon(Symbol.Remove) };
            AutomationProperties.SetAutomationId(remove, "MultiplayerRemoveServer");
            remove.Click += (_, _) => MultiplayerActionAsync("remove", async token =>
            {
                var result = await MpDialogAsync("remove", saved.Current.Name + " · " + MpText("community") +
                    "\n\n" + MpText("forget"), "remove");
                if (result == ContentDialogResult.Primary)
                    await _multiplayer.SaveAsync(s => s.RemoveCurrent(), token);
            });
            menu.Items.Add(remove);
        }
        menu.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(menu, MpTheme);
        menu.Closed += (_, _) => { if (_mpMenu == menu) _mpMenu = null; };
        _mpMenu = menu;
        menu.ShowAt(MultiplayerPicker);
    }

    private async Task AddMultiplayerServerAsync(CancellationToken token)
    {
        if (Root.XamlRoot is not { } root) return;
        var theme = MpTheme;
        var name = new TextBox { Header = MpText("name"), MaxLength = 48 };
        var address = new TextBox { Header = MpText("address"), MaxLength = 259, PlaceholderText = "play.example.com:30120" };
        AutomationProperties.SetAutomationId(name, "MultiplayerName");
        AutomationProperties.SetAutomationId(address, "MultiplayerAddress");
        var message = LauncherDialog.Text(MpText("unverified"), theme);
        var content = new StackPanel { Spacing = 12, Children = { name, address, message } };
        var dialog = LauncherDialog.Create(root, theme, MpText("add"), content,
            primaryButtonText: MpText("add"), closeButtonText: _text.Get("cancel"), useNativeTitle: true);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var saved = _multiplayer.Snapshot;
            var endpoint = address.Text.Trim();
            bool validName = saved.CanName(name.Text.Trim(), endpoint);
            if (!validName || !MultiplayerServer.IsValidAddress(endpoint) ||
                (saved.LocalOnly().Servers.Length >= 50 && !saved.Servers.Any(s => SameId(s.Address, endpoint))))
            {
                args.Cancel = true;
                message.Text = MpText(validName ? "invalid" : "nameInvalid");
                (validName ? address : name).Focus(FocusState.Programmatic);
            }
        };
        if (await LauncherDialog.TryShowSerializedAsync(dialog, "multiplayer", () => MpVisible, token) == ContentDialogResult.Primary)
            await _multiplayer.SaveAsync(s => s.Add(name.Text.Trim(), address.Text.Trim()), token);
    }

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
        MultiplayerActionAsync("details", async token =>
        {
            var server = _multiplayer.Snapshot.Current;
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
                listing.Access == "whitelist" ? "application" : null);
            if (result == ContentDialogResult.Primary) await _multiplayer.ShowAccessAsync(listing, token);
        });

    private void MultiplayerStatus_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("status", async token =>
        {
            var build = _multiplayer.Result?.Build is int value ? "\nFasterMP · Build " + value : "";
            var result = await MpDialogAsync("environment", (SelectedRepository ?? "") + build + "\n\n" +
                MpText(_multiplayer.Labels().Status), "check", "change");
            token.ThrowIfCancellationRequested();
            if (result == ContentDialogResult.Primary) await _multiplayer.RefreshAsync(token);
            if (result == ContentDialogResult.Secondary) await PickMultiplayerPortAsync();
        });

    private async Task PickMultiplayerPortAsync()
    {
        await NavigateToAsync(ShellPage.Home);
        if (!_closed && _visiblePage == ShellPage.Home && !MainInteractionBlocked)
            OpenRepositoryPicker();
    }

    private void MultiplayerJoin_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("join", async token =>
        {
            switch (_multiplayer.Labels().Action)
            {
                case "refresh": await _multiplayer.RefreshAsync(token); break;
                case "signIn": await SignInMultiplayerAsync(token); break;
                case "game": await PickMultiplayerPortAsync(); break;
                case "workshop": await NavigateToAsync(ShellPage.Workshop); break;
                default: await _multiplayer.JoinAsync(token); break;
            }
        });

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
