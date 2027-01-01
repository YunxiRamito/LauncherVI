using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

// Compiled only by the temporary native host. No account, media, game or installer is opened.
public sealed partial class WorkshopPane
{
    private sealed class NoThemeRequests : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("The isolated catalog must not request a package.");
        }
    }

    internal static async Task CheckThemeCatalogAsync(Window window)
    {
        string root = Path.Combine(Program.Root, "fixture", "Themes");
        if (Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR") != root ||
            Directory.Exists(root) || LauncherPaths.DataDir != Path.GetDirectoryName(root))
            throw new InvalidOperationException("Expected a fresh isolated theme directory.");

        // Keep a live, cover-free catalog in memory so neither opening the management
        // page nor redrawing its cards needs a network artwork request.
        const string good = "current", bad = "unreadable", fresh = "available";
        var origin = new Uri("https://catalog.invalid/theme-packs/themes.json");
        var catalog = LauncherThemeCatalog.Parse(JsonSerializer.Serialize(new
        {
            packs = new[] { good, bad, fresh }.Select(id => new
            {
                id, displayName = id, version = "2", themeSchema = 2, sizeBytes = 512,
                sha256 = new string('a', 64), url = $"theme-packs/{id}/2/{id}.vitheme"
            })
        }), origin);
        var items = LauncherWorkshopCatalogParser.MergeWithThemes([], new Dictionary<string, int>(), catalog);
        if (items.Count != 3 || items.Any(item => item.PreviewImage is not null || item.PreviewImages.Count > 0))
            throw new InvalidOperationException("Expected three in-memory theme cards without artwork.");
        var local = new LauncherThemePack(good, "Local", "vi", null, null, LauncherThemeLoadingTextLayout.Vi,
            0, null, null, [], [], [], [], [], [], Path.Combine(root, good), skin: new LauncherSkin())
            { ManifestDigest = new string('b', 64) };
        var blocked = new LauncherThemePackIncompatibility(bad, "Unsupported", "", new string('c', 64), UnsupportedFormat: true);
        var denied = items.Single(item => item.Id == bad);
        var available = items.Single(item => item.Id == fresh);
        using var handler = new NoThemeRequests();
        using var client = new HttpClient(handler);
        var pane = new WorkshopPane
        {
            _themeStore = new LauncherThemePackStore(), _themeClient = new LauncherThemeCatalogClient(client, origin.AbsoluteUri),
            _items = items, _kindFilter = "theme", _themesPartial = true
        };
        var settings = new SettingsPane();
        window.Content = pane;
        var host = window.AppWindow;
        host.IsShownInSwitchers = false;
        host.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1200, 880));
        if (host.Position.X + host.Size.Width >= 0 || host.Position.Y + host.Size.Height >= 0)
            throw new InvalidOperationException("Expected the theme host to be off screen.");
        host.Show(false);
        await AiChatDrawerPane.Until(() => pane.IsLoaded, "theme workshop loaded");

        Button? Action(string id) => pane._dynamicButtons.SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == id);
        async Task DiscoverAsync(bool failed)
        {
            pane.SetThemeManagement(false);
            pane.SetInstalledThemePacks(failed ? [] : [local], failed ? [] : [blocked], failed);
            // Simulate an older recorded version for the unsupported pack. The
            // catalog would normally offer an upgrade. Avoid reading any ledger.
            pane.ApplyInventory(new Inventory([], new Dictionary<string, RecordedInstall>
                { [bad] = new() { Version = "1" } }, []));
            pane.RenderList();
            await AiChatDrawerPane.Until(() => pane._cardsComplete && pane.ItemsHost.Children.Count == 3,
                failed ? "browse after failed theme scan" : "three theme cards");
        }

        foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            string Label(string key) => text.Get(key) is { Length: > 0 } value && value != key
                ? value : throw new InvalidOperationException($"{language} missing {key}");
            void Require(bool ok, string check)
            {
                if (!ok) throw new InvalidOperationException($"{language} theme catalog {check}");
            }

            pane.ApplyLocalization(text);
            await DiscoverAsync(false);
            string unsupported = Label("themePackInstallUnsupported");
            string invalid = Label("themePackInvalidInstalled");
            Require(pane.StatusText.Text == Label("workshopThemesPartial") &&
                LauncherConnectionText.Get(language, "catalogPartial") is { Length: > 0 } partial &&
                partial != "catalogPartial" && partial != LauncherConnectionText.Get(language, "catalogReachable"), "partial catalog");
            Require(Action($"WorkshopApplyTheme_{good}") is { IsEnabled: true } &&
                Action($"WorkshopInstall_theme_{fresh}") is { IsEnabled: true } &&
                Action($"WorkshopApplyTheme_{bad}") is { IsEnabled: false } &&
                Action($"WorkshopInstall_theme_{bad}") is null &&
                Action($"WorkshopUninstall_theme_{bad}") is { IsEnabled: true }, "discovery actions");
            Require(pane.InstallationBlock(denied) == unsupported &&
                await pane.InstallItemAsync(denied) == (false, unsupported), "unsupported installation rejected before transfer");
            pane.SetThemeManagement(true);
            Require(pane.ImportThemeButton.IsEnabled && pane.ThemeBatchButton.IsEnabled &&
                Action($"WorkshopManageApply_{good}") is { IsEnabled: true } &&
                Action($"WorkshopManageApply_{bad}") is { IsEnabled: false } &&
                Action($"WorkshopManageRemove_{bad}") is { IsEnabled: true } &&
                pane.InstalledThemesHost.Children.OfType<Border>().Select(card => card.Child).OfType<Grid>()
                    .SelectMany(grid => grid.Children.OfType<StackPanel>()).SelectMany(body => body.Children.OfType<TextBlock>())
                    .Any(label => label.Text == unsupported), "managed theme availability and format explanation");

            await DiscoverAsync(true);
            Require(pane.StatusText.Text.Contains(invalid) && pane.StatusText.Text.Contains(Label("workshopThemesPartial")) &&
                items.All(item => Action($"WorkshopInstall_theme_{item.Id}") is { IsEnabled: false } &&
                    Action($"WorkshopUninstall_theme_{item.Id}") is null && Action($"WorkshopApplyTheme_{item.Id}") is null) &&
                await pane.InstallItemAsync(available) == (false, invalid), "failed inventory is browse only");
            pane.SetThemeManagement(true);
            Require(!pane.ImportThemeButton.IsEnabled && !pane.ThemeBatchButton.IsEnabled &&
                pane.InstalledThemesSummary.Text == invalid && pane.InstalledThemesHost.Children.Count == 0 &&
                pane.BrowseThemesButton.IsEnabled, "failed inventory keeps browsing and disables writes");

            await DiscoverAsync(false);
            Require(Action($"WorkshopApplyTheme_{good}") is { IsEnabled: true } &&
                Action($"WorkshopInstall_theme_{fresh}") is { IsEnabled: true } &&
                Action($"WorkshopUninstall_theme_{bad}") is { IsEnabled: true } &&
                !pane.StatusText.Text.Contains(invalid), "scan recovery");
            pane.SetThemeManagement(true);
            Require(pane.ImportThemeButton.IsEnabled && pane.InstalledThemesHost.Children.Count == 2, "management recovery");
            settings.CheckThemeInventory(text, local, blocked);
            Program.Record($"PASS theme catalog {language}");
        }
        if (handler.Calls != 0 || Directory.Exists(root) || File.Exists(ThemeInstallRecordPath))
            throw new InvalidOperationException("Theme checks attempted a request or changed the inventory.");
        Program.Record("PASS theme catalog");
    }
}

