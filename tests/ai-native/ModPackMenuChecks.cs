using System.Globalization;
using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

// An isolated data-only installation. The real flyout must reach the same verified
// configuration dialog as a single Mod, without dispatching a component operation.
public sealed partial class ModsPane
{
    internal static async Task CheckPackMenuAsync(Window window)
    {
        const string id = "community.vi-gangnamstyle";
        const string declaration = "mods/vi_dance/community.vi-gangnamstyle.vi-menu.json";
        const string config = "mods/vi_dance/config.ini";
        string data = Path.Combine(Program.Root, "fixture");
        if (LauncherPaths.DataDir != data || File.Exists(Path.Combine(data, "workshop-installed.json")))
            throw new InvalidOperationException("Expected a fresh, isolated workshop registry.");
        string root = Path.Combine(data, "build");
        Directory.CreateDirectory(Path.Combine(root, "mods", "vi_dance"));
        File.WriteAllText(Path.Combine(root, declaration), """
            {"schema":1,"fields":[{"key":"active","type":"toggle","label":{"en":"Active"},"default":false,
              "binding":{"format":"ini","file":"mods/vi_dance/config.ini","key":"flag","trueValue":"on","falseValue":"off"}}]}
            """);
        File.WriteAllText(Path.Combine(root, config), "flag=on");
        var build = new InstalledBuild { Repo = "fixture/port", Version = "1", BuildId = "test", Directory = root };
        string[] files = [declaration, config];
        var registry = LauncherWorkshopRegistry.Default();
        registry.Save([new WorkshopInstalledRecord
        {
            Id = id, Kind = "mod", SourceType = "workshop", Version = "1", Enabled = true,
            InstalledPath = root, TargetRepo = build.Repo, TargetVersion = build.Version, TargetBuildId = build.BuildId,
            PackLayout = "mods-dir", PackComponents = [new("core", "1", new string('a', 64), false, [.. files], "", [])],
            Files = [.. files], FileHashes = files.ToDictionary(f => f,
                f => LauncherWorkshopStore.ComputeFileSha256(Path.Combine(root, f)))
        }]);
        var mod = registry.ReadInventory().Single();
        var palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), false, false);
        var pane = new ModsPane
        {
            DialogTheme = LauncherDialogTheme.FromPalette(palette, true),
            _configurableRows = ModConfigSession.ConfigurableRows([mod]),
            ManagePackAsync = (_, _) => throw new InvalidOperationException("Unexpected component action.")
        };
        var runtime = Program.Runtime;
        pane.AttachServices(runtime.UpdateCoordinator, runtime.PortOperation,
            new(() => runtime.Settings, LauncherSettingsStore.ReloadLive, LauncherSettingsStore.TryCommit,
                LauncherSettingsChanges.PersistSaveSelection, () => runtime.Settings.DiskRevision));
        using (var exclusive = runtime.PortOperation.TryEnter() ?? throw new InvalidOperationException("fixture already busy"))
        {
            if (LauncherWorkshopStore.TryBeginModUpdate() != null)
                throw new InvalidOperationException("Workshop bypassed the launch lease.");
        }
        using (LauncherWorkshopStore.TryBeginModUpdate() ?? throw new InvalidOperationException("Update lease unavailable"))
        {
            if (runtime.PortOperation.TryEnter() != null)
                throw new InvalidOperationException("Launch bypassed the workshop lease.");
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<IDisposable> pending;
        using (await runtime.UpdateCoordinator.AcquireRepoWriteLockAsync(build.Repo, timeout.Token))
        {
            pending = LauncherWorkshopStore.AcquireRepoWriteLock(build.Repo, timeout.Token);
            if (pending.IsCompleted) throw new InvalidOperationException("Workshop did not share the repository lock.");
        }
        (await pending).Dispose();
        if (LauncherWorkshopStore.IsModVersionSkipped(id, "test") || !pane._access.SkipModVersion(id, "test") ||
            !LauncherWorkshopStore.IsModVersionSkipped(id, "test"))
            throw new InvalidOperationException("Workshop did not observe committed preferences.");
        Program.Record("PASS workshop and application share leases and committed preferences");
        var text = new LauncherText(CultureInfo.GetCultureInfo("en"), "en");
        pane.ApplyLocalization(text);
        pane._folders.Add(new("Test", Path.Combine(root, "mods"), build));
        var actions = pane.BuildModActions("test", mod, pane.HealthOf(mod), out var manage, out var more);
        pane.RefreshPackButton(mod, manage);
        if (!manage.IsEnabled || AutomationProperties.GetAutomationId(manage) != "ModPackManage_test")
            throw new InvalidOperationException("The component manager was displaced.");
        var menu = ((MenuFlyout)more.Flyout).Items.OfType<MenuFlyoutItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == "ModMenu_test");
        window.Content = new StackPanel { Children = { actions, pane } };
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1040, 760));
        window.AppWindow.Show(false);
        await AiChatDrawerPane.Until(() => pane.IsLoaded && more.IsLoaded, "Mod pack actions loaded");
        AiChatDrawerPane.Press(more);
        await AiChatDrawerPane.Until(() => menu.IsLoaded && menu.IsEnabled && menu.Text == text.Get("modsMenu"),
            "More offers the verified pack menu");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(menu);
        if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("The menu item cannot be invoked.");
        invoke.Invoke();
        ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(pane.XamlRoot)
            .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault();
        await AiChatDrawerPane.Until(() => Dialog() is { IsLoaded: true } d &&
            AutomationProperties.GetAutomationId(d) == "ModSettingsDialog", "pack opens the installed Mod settings");
        await AiChatDrawerPane.ClickDialogAsync(Dialog()!, false);
        await AiChatDrawerPane.Until(() => !pane._modActionBusy && Dialog() is null, "pack menu released its action");
        if (File.ReadAllText(Path.Combine(root, config)) != "flag=on")
            throw new InvalidOperationException("Cancel changed the configuration.");
        await pane.CheckOrdinaryMenuAsync((StackPanel)window.Content, build, mod, text, Dialog);
        foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            var locale = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            pane.ApplyLocalization(locale);
            void Show(ModRollbackResult result, string expected)
            {
                pane.ShowRollbackResult(result, "1.0");
                pane.UpdateLayout();
                if (pane.StatusText.Text != expected || pane.StatusText.Visibility != Visibility.Visible ||
                    !pane.StatusText.IsLoaded || pane.StatusText.ActualHeight <= 0)
                    throw new InvalidOperationException($"Rollback status {language} {pane.StatusText.Text}");
            }
            Show(new(false, "locked"), string.Format(locale.Get("modsRollbackFailed"), "locked"));
            Show(new(true, "", "1.1", "2.0"), string.Format(locale.Get("modsRollbackSuccess"), "1.1", "2.0"));
            Show(new(true, ""), string.Format(locale.Get("modsRollbackSkipFailed"), "1.0"));
            Program.Record($"PASS {language} rollback failure, skipped version and rejected preference");
        }
        await WorkshopPane.CheckUrsaUpgradeReviewAsync(window, pane.DialogTheme, text, root);
    }

    private async Task CheckOrdinaryMenuAsync(StackPanel host, InstalledBuild build,
        WorkshopInstalledRecord pack, LauncherText text, Func<ContentDialog?> dialog)
    {
        // Match the five groups and twenty inputs of Police Ecology Optimize 1.57.
        const string id = "fixture.grouped";
        string declaration = $"mods/{id}.vi-menu.json";
        var groups = Enumerable.Range(0, 5).Select(g => new
        {
            key = $"group{g}", type = "group", label = new { en = $"Group {g}" }, expanded = true,
            fields = Enumerable.Range(g * 4, 4).Select(i => new
            {
                key = $"option{i}", type = "toggle", label = new { en = $"Option {i}" }, @default = false
            })
        });
        WorkshopInstalledRecord Install(string name, string file, string content)
        {
            string path = Path.Combine(build.Directory, file);
            File.WriteAllText(path, content);
            return new()
            {
                Id = name, Kind = "mod", SourceType = "workshop", Enabled = true, Version = "1.57",
                InstalledPath = build.Directory, TargetRepo = build.Repo, TargetVersion = build.Version,
                TargetBuildId = build.BuildId, Files = [file],
                FileHashes = new() { [file] = LauncherWorkshopStore.ComputeFileSha256(path) }
            };
        }
        var registry = LauncherWorkshopRegistry.Default();
        registry.Save([pack, Install(id, declaration, JsonSerializer.Serialize(new { schema = 1, fields = groups })),
            Install("fixture.plain", "mods/plain.txt", "No menu declared")]);
        var records = registry.ReadInventory();
        _configurableRows = ModConfigSession.ConfigurableRows(records);
        var batch = new PackageSelection<WorkshopInstalledRecord>("Fixture", T, _dynamicToggles, () => { });
        Border Card(string name)
        {
            var record = records.Single(r => r.Id == name);
            if (HealthOf(record) != ModHealth.Ready) throw new InvalidOperationException($"Unhealthy fixture {name}");
            var card = BuildModCard(batch, record, null);
            host.Children.Insert(0, card);
            return card;
        }
        var grouped = Card(id);
        var plain = Card("fixture.plain");
        await AiChatDrawerPane.Until(() => grouped.IsLoaded && plain.IsLoaded && plain.ActualHeight > 0,
            "ordinary Mod rows laid out");
        static IEnumerable<Button> Buttons(Border card, string prefix) =>
            AiChatDrawerPane.VisualDescendants<Button>(card).Where(button =>
                AutomationProperties.GetAutomationId(button).StartsWith(prefix, StringComparison.Ordinal));
        var open = Buttons(grouped, "ModMenu_").Single();
        var more = Buttons(grouped, "ModMore_").Single();
        if (!open.IsEnabled || open.Visibility != Visibility.Visible || open.ActualWidth <= 0 || open.ActualHeight <= 0 ||
            AutomationProperties.GetName(open) != text.Get("modsMenu") ||
            open.TransformToVisual(grouped).TransformPoint(default).X + open.ActualWidth >
                more.TransformToVisual(grouped).TransformPoint(default).X ||
            Buttons(plain, "ModMenu_").Any() || !Buttons(plain, "ModMore_").Single().IsEnabled)
            throw new InvalidOperationException("Only the declared ordinary Mod should offer Menu beside More.");
        AiChatDrawerPane.Press(open);
        await AiChatDrawerPane.Until(() => dialog() is { IsLoaded: true } d &&
            AutomationProperties.GetAutomationId(d) == "ModSettingsDialog" &&
            AiChatDrawerPane.VisualDescendants<Expander>(d).Count(e =>
                AutomationProperties.GetAutomationId(e).StartsWith("ModSetting_group", StringComparison.Ordinal)) == 5 &&
            AiChatDrawerPane.VisualDescendants<ToggleSwitch>(d).Count(t =>
                AutomationProperties.GetAutomationId(t).StartsWith("ModSetting_option", StringComparison.Ordinal)) == 20,
            "ordinary Mod Menu opens five groups with twenty inputs");
        await AiChatDrawerPane.ClickDialogAsync(dialog()!, false);
        await AiChatDrawerPane.Until(() => !_modActionBusy && dialog() is null, "ordinary Mod menu cancelled");
        if (File.Exists(Path.Combine(LauncherPaths.DataDir, "mod-menus", $"mod-{id}.json")))
            throw new InvalidOperationException("Cancel persisted ordinary Mod settings.");
        host.Children.Remove(grouped);
        host.Children.Remove(plain);
    }
}

