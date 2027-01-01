using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool LobbyInteractive => MpVisible && !MainInteractionBlocked && !_multiplayer.Working &&
        !_multiplayer.PageToken.IsCancellationRequested;

    private void E5Join_Click(object sender, RoutedEventArgs args)
    {
        if (!LobbyInteractive || !_multiplayer.PrimaryEnabled) return;
        switch (_multiplayer.Labels().Action)
        {
            case "game":
                MultiplayerActionAsync("download", DownloadLobbyClientAsync);
                break;
            case "workshop":
                MultiplayerActionAsync("pack", ManageLobbyPackAsync);
                break;
            case "retry":
                MpError(_multiplayer.Labels().Status);
                _multiplayer.Recheck();
                break;
            case "signIn":
                MultiplayerActionAsync("signIn", _multiplayer.SignInAsync);
                break;
            case "install":
            case "switch":
            case "join":
                MultiplayerActionAsync("join", _multiplayer.JoinAsync);
                break;
        }
    }

    private async Task DownloadLobbyClientAsync(CancellationToken token)
    {
        if (MpBusy) { MpError("busy"); return; }
        if (_multiplayer.CaptureClientAction() is not { } client) { MpError("recheck"); return; }
        var dialog = LobbyMessage(MpText("game"), MpText("confirmClient"), MpText("game"));
        if (await ShowLobbyDialogAsync(dialog, token, client.Current) != ContentDialogResult.Primary) return;
        if (!client.Current() || !_multiplayer.ClientCurrent(client.Repo)) { MpError("recheck"); return; }
#if DEBUG
        if (_listener.NotificationProbe) return;
#endif
        PaintMultiplayer("prepare");
        try { await RunLaunchFlowAsync(client: client); }
        finally { if (client.Current()) _multiplayer.Recheck(); }
    }

    private async Task ManageLobbyPackAsync(CancellationToken token)
    {
        if (MpBusy) { MpError("busy"); return; }
        if (_multiplayer.CaptureClientAction() is not { Target: { } target } client) { MpError("recheck"); return; }
        bool Current() => client.Current() && target.Matches(_settingsSession.Current.FindInstalled(client.Repo));
        if (!Current()) { MpError("recheck"); return; }
        try
        {
            await _modules.Workshop.RunAsync("multiplayer.pack", async () =>
            {
                await PreferencesPane.ManageOnlinePackAsync(target.Repo, target.Version, target.Directory, Current, token);
            });
        }
        finally { if (client.Current()) _multiplayer.Recheck(); }
    }

    private void E5Profile_Click(object sender, RoutedEventArgs args)
    {
        if (LobbyInteractive) GreetingAvatarMenu.ShowAt(E5Profile);
    }

    private async Task SignInMultiplayerAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_network.AccountsDisabled || _network.ManualOffline || _account is not null || _signIn.Busy)
        {
            ShowLauncherNotice("multiplayer.login", _text.Get("noticeAccount"), _text.Get(
                _network.AccountsDisabled ? "accountIpDisabled" : _signIn.Busy ? "accountWaiting" : "accountUnavailable"));
            return;
        }
        await _modules.Account.RunAsync("account.multiplayer", () => SignInAccountAsync(token));
    }

    private CancellationTokenSource? _pickerIcons;
    private readonly SemaphoreSlim _pickerIconSlots = new(3);

    private void E5Server_Click(object sender, RoutedEventArgs args)
    {
        if (!LobbyInteractive || _multiplayer.Result is null || ServerPickerPanel.IsOpen) return;
        if (_pickerPalettePending) ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        var snapshot = _multiplayer.Snapshot;
        var token = _multiplayer.PageToken;
        Action Guard(Action action) => () =>
        {
            if (LobbyInteractive && token == _multiplayer.PageToken &&
                ReferenceEquals(snapshot, _multiplayer.Snapshot)) action();
        };

        var rows = new List<MultiplayerPickerEntry>();
        foreach (var server in snapshot.Servers)
        {
            var listing = server.Listing;
            var presence = MultiplayerPresence.From(listing);
            rows.Add(new MultiplayerPickerEntry
            {
                Index = rows.Count,
                Title = MultiplayerListing.SafeText(server.Name),
                Summary = listing is null ? MpText("community") : MpLocal(listing.Summary).Trim(),
                Last = server.Key == snapshot.LastLaunch ? MpText("last") : "",
                Current = ReferenceEquals(server, _multiplayer.Target),
                Status = presence.Text(MpText, _highContrast),
                AccessibleStatus = presence.Accessible(MpText),
                Presence = presence,
                Select = Guard(() => MultiplayerActionAsync("select", ct => _multiplayer.SelectAsync(server, ct))),
                LoadIcon = listing?.IconUri is null ? null : row => LoadPickerIcon(listing, row)
            });
        }

        var commands = new MultiplayerPickerPanel.Commands(
            Guard(() => MultiplayerActionAsync("refresh", _multiplayer.RefreshAsync)),
            () => _ = _modules.Theme.CancelOwnedAsync("lobby.picker.close", ref _pickerIcons));
        ServerPickerPanel.Show(E5Join, rows, commands, MpText, _text.Get("repositoryPickerNoMatch"), _text.Get("close"),
            !ShellMotion || _reduceMotion || _highContrast);
    }

    private void LoadPickerIcon(MultiplayerListing listing, MultiplayerPickerEntry row)
    {
        if (_highContrast || _network.ManualOffline || !ServerPickerPanel.IsOpen || !MpVisible) return;
        var source = _pickerIcons ??= CancellationTokenSource.CreateLinkedTokenSource(_multiplayer.PageToken,
            _modules.Theme.Token, _network.NetworkToken);
        var token = source.Token;
        _ = _modules.Theme.RunAsync("lobby.picker.icon", async () =>
        {
            await _pickerIconSlots.WaitAsync(token);
            try
            {
                var image = await LobbyIconAsync(listing, token);
                if (image is not null && !token.IsCancellationRequested && source == _pickerIcons && ServerPickerPanel.IsOpen)
                    row.SetIcon(image);
            }
            finally { _pickerIconSlots.Release(); }
        });
    }

    private async Task RemoveLobbyServerAsync(CancellationToken token)
    {
        var server = _multiplayer.Target;
        if (server == MultiplayerServer.Empty || server.Listing is not null) return;
        var dialog = LobbyMessage(MpText("remove"), server.Name + "\n" + MpText("forget"), MpText("remove"));
        if (await ShowLobbyDialogAsync(dialog, token) == ContentDialogResult.Primary &&
            ReferenceEquals(_multiplayer.Target, server))
            await _multiplayer.SaveAsync(catalog => catalog.RemoveCurrent(), token);
    }

    private void E5Details_Click(object sender, RoutedEventArgs args)
    {
        if (LobbyInteractive) MultiplayerActionAsync("details", ShowLobbyDetailsAsync);
    }

    private async Task ShowLobbyDetailsAsync(CancellationToken token)
    {
        var server = _multiplayer.Target;
        if (server == MultiplayerServer.Empty) return;
        var entry = server.Listing;
        var parts = new List<string>();
        if (entry is null) parts.Add(MpText("unverified"));
        else
        {
            parts.Add(MultiplayerPresence.From(entry).Accessible(MpText) + " · " + MpText(entry.Access));
            parts.Add(MpLocal(entry.Summary));
            parts.Add(MpLocal(entry.Description));
            parts.Add("FasterMP · P" + entry.Protocol + " · Build " + string.Join(" / ", entry.Builds));
            if (entry.RequiredPacks.Length != 0)
                parts.Add(string.Join(" · ", entry.RequiredPacks.Select(MultiplayerListing.SafeText)));
            if (MpLocal(entry.Rules) is { Length: > 0 } rules) parts.Add(MpText("rules") + "\n" + rules);
        }
        parts.Add(MpText("environment") + "\n" + MpText(_multiplayer.Labels().Status));
        var text = string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct());
        var alternate = entry?.Access == "whitelist" ? MpText("application") : entry is null ? MpText("remove") : null;
        var dialog = LobbyMessage(server.Name, text, alternate);
        var answer = await ShowLobbyDialogAsync(dialog, token);
        if (!ReferenceEquals(server, _multiplayer.Target)) return;
        if (answer != ContentDialogResult.Primary || alternate is null) return;
        if (entry is null) await RemoveLobbyServerAsync(token);
        else await _multiplayer.ShowAccessAsync(server, token);
    }

    private void E5News_Click(object sender, RoutedEventArgs args)
    {
        if (!LobbyInteractive) return;
        MultiplayerActionAsync("news", async token =>
        {
            string text = MpLocal(_multiplayer.Target.Listing?.Announcement);
            await ShowLobbyDialogAsync(LobbyMessage(MpText("notice"),
                string.IsNullOrWhiteSpace(text) ? MpText("noNotice") : text), token);
        });
    }

    private ContentDialog LobbyMessage(string title, string message, string? primary = null, string? secondary = null) =>
        LauncherDialog.Create(Root.XamlRoot, MpTheme, title, LauncherDialog.Text(message, MpTheme, fontSize: 14),
            primary, secondary, _text.Get(primary is null ? "close" : "cancel"), ContentDialogButton.Close,
            useNativeTitle: true);

    private async Task<ContentDialogResult?> ShowLobbyDialogAsync(ContentDialog dialog, CancellationToken token,
        Func<bool>? current = null)
    {
        bool Active() => MpVisible && !token.IsCancellationRequested && current?.Invoke() != false;
        var answer = await LauncherDialog.TryShowSerializedAsync(dialog, "multiplayer", Active, token);
        return Active() ? answer : null;
    }

    private async Task<bool> TrustMultiplayerAsync(MultiplayerServer server, CancellationToken token) =>
        await ShowLobbyDialogAsync(LobbyMessage(server.Name, MpText("trust"), MpText("join")), token)
            == ContentDialogResult.Primary;

    private async Task<MultiplayerSource?> PickMultiplayerSourceAsync(string directory, bool requires214,
        CancellationToken token)
    {
        var prompt = requires214 ? MpText("need214") + "\n" + MpText("prompt") : MpText("prompt");
        bool allowDownload = !requires214 && !_network.ManualOffline;
        var dialog = LobbyMessage(MpText("install"), prompt + "\n\n" + directory,
            MpText("local"), allowDownload ? MpText("download") : null);
        var result = await ShowLobbyDialogAsync(dialog, token);
        string? archive = null;
        if (result == ContentDialogResult.Primary)
        {
            var picker = new FileOpenPicker { FileTypeFilter = { ".zip" } };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            token.ThrowIfCancellationRequested();
            if (file is null || string.IsNullOrWhiteSpace(file.Path)) return null;
            archive = file.Path;
        }
        else if (!allowDownload || result != ContentDialogResult.Secondary) return null;
        var confirm = LobbyMessage(MpText("install"), (archive ?? MpText("download")) + "\n\n" + directory, MpText("confirm"));
        return await ShowLobbyDialogAsync(confirm, token) == ContentDialogResult.Primary ? new(archive) : null;
    }

    private async Task<bool> ShowMultiplayerStatusAsync(MultiplayerListing listing, MultiplayerApplication state,
        bool canApply, Func<bool> current, CancellationToken token)
    {
        var lines = new List<string> { MpLocal(listing.Name), MpText(state.Status) };
        if (!string.IsNullOrWhiteSpace(state.Reason)) lines.Add(MultiplayerListing.SafeText(state.Reason));
        void AddTime(string key, long? value)
        {
            if (value is >= 0 and <= 253402300799999L)
                lines.Add(MpText(key) + " · " + DateTimeOffset.FromUnixTimeMilliseconds(value.Value).ToLocalTime().ToString("g"));
        }
        AddTime("expires", state.ExpiresAt);
        AddTime("reapply", state.ReapplyAt);
        if (!listing.AcceptApplications) lines.Add(MpText("applicationsClosed"));
        var dialog = LobbyMessage(MpText("application"), string.Join("\n\n", lines), canApply ? MpText("apply") : null);
        return await ShowLobbyDialogAsync(dialog, token, current) == ContentDialogResult.Primary;
    }

    private async Task<string[]?> AskMultiplayerAnswersAsync(MultiplayerListing listing, Func<bool> current,
        CancellationToken token)
    {
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(LauncherDialog.Text(MpLocal(listing.Name), MpTheme));
        if (MpLocal(listing.Rules) is { Length: > 0 } rules) body.Children.Add(LauncherDialog.Text(rules, MpTheme));
        var fields = new List<TextBox>();
        foreach (var question in listing.Questions ?? [])
        {
            string prompt = MultiplayerListing.SafeText(question);
            var field = new TextBox { Header = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
                MaxLength = 1000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
            AutomationProperties.SetName(field, prompt);
            AutomationProperties.SetAutomationId(field, "E5Answer" + fields.Count);
            fields.Add(field);
            body.Children.Add(field);
        }
        var agree = new CheckBox { Content = MpText("agree") };
        AutomationProperties.SetAutomationId(agree, "E5AcceptRules");
        body.Children.Add(agree);
        var dialog = LauncherDialog.Create(Root.XamlRoot, MpTheme, MpText("application"), body, MpText("submit"),
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        void Update() => dialog.IsPrimaryButtonEnabled = agree.IsChecked == true &&
            fields.All(f => !string.IsNullOrWhiteSpace(f.Text)) && current();
        foreach (var field in fields) field.TextChanged += (_, _) => Update();
        agree.Checked += (_, _) => Update();
        agree.Unchecked += (_, _) => Update();
        Update();
        if (await ShowLobbyDialogAsync(dialog, token, current) != ContentDialogResult.Primary) return null;
        return fields.Select(f => f.Text.Trim()).ToArray();
    }
}