public sealed partial class SettingsPane
{
    internal void CheckThemeInventory(LauncherText text, LauncherThemePack pack, LauncherThemePackIncompatibility blocked)
    {
        _text = text.Get;
        _launcherText = text;
        _appearance = LauncherAppearanceSettings.Defaults with { ActiveThemePackId = blocked.Id };
        ApplyThemePackLabels();
        SetThemePacks([pack], [blocked], storeUnavailable: false);
        if (!ThemePackInstallButton.IsEnabled || !ThemePackRemoveButton.IsEnabled ||
            AutomationProperties.GetName(ThemePackInstallButton) != text.Get("themePackInstall") ||
            !BackgroundSummaryText.Text.Contains(text.Get("themePackInstallUnsupported")) ||
            ActiveThemePackComboBox.ItemsSource is not IReadOnlyList<ThemePackOption> options ||
            !options.Select(item => item.Id).SequenceEqual([string.Empty, pack.Id]))
            throw new InvalidOperationException($"{text.Language} settings must exclude incompatible themes without hiding valid themes.");
        SetThemePacks([], [], storeUnavailable: true);
        if (ThemePackInstallButton.IsEnabled || ThemePackRemoveButton.IsEnabled)
            throw new InvalidOperationException($"{text.Language} settings permitted a write after a failed inventory.");
        SetThemePacks([pack], [blocked], storeUnavailable: false);
        if (!ThemePackInstallButton.IsEnabled || !ThemePackRemoveButton.IsEnabled ||
            _appearance.ActiveThemePackId != blocked.Id)
            throw new InvalidOperationException($"{text.Language} settings did not recover the original selection.");
    }
}