public sealed partial class WorkshopPane
{
    // No download, account or activator. Drive the real picker through the second
    // confirmation, where cancelling must discard the entire upgrade choice.
    internal static async Task CheckUrsaUpgradeReviewAsync(Window window, LauncherDialogTheme theme,
        LauncherText text, string root)
    {
        var pane = new WorkshopPane { DialogTheme = theme };
        pane.ApplyLocalization(text);
        window.Content = pane;
        await AiChatDrawerPane.Until(() => pane.IsLoaded, "workshop picker host loaded");
        var build = new ModTargetBuild("skuza-oss/vodka", "0.9.6", "review", root, "vodka.exe");
        var names = new Dictionary<string, string> { ["en"] = "Ursa" };
        var core = new PackComponent("core", "0.6.1", names, true, "", "", 100, new string('a', 64), [], "", "");
        var car = core with { Id = "ursa_p7", Required = false, Sha256 = new string('b', 64), Requires = ["core"] };
        var item = new WorkshopItem("community.ursa", "mod", "mod-pack", "0.6.1", "", "Ursa",
            names, names, [], [build.Repo], [], [], null, null, null, 200, 0, false, "", "")
            { Pack = new("ursa-v1", [core, car], "ursa") };
        var old = new WorkshopInstalledRecord
        {
            Id = item.Id, Kind = item.Kind, SourceType = "workshop", Enabled = true,
            Version = "0.6.0", PackLayout = "ursa-v1", InstalledPath = root,
            PackComponents =
            [
                new("core", "0.6.0", new string('c', 64), false, ["plugins/ursa_core.asi"], "", [], Required: true),
                new("ursa_x2", "0.6.0", new string('d', 64), false, ["mods/stream/seasparrow.zft"], "", ["core"], Required: false)
            ]
        };
        ContentDialog? Dialog(string id) => VisualTreeHelper.GetOpenPopupsForXamlRoot(pane.XamlRoot)
            .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault(d =>
                d.IsLoaded && AutomationProperties.GetAutomationId(d) == id);
        var choice = pane.ChoosePackComponentsAsync(item, build, old, null, () => pane.IsLoaded,
            PackManageAction.Update, localOnly: false, keepInstalled: false);
        await AiChatDrawerPane.Until(() => Dialog("WorkshopPackComponents") is { IsPrimaryButtonEnabled: true },
            "Ursa update picker allows review");
        if (!ContainsText(Dialog("WorkshopPackComponents")!, WorkshopPackActivation.Notice(item.Pack!, text.Language)))
            throw new InvalidOperationException("Ursa upgrade omitted the automatic activation notice.");
        await AiChatDrawerPane.ClickDialogAsync(Dialog("WorkshopPackComponents")!, true);
        await AiChatDrawerPane.Until(() => Dialog("WorkshopPackReviewRemoval") != null, "Ursa removal needs confirmation");
        var review = Dialog("WorkshopPackReviewRemoval")!;
        if (!ContainsText(review, "X2")) throw new InvalidOperationException("Review did not identify the retired X2.");
        await AiChatDrawerPane.ClickDialogAsync(review, false);
        if (await choice is not null) throw new InvalidOperationException("Cancel accepted the upgrade.");
        Program.Record("PASS Ursa X2 removal named and upgrade cancelled");

        var installed = new WorkshopInstalledRecord
        {
            Id = item.Id, Kind = item.Kind, SourceType = "workshop", Enabled = true,
            Version = core.Version, PackLayout = "ursa-v1", InstalledPath = root,
            PackComponents = [new("core", core.Version, core.Sha256, false, ["mods/UrsaBootstrap.dll"], "", [], Required: true)]
        };
        await pane.CheckInlineLicenseAsync(item, build, installed, () => Dialog("WorkshopPackComponents"));

        pane._deployment = Program.Runtime.PortOperation;
        var row = new RowState();
        var messages = new List<string>();
        await pane.ActivatePackAsync(item, old, row, LauncherAccountClient.CurrentSession, () => pane.IsLoaded, messages.Add);
        if (!row.IsError || messages.Count != 2 ||
            messages[^1] != WorkshopPackActivation.Message(new(UrsaActivation.Outcome.InvalidFiles), text.Language) ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(pane.XamlRoot).Any(p => p.IsOpen && p.Child is ContentDialog))
            throw new InvalidOperationException("Unverified helper should fail inline without an activation dialog.");
        Program.Record("PASS Ursa activation disclosure and inline failure without a dialog");

        // A detached view must receive nothing, but the committed install must still
        // reach the verifier. This unregistered fixture can only return InvalidFiles.
        messages.Clear();
        row = new RowState();
        var session = pane.PackLicenses;
        await pane.ActivatePackAsync(item, old, row, LauncherAccountClient.CurrentSession, () => false, messages.Add, session);
        if (!row.IsError || messages.Count != 0 ||
            row.Message != WorkshopPackActivation.Message(new(UrsaActivation.Outcome.InvalidFiles), text.Language))
            throw new InvalidOperationException("Navigation skipped verification or updated the detached view.");
        pane.PackLicenses = new UrsaLicenseSession();
        row = new RowState();
        await pane.ActivatePackAsync(item, old, row, LauncherAccountClient.CurrentSession, () => true, messages.Add, session);
        if (row.Busy || row.IsError || messages.Count != 0)
            throw new InvalidOperationException("A replaced workshop session resumed an old activation.");
        Program.Record("PASS Ursa activation follows the committed install across navigation and respects session replacement");

        static bool ContainsText(DependencyObject parent, string value)
        {
            if (parent is TextBlock label && label.Text.Contains(value)) return true;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (ContainsText(VisualTreeHelper.GetChild(parent, i), value)) return true;
            return false;
        }
    }

