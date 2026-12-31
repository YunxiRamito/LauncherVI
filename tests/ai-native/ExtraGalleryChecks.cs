using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

// Runs only in the isolated test host. No catalog, image requests, installation or real player settings.
public sealed partial class AiChatDrawerPane
{
    internal static async Task CheckExtraGalleryAsync(Window window)
    {
        LauncherOnlineStatus.SetManualOffline(true);
        var theme = LauncherDialogTheme.FromPalette(LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), false, false), true);
        LauncherText Text(string language) => new(CultureInfo.GetCultureInfo(language), language);
        static PackComponent Part(string id, int size, bool required, params string[] requires) =>
            new(id, "1.0", new Dictionary<string, string> { ["en"] = id }, required, "", "", size, "", requires, "", "");
        static PendingRepositoryExtra Mod(string id, int downloads, long bytes, string updated, params string[] requires)
        {
            var item = new WorkshopItem(id, "mod", "mod-extra", "1.0", "", "Test",
                new Dictionary<string, string> { ["en"] = id }, new Dictionary<string, string>(), [], [], [], [],
                null, null, null, bytes, downloads, false, updated, "");
            return new(new RepositoryExtra { Id = "mod:" + id, IsMod = true }, "", false, id, "", bytes, id,
                Requires: requires, Workshop: item);
        }
        var pack = new WorkshopPack("mods-dir", [Part("core", 10, true), Part("dep", 20, false),
            Part("car", 40, false, "dep"), Part("boat", 80, false)], "");
        var basePack = Mod("Kit", 500, 150, "2026-01-01");
        var kit = basePack with { Workshop = basePack.Workshop! with { PackageMode = "mod-pack", Pack = pack } };
        var mod = Mod("Alpha", 20, 500, "2026-01-03", "BETA");
        var dep = Mod("Beta", 50, 100, "2026-01-02");
        var component = new PendingRepositoryExtra(new RepositoryExtra { Id = "runtime" }, "", false, "Runtime", "", 5);
        PendingRepositoryExtra[] items = [component, dep, mod, kit];
        const string label = "example/repo · 1.0 · build42";
        int changes = 0;
        var gallery = new ExtraGallery([dep, mod, kit], Text("en"), theme, [mod.Extra.Id], () => changes++);
        var host = new Grid { Children = { new ScrollViewer { Content = gallery, Width = 330 } } };
        window.Content = host;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1280, 960));
        window.AppWindow.Show(false);
        static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
            VisualDescendants<T>(root).FirstOrDefault(e => AutomationProperties.GetAutomationId(e) == id);
        static T Need<T>(DependencyObject root, string id) where T : FrameworkElement =>
            Find<T>(root, id) ?? throw new InvalidOperationException("Missing control: " + id);
        static void Toggle(ToggleButton control)
        {
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
            if (peer?.GetPattern(PatternInterface.Toggle) is not IToggleProvider toggle)
                throw new InvalidOperationException("Toggle unavailable: " + AutomationProperties.GetAutomationId(control));
            toggle.Toggle();
        }
        await Until(() => gallery.IsLoaded && Find<ToggleButton>(gallery, "ExtraItem_mod:Beta")?.ActualWidth > 0 &&
            gallery.Selected.Count == 2 && changes == 0, "checked IDs expand dependencies without publishing initialization");
        string[] VisibleIds() => VisualDescendants<ButtonBase>(gallery).Select(AutomationProperties.GetAutomationId)
            .Where(id => id.StartsWith("ExtraItem_", StringComparison.Ordinal)).ToArray();
        var sort = Need<ComboBox>(gallery, "ExtraGallerySort");
        var filter = Need<ComboBox>(gallery, "ExtraGalleryFilter");
        var search = Need<TextBox>(gallery, "ExtraGallerySearch");
        if (Grid.GetColumn(Need<ToggleButton>(gallery, "ExtraItem_mod:Beta")) != 0 ||
            Need<ToggleButton>(gallery, "ExtraItem_mod:Beta").ActualWidth > gallery.ActualWidth + 1)
            throw new InvalidOperationException("Narrow gallery overflow.");
        string[][] order = [["Kit", "Beta", "Alpha"], ["Alpha", "Beta", "Kit"], ["Beta", "Kit", "Alpha"], ["Alpha", "Beta", "Kit"]];
        for (int i = 0; i < order.Length; i++)
        {
            sort.SelectedIndex = i;
            await Until(() => VisibleIds().SequenceEqual(order[i].Select(id => "ExtraItem_mod:" + id)), "gallery sort " + i);
        }
        filter.SelectedIndex = 1;
        await Until(() => VisibleIds().SequenceEqual(["ExtraItem_mod:Kit"]) && gallery.Selected.Count == 2, "pack filter preserves hidden choices");
        filter.SelectedIndex = 0;
        search.Text = "Beta";
        await Until(() => VisibleIds().SequenceEqual(["ExtraItem_mod:Beta"]), "search hides dependent");
        Toggle(Need<ToggleButton>(gallery, "ExtraItem_mod:Beta"));
        await Until(() => gallery.Selected.Count == 0 && changes == 1, "unchecking prerequisite clears hidden dependent");
        host.Children.Clear();

        IEnumerable<UIElement> Popups() => VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot)
            .Where(p => p.IsOpen).Select(p => p.Child);
        ContentDialog? Dialog() => Popups().OfType<ContentDialog>().FirstOrDefault();
        T? Floating<T>(string id) where T : FrameworkElement => Popups().Select(p => Find<T>(p, id)).FirstOrDefault(c => c != null);
        Task<RepositoryExtrasSelection> Open(string lang) => RepositoryExtrasDialog.ShowAsync(host.XamlRoot, items,
            Text(lang), theme, host.DispatcherQueue, CancellationToken.None, label);
        async Task<ContentDialog> Ready()
        {
            await Until(() => Dialog() is { IsLoaded: true } d && Find<TextBlock>(d, "ExtrasTargetLabel")?.Text == label &&
                Find<CheckBox>(d, "ExtrasRememberChoice")?.IsChecked == true, "build label and remember default on first page");
            return Dialog()!;
        }
        var pending = Open("zh-CN");
        var dialog = await Ready();
        Toggle(Need<CheckBox>(dialog, "ExtraItem_runtime"));
        Press(Need<Button>(dialog, "ExtrasActionButton"));
        await Until(() => Find<Button>(dialog, "ExtraItem_mod:Kit")?.ActualWidth > 0, "show Mod gallery on page two");
        var second = Need<ExtraGallery>(dialog, "ExtraGallery");
        Toggle(Need<ToggleButton>(dialog, "ExtraItem_mod:Alpha"));
        await Until(() => second.Selected.Count == 2, "check Mod with prerequisite");
        async Task EditPack(bool commit)
        {
            Press(Need<Button>(dialog, "ExtraItem_mod:Kit"));
            await Until(() => Floating<ToggleButton>("ExtraPackPart_car") is { IsLoaded: true } &&
                Popups().OfType<ContentDialog>().Count() == 1, "pack flyout without nested dialog");
            Toggle(Floating<ToggleButton>(commit ? "ExtraPackPart_car" : "ExtraPackPart_boat")!);
            if (commit) await Until(() => Floating<ToggleButton>("ExtraPackPart_dep") is { IsChecked: true, IsEnabled: false },
                "pack dependency is included and locked");
            Press(Floating<Button>(commit ? "ExtraPackConfirm" : "ExtraPackCancel")!);
            await Until(() => Floating<Button>("ExtraPackConfirm") == null && second.Selected.Count == 3, "close pack flyout");
        }
        await EditPack(true);
        await EditPack(false);
        Press(Need<Button>(dialog, "ExtrasNavButton"));
        await Until(() => Need<ScrollViewer>(dialog, "ExtrasListComponents").Visibility == Visibility.Visible &&
            Need<CheckBox>(dialog, "ExtraItem_runtime").IsChecked == false, "back preserves unchecked runtime");
        Press(Need<Button>(dialog, "ExtrasActionButton"));
        await Until(() => Need<ScrollViewer>(dialog, "ExtrasListMods").Visibility == Visibility.Visible, "return to gallery");
        Press(Need<Button>(dialog, "ExtrasActionButton"));
        var accepted = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var selectedPack = accepted.Selected.Single(i => i.ModId == "Kit");
        if (accepted.Action != RepositoryExtrasDialogAction.DownloadSelected || !accepted.RememberChoice ||
            accepted.Selected.Count != 3 || accepted.Unselected.Single() != component || kit.PackComponents != null ||
            selectedPack.SizeBytes != 70 || selectedPack.PackComponents?.ToHashSet().SetEquals(["core", "dep", "car"]) != true)
            throw new InvalidOperationException("Pack confirmation or rollback failed.");
        Program.Record("PASS pack draft cancellation, exact bytes and one entry per pack");
        var memory = new LauncherSettings();
        var choices = new LaunchExtraChoices((repo, change) =>
        {
            var copy = new Dictionary<string, string>(memory.LaunchProfileFor(repo));
            change(copy);
            memory.SaveLaunchProfile(repo, copy);
            return true;
        });
        var original = choices.ForBuild("3.1.0", "a", false);
        for (var build = 0; build < 36; build++)
            choices.ForBuild("3.1.0", "other" + build, false).RememberExtraChoice("demo", [], items);
        original.RememberExtraChoice("demo", accepted.Selected, accepted.Unselected);
        memory.Normalize();
        var restored = kit with { PackComponents = null };
        if (original.Restore(memory, "demo", [restored], "en")?.Contains(kit.Extra.Id) != true ||
            restored.PackComponents?.ToHashSet().SetEquals(["core", "dep", "car"]) != true ||
            choices.ForBuild("3.1.0", "b", true).Restore(memory, "demo", items, "en") != null ||
            choices.ForBuild("2.4.0", "a", true).Restore(memory, "demo", items, "en") != null ||
            original.Restore(memory, "other", items, "en") != null)
            throw new InvalidOperationException("Pack choice crossed a build, version or repository.");
        Program.Record("PASS exact scoped pack selection round trip");
        var existing = new InstalledBuild { Repo = "demo", Version = "3.1.0", BuildId = "b", Directory = LauncherPaths.DataDir };
        var otherScope = choices.ForBuild(existing.Version, existing.BuildId, true);
        choices.Begin(1);
        if (original.TryScanWorkshop(memory, new InstalledBuild { Repo = "demo", BuildId = "a" }, false, true) ||
            !otherScope.TryScanWorkshop(memory, existing, false, false) ||
            choices.ForBuild(existing.Version, existing.BuildId, true).TryScanWorkshop(memory, existing, false, true))
            throw new InvalidOperationException("Workshop scan was not scoped to the first unconfigured launch.");
        choices.Begin(2);
        memory.Stats.LastLaunchedDirectories[existing.Repo] = existing.Directory;
        if (otherScope.TryScanWorkshop(memory, existing, false, false) || !otherScope.TryScanWorkshop(memory, existing, false, true))
            throw new InvalidOperationException("An existing installation should fetch Mods only when prompting.");
        Program.Record("PASS no duplicate workshop requests for existing builds");
        foreach (var (language, id) in new[] { ("en", "ExtrasSkipForever"), ("ja", "ExtrasNavButton"), ("zh-Hant", "ExtrasClose"), ("en", "") })
        {
            pending = Open(language);
            dialog = await Ready();
            if (id.Length == 0) dialog.Hide(); // Same non-button dismissal path as Escape.
            else Press(Need<Button>(dialog, id));
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            bool permanent = id == "ExtrasSkipForever";
            if (result.RememberChoice != permanent || result.Selected.Count != 0 || result.Unselected.Count != items.Length ||
                result.Action != (permanent ? RepositoryExtrasDialogAction.DownloadSelected : RepositoryExtrasDialogAction.SkipAllTemporary))
                throw new InvalidOperationException("Unexpected dismissal result for " + id);
            Program.Record("PASS " + language + " dismissal: " + id);
        }
        await RepositoryManagePane.CheckBuildPickerAsync(host, Text("en"));
    }
}

