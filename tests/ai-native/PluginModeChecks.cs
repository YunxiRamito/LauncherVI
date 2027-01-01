using System.Globalization;
using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

// Only copied into the isolated WinUI test host. The fixture is a manifest with
// no executable payload. Only a strict host is ever asked to scan for plugins.
public sealed partial class PluginsPane
{
    internal static async Task CheckPluginModesAsync(Window window)
    {
        string data = Path.Combine(Program.Root, "fixture");
        string folder = Path.Combine(data, "plugins");
        if (LauncherPaths.DataDir != data || LauncherPluginHost.UserPluginRoot() != folder ||
            Directory.Exists(folder) || Directory.Exists(LauncherPluginHost.BuiltInPluginRoot()) ||
            Directory.Exists(Path.Combine(AppContext.BaseDirectory, "widgets")))
            throw new InvalidOperationException("Expected isolated, empty plugin roots.");

        const string id = "probe.mode";
        var manifest = new PluginManifest { Id = id, Name = id, ContractVersion = PluginContract.Version,
            EntryAssembly = "absent.dll", EntryType = "Absent" };
        Directory.CreateDirectory(Path.Combine(folder, id));
        File.WriteAllText(Path.Combine(folder, id, "plugin.json"), JsonSerializer.Serialize(manifest));
        const string identity = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string marker = Path.Combine(data, "plugin-compatibility", identity, "plugins-dll-consent.v1");
        string list = Path.Combine(data, "plugins-disabled.json");

        var palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), false, false);
        var pane = new PluginsPane { DialogTheme = LauncherDialogTheme.FromPalette(palette, true) };
        static SolidColorBrush Brush(Windows.UI.Color color) => new(color);
        pane.ApplyPalette(Brush(palette.Surface), Brush(palette.Line), Brush(palette.Text), Brush(palette.Muted),
            Brush(palette.AccentStrong), Brush(palette.AccentSoft), Brush(palette.OnAccentSoft));
        var container = new Grid();
        container.Children.Add(pane);
        window.Content = container;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1040, 760));
        window.AppWindow.Show(false);
        await WaitAsync(() => pane.IsLoaded && pane.XamlRoot != null, "plugin pane");

        int failures = 0;
        foreach (string language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            int before = failures, total = 0;
            void Check(bool ok, string step)
            {
                total++;
                if (ok) return;
                failures++;
                Program.Record($"FAIL {language} {step}");
            }

            var services = new LauncherPluginServices(() => language, () => "Test", () => throw new InvalidOperationException(),
                () => throw new InvalidOperationException(), new());
            var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            pane.ApplyLocalization(text);
            File.WriteAllText(list, JsonSerializer.Serialize(new[] { id }));
            var host = new LauncherPluginHost(services);
            host.ScanForNew(initiallyDisabled: true);
            var plugin = host.Plugins.Single();
            if (!plugin.UserDisabled) throw new InvalidOperationException("Expected disabled fixture");
            plugin.Identity = identity; // No DLL is loaded by this UI test.
            pane.AttachHost(host);
            async Task ActionAsync(bool grant, bool confirm = false)
            {
                pane.StatusText.Text = "";
                var menu = (StackPanel)pane.BuildMoreMenu(plugin, id);

                container.Children.Add(menu);
                await WaitAsync(() => menu.IsLoaded, "plugin menu");
                var button = menu.Children.OfType<Button>().Single(b =>
                    AutomationProperties.GetAutomationId(b) == $"PluginMenu_{id}_legacy");
                Check(button.Content as string == text.Get(grant ? "pluginsUseLegacy" : "pluginWorkerOne"), "action");

                await PressAsync(button);
                container.Children.Remove(menu);
                if (!grant) return;
                ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(pane.XamlRoot)
                    .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault();
                await WaitAsync(() => Dialog() is { IsLoaded: true }, "risk dialog");
                var dialog = Dialog()!;
                Check(dialog.DefaultButton == ContentDialogButton.Close &&
                    (dialog.Title as TextBlock)?.Text == id &&
                    (dialog.Content as TextBlock)?.Text == text.Get("pluginLegacyOneRisk") &&
                    dialog.PrimaryButtonText == text.Get("pluginsConfirmLegacy") && dialog.CloseButtonText == text.Get("cancel"),
                    "risk text and default cancel");
                await AiChatDrawerPane.ClickDialogAsync(dialog, confirm);
                await WaitAsync(() => Dialog() is null && (!confirm || pane.StatusText.Text.Length > 0), "dialog close");
            }

            await ActionAsync(true);
            Check(!host.LegacyRequested(plugin), "cancel");
            await ActionAsync(true, true);
            Check(host.LegacyRequested(plugin) && pane.StatusText.Text == text.Get("pluginRestartOne"), "grant");
            await ActionAsync(false);
            Check(!File.Exists(marker) && pane.StatusText.Text == text.Get("pluginRestartOne"), "revoke");
            File.WriteAllText(marker, "invalid");
            Check(!host.LegacyRequested(plugin), "invalid consent");
            File.Delete(marker);
            Directory.CreateDirectory(marker);
            await ActionAsync(true, true);
            Check(!host.LegacyRequested(plugin) && pane.StatusText.Text == text.Get("pluginsModeFailure"), "write denied");
            Directory.Delete(marker);
            host.Shutdown();
            Program.Record($"{language} plugin checks {total - (failures - before)}/{total}");
        }
        if (failures != 0) throw new InvalidOperationException($"{failures} plugin mode checks failed.");
    }

    private static async Task WaitAsync(Func<bool> ready, string step)
    {
        for (int i = 0; i < 100; i++)
        {
            if (ready()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException(step);
    }

    private static async Task PressAsync(Button button)
    {
        var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Clicked(object sender, RoutedEventArgs args) => clicked.TrySetResult();
        button.Click += Clicked;
        try
        {
            AiChatDrawerPane.Press(button);
            await clicked.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        finally { button.Click -= Clicked; }
    }
}