    // Exercise the actual ContentDialog buttons without running a helper or contacting a provider.
    private async Task CheckInlineLicenseAsync(WorkshopItem item, ModTargetBuild build,
        WorkshopInstalledRecord installed, Func<ContentDialog?> visibleDialog)
    {
        int calls = 0;
        CancellationToken request = default;
        var reply = new TaskCompletionSource<UrsaActivation.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<UrsaActivation.Result> Check(CancellationToken token)
        {
            calls++;
            request = token;
            return reply.Task.WaitAsync(token);
        }
        var choice = ChoosePackComponentsAsync(item, build, installed, null, () => IsLoaded,
            PackManageAction.Configure, localOnly: false, keepInstalled: true, checkLicense: Check);
        await AiChatDrawerPane.Until(() => visibleDialog() is { IsSecondaryButtonEnabled: true } d &&
            d.SecondaryButtonText == PackActivationLabel(item) &&
            AiChatDrawerPane.FindButton(d, "SecondaryButton") is { IsEnabled: true }, "Ursa inline check available");
        var dialog = visibleDialog()!;
        bool SameDialog() => !choice.IsCompleted && ReferenceEquals(visibleDialog(), dialog);
        bool Shows(string message, InfoBarSeverity? severity = null) =>
            SameDialog() && Find<InfoBar>(dialog, "WorkshopPackActivation") is
                { IsOpen: true, IsLoaded: true, Visibility: Visibility.Visible, ActualHeight: > 0 } bar &&
            bar.Message == message && (severity is null || bar.Severity == severity);
        async Task StartAsync(int expected)
        {
            reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AiChatDrawerPane.Press(AiChatDrawerPane.FindButton(dialog, "SecondaryButton")!);
            await AiChatDrawerPane.Until(() => calls == expected && request.CanBeCanceled && !request.IsCancellationRequested &&
                !dialog.IsPrimaryButtonEnabled && !dialog.IsSecondaryButtonEnabled &&
                Shows(WorkshopPackActivation.Checking(_language)), $"Ursa check {expected} stays in the disabled picker");
        }
        async Task FinishAsync(UrsaActivation.Outcome outcome, InfoBarSeverity severity)
        {
            var result = new UrsaActivation.Result(outcome);
            reply.SetResult(result);
            await AiChatDrawerPane.Until(() => Shows(WorkshopPackActivation.Message(result, _language), severity) &&
                dialog.IsSecondaryButtonEnabled && AiChatDrawerPane.FindButton(dialog, "SecondaryButton") is { IsEnabled: true },
                $"Ursa {outcome} visible in the same picker with retry enabled");
        }
        await StartAsync(1);
        await FinishAsync(UrsaActivation.Outcome.WriteFailed, InfoBarSeverity.Error);
        await StartAsync(2);
        await FinishAsync(UrsaActivation.Outcome.Activated, InfoBarSeverity.Success);
        var policy = Find<LauncherComboBox>(dialog, "WorkshopPackUpdate_core");
        if (policy is not { IsEnabled: true, SelectedIndex: 0 }) throw new InvalidOperationException("Core policy unavailable.");
        policy.SelectedIndex = 1;
        await AiChatDrawerPane.Until(() => SameDialog() && dialog.IsPrimaryButtonEnabled && !dialog.IsSecondaryButtonEnabled,
            "Ursa picker remains editable and pending changes disable activation");
        policy.SelectedIndex = 0;
        await AiChatDrawerPane.Until(() => SameDialog() && !dialog.IsPrimaryButtonEnabled && dialog.IsSecondaryButtonEnabled,
            "Restoring the original selection permits a fresh license check");
        await StartAsync(3);
        // The InfoBar template also contains a hidden CloseButton. Invoke the dialog footer.
        var footer = VisualTreeHelper.GetParent(AiChatDrawerPane.FindButton(dialog, "SecondaryButton")!);
        if (AiChatDrawerPane.FindButton(footer, "CloseButton") is not
            { IsEnabled: true, Visibility: Visibility.Visible, ActualHeight: > 0 } close)
            throw new InvalidOperationException("Ursa dialog close button unavailable.");
        AiChatDrawerPane.Press(close);
        await AiChatDrawerPane.Until(() => request.IsCancellationRequested, "Ursa close cancels the active request");
        await AiChatDrawerPane.Until(() => choice.IsCompleted, "Ursa picker waits for the request to finish");
        await AiChatDrawerPane.Until(() => visibleDialog() is null, "Ursa picker closed without a second dialog");
        if (await choice is not null || calls != 3 || installed.PackComponents![0].Pinned)
            throw new InvalidOperationException("Closing the Ursa picker submitted an operation or changed the installation.");

        static T? Find<T>(DependencyObject parent, string id) where T : FrameworkElement
        {
            if (parent is T control && AutomationProperties.GetAutomationId(control) == id) return control;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Find<T>(VisualTreeHelper.GetChild(parent, i), id) is { } child) return child;
            return null;
        }
    }
}