public sealed partial class RepositoryManagePane
{
    internal static async Task CheckBuildPickerAsync(Grid host, LauncherText text)
    {
        var runtime = Program.Runtime;
        var settings = new LauncherSettings { DeployRoot = System.IO.Path.Combine(LauncherPaths.DataDir, "builds") };
        const string repo = "fixture/gallery";
        RepositoryVersion Register(string version, string id)
        {
            string directory = settings.RepoDirFor(repo, version, "test");
            System.IO.Directory.CreateDirectory(directory);
            byte[] bytes = [1, 2, 3];
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(directory, "dummy.exe"), bytes);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = repo, BuildId = "test", Version = version, Directory = directory,
                FileName = "dummy.exe", SizeBytes = bytes.Length, Sha256 = hash,
            });
            return new RepositoryVersion
            {
                Name = version, Label = "v" + version,
                Builds = [new RepositoryBuild { Id = "test", Asset = new RepositoryBuildAsset
                    { FileName = "dummy.exe", AssetId = "fixture", Sha256 = hash, SizeBytes = bytes.Length } }],
                Extras = [new RepositoryExtra { Id = id, Target = "{installDir}/extras", Marker = "optional.marker" }],
            };
        }
        var active = Register("3.1.0", "one");
        var other = Register("2.4.0", "two");
        settings.Installed[repo] = new InstalledPort { Repo = repo, Version = active.Name, Exe = "dummy.exe",
            PortDir = settings.RepoDirFor(repo, active.Name, "test") };
        var access = new WindowSettings(() => settings, () => false, () => settings, (_, _) => false, (_, _) => false, () => null);
        var repositories = new RepositoryAccess(runtime.Repositories, () => runtime.Catalog, runtime.AdapterFor,
            runtime.RegisterInstalledPort, _ => throw new InvalidOperationException(), new(runtime.UpdateCoordinator.AcquireRepoWriteLockAsync,
                access.Read, () => [], access.TryCommit, runtime.AdapterFor, runtime.RegisterInstalledPort));
        repositories.Current = new RepositoryCatalog { Repositories = [new RepositoryRecord { Repo = repo, Versions = [active, other] }] };
        var pane = new RepositoryManagePane { Width = 870 };
        var writer = new LaunchExtraChoices((repoId, change) =>
        {
            var copy = new Dictionary<string, string>(settings.LaunchProfileFor(repoId));
            change(copy);
            settings.SaveLaunchProfile(repoId, copy);
            return true;
        });
        pane.AttachServices(runtime.PortOperation, runtime.UpdateCoordinator, repositories, access, runtime.Jobs, writer);
        pane.ApplyLocalization(text);
        host.Children.Add(pane);
        pane.Activate(true);
        bool Has(string id) => pane._checks.Count == 1 && pane._checks[0].Item.Extra.Id == id && pane._config != null;
        await AiChatDrawerPane.Until(() => Has("one") && pane.BuildPicker.ActualWidth > 0 && pane.SplitCol0.ActualWidth == 216,
            "repository defaults to current build on desktop");
        pane.BuildPicker.SelectedIndex = 1;
        pane.BuildPicker.SelectedIndex = 0;
        pane.BuildPicker.SelectedIndex = 1;
        await AiChatDrawerPane.Until(() => Has("two"), "late scans do not replace the selected version");
        pane.ApplyConfig_Click(pane.ApplyConfig, new RoutedEventArgs());
        await AiChatDrawerPane.Until(() => pane._applying == null && Has("two") &&
            writer.ForBuild(other.Name, "test", false).Restore(settings, repo, [], "en") is { Count: 0 },
            "apply an empty selection only to the non-current version");
        if (settings.FindInstalled(repo)?.Version != active.Name || writer.ForBuild(active.Name, "test", false).Restore(settings, repo, [], "en") != null)
            throw new InvalidOperationException("Applying a selection changed the launch version or its choices.");
        pane.Width = 390;
        pane.Sections.SelectedIndex = 1;
        await AiChatDrawerPane.Until(() => Grid.GetRow(pane.DetailCard) == 1 && pane.UninstallButton.Visibility == Visibility.Collapsed &&
            pane.ConfigStatus.Text == text.Get("repoConfigOffline"), "narrow offline Mod view isolates maintenance actions");
        pane.Sections.SelectedIndex = 2;
        await AiChatDrawerPane.Until(() => pane.UninstallButton.Visibility == Visibility.Visible &&
            pane.ConfigPanel.Visibility == Visibility.Collapsed, "maintenance exposes version actions");
        pane.Deactivate();
        host.Children.Clear();
    }
}
