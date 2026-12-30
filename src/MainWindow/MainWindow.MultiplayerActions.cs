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
        if (_mpWorking || !MpVisible) return;
        PlayThemeSound("select");
        var menu = new MenuFlyout();
        var saved = _multiplayerStore.Snapshot;
        int index = 0;
        foreach (var server in saved.Servers)
        {
            string label = server.IsOfficial ? "Ursa · " + MpText("official") : server.Name;
            var item = new MenuFlyoutItem { Text = $"{label}   {server.Address}" };
            AutomationProperties.SetAutomationId(item, $"MultiplayerServer{index++}");
            if (server == saved.Current) item.Icon = new SymbolIcon(Symbol.Accept);
            item.Click += (_, _) => MultiplayerActionAsync("select", token =>
                SaveMultiplayerAsync(s => s with { Selected = server.Address }, token));
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var add = new MenuFlyoutItem { Text = MpText("add"), Icon = new SymbolIcon(Symbol.Add) };
        AutomationProperties.SetAutomationId(add, "MultiplayerAddServer");
        add.Click += (_, _) => MultiplayerActionAsync("add", AddMultiplayerServerAsync);
        menu.Items.Add(add);
        if (!saved.Current.IsOfficial)
        {
            var remove = new MenuFlyoutItem { Text = MpText("remove"), Icon = new SymbolIcon(Symbol.Remove) };
            AutomationProperties.SetAutomationId(remove, "MultiplayerRemoveServer");
            remove.Click += (_, _) => MultiplayerActionAsync("remove", async token =>
            {
                var result = await MpDialogAsync("remove", saved.Current.Name + "\n" + saved.Current.Address +
                    "\n\n" + MpText("forget"), "remove");
                if (result == ContentDialogResult.Primary)
                    await SaveMultiplayerAsync(s => s.RemoveCurrent(), token);
            });
            menu.Items.Add(remove);
        }
        menu.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(menu, MpTheme);
        menu.Closed += (_, _) => { if (_mpMenu == menu) _mpMenu = null; };
        _mpMenu = menu;
        menu.ShowAt(MultiplayerPicker);
    }

    private async Task SaveMultiplayerAsync(Func<MultiplayerCatalog, MultiplayerCatalog> change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool saved = await _multiplayerStore.UpdateAsync(change, token);
        token.ThrowIfCancellationRequested();
        if (!saved) { MpError("saveFailed"); return; }
        PlayThemeSound("select");
        await InspectMultiplayerAsync(token);
    }

    private void RecordMultiplayerLaunch(MultiplayerServer server)
    {
        _ = _modules.GameLaunch.RunAsync("multiplayer.history", async () =>
        {
            if (!await _multiplayerStore.UpdateAsync(s => s.Servers.Contains(server)
                ? s with { LastLaunch = server.Address } : s, _modules.GameLaunch.Token)) MpError("saveFailed");
        });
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
            var saved = _multiplayerStore.Snapshot;
            var endpoint = address.Text.Trim();
            if (!MultiplayerServer.ValidName(name.Text.Trim()) || !MultiplayerServer.IsValidAddress(endpoint) ||
                (saved.Servers.Length >= 51 && !saved.Servers.Any(s => SameId(s.Address, endpoint))))
            {
                args.Cancel = true;
                message.Text = MpText("invalid");
                (!MultiplayerServer.ValidName(name.Text.Trim()) ? name : address).Focus(FocusState.Programmatic);
            }
        };
        if (await LauncherDialog.ShowSerializedAsync(dialog, "multiplayer") == ContentDialogResult.Primary)
            await SaveMultiplayerAsync(s => s.Add(name.Text.Trim(), address.Text.Trim()), token);
    }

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
        MultiplayerActionAsync("details", async token =>
        {
            var server = _multiplayerStore.Snapshot.Current;
            var body = server.Name + " · " + server.Address + "\n\n" + MpText(server.IsOfficial ? "description" : "unverified");
            if (server.IsOfficial) body += "\n\nFasterMP · Protocol 11 · Build " + MultiplayerEnvironment.OfficialBuild;
            await MpDialogAsync("details", body);
        });

    private void MultiplayerStatus_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("status", async token =>
        {
            var build = _mpResult?.Build is int value ? "\nFasterMP · Build " + value : "";
            var result = await MpDialogAsync("environment", (SelectedRepository ?? "") + build + "\n\n" +
                MpText(MultiplayerLabels().Status), "check", "change");
            token.ThrowIfCancellationRequested();
            if (result == ContentDialogResult.Primary) await InspectMultiplayerAsync(token);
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
            var server = _multiplayerStore.Snapshot.Current;
            var action = MultiplayerLabels().Action;
            if (action == "game") { await PickMultiplayerPortAsync(); return; }
            if (action == "workshop") { await NavigateToAsync(ShellPage.Workshop); return; }
            if (action == "retry" || _mpExe is not { } exe) { await InspectMultiplayerAsync(token); return; }
            if (MpBusy) { MpError("busy"); return; }
            if (action is "install" or "switch")
            {
                await InstallMultiplayerAsync(server, exe, token);
                return;
            }
            if (!server.IsOfficial && await MpDialogAsync("community", server.Name + "\n" + server.Address +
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
            await LaunchMultiplayerAsync(server, exe);
        });

    private async Task InstallMultiplayerAsync(MultiplayerServer server, string exe, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(exe);
        if (string.IsNullOrEmpty(directory)) { MpError("unsafe"); return; }
        var prompt = MpText("prompt") + "\n\n" + directory;
        if (server.IsOfficial) prompt += "\n\n" + MpText("need214");
        var result = await MpDialogAsync("confirm", prompt, "local", server.IsOfficial ? null : "download");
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
            await MultiplayerComponentInstaller.InstallAsync(directory, source,
                server.IsOfficial ? MultiplayerEnvironment.OfficialBuild : null, token);
        }
        await InspectMultiplayerAsync(token);
    }
}
