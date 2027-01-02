using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static LauncherVI.AiChatDrawerPane;

namespace LauncherVI;

public sealed partial class LaunchParamsPane
{
    private sealed class OfflineProfiles : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
    }

    internal async Task CheckPortProfilesAsync(Window window)
    {
        // Exercise the real controls and settings transaction without a catalog request or a game process.
        using var offline = new HttpClient(new OfflineProfiles());
        await LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(offline, default, markAutoRefresh: true);
        _repos.Current = new RepositoryCatalog { Repositories = [new RepositoryRecord { Repo = "TrustNo1/Darner" }] };
        var pane = new LaunchParamsPane();
        pane.AttachServices(_directoryAccess, _repos, _access);
        var settings = _access.Current;
        settings.Ui.SelectedRepo = LauncherLocalRepository.Id;
        settings.GameDir = Directory.CreateDirectory(Path.Combine(Program.Root, "游戏 目录")).FullName;
        string exe = Path.Combine(Program.Root, "WingVIn.exe");
        string other = Path.Combine(Program.Root, "other.exe");
        File.WriteAllText(exe, "fixture");
        File.WriteAllText(other, "fixture");
        settings.Ui.CustomRepositoryExecutable = exe;
        if (!LauncherSettingsStore.Save(settings)) throw new Exception("Cannot save local launch fixture");
        var palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), true, false);
        static Brush Paint(Windows.UI.Color color) => new SolidColorBrush(color);
        pane.ApplyPalette(Paint(palette.Surface), Paint(palette.Line), Paint(palette.Text), Paint(palette.Muted),
            Paint(palette.AccentStrong), Paint(palette.AccentSoft));
        pane.ApplyLocalization(new LauncherText(CultureInfo.GetCultureInfo("zh-CN"), "zh-CN"));
        window.Content = pane;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1000, 850));
        window.AppWindow.Show(false);
        await Until(() => pane.IsLoaded && pane.ActualWidth > 0, "port profile window ready");
        pane.Refresh();
        const string key = "display.fullscreen";
        OptionBinding? Row(string option) => pane._activeOptionBindings.FirstOrDefault(row => row.Option.Key == option);
        await Until(() => pane._activeProfile?.Id == "wingvin" && Row(key)?.InputControl is ComboBox
                { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 } && pane.PictureCard.Visibility == Visibility.Collapsed
            && pane.RepositoryOptionsButton.IsEnabled, "WingVIn local profile and local argument editor");
        var combo = (ComboBox)Row(key)!.InputControl;
        var option = combo.Items.OfType<ComboBoxItem>().Single(item => item.Tag is "false");
        combo.SelectedItem = option;
        string? Saved() => LauncherSettingsStore.Load(persistMigration: false)
            .GetPortProfileValue(CustomLaunch.WingVInRepository, key);
        await Until(() => pane.PreviewValue.Text.Contains("--set display.fullscreen=false") && Saved() == "false",
            "WingVIn toggle persisted and previewed");
        Press(Row(key)!.ResetButton!);
        await Until(() => !pane.PreviewValue.Text.Contains("display.fullscreen") && Saved() is null,
            "WingVIn reset button restores inheritance");
        combo.SelectedItem = option;
        await Until(() => Saved() == "false", "WingVIn setting saved again");
        settings.Ui.CustomRepositoryExecutable = other;
        pane.Refresh();
        await Until(() => pane._activeProfile is null && pane.PictureCard.Visibility == Visibility.Visible &&
            pane.PreviewValue.Text.Contains("other.exe") && !pane.PreviewValue.Text.Contains("--set") &&
            !pane.PreviewValue.Text.Contains("--game"), "other local executable has no WingVIn options");
        settings.Ui.CustomRepositoryExecutable = exe;
        pane.Refresh();
        await Until(() => Row(key)?.InputControl is ComboBox { SelectedItem: ComboBoxItem { Tag: "false" } } &&
            pane.PreviewValue.Text.Contains("display.fullscreen=false"), "WingVIn selection restored");
        settings.Ui.SelectedRepo = "TrustNo1/Darner";
        pane.Refresh();
        await Until(() => pane._activeProfile?.Id == "darner" && pane.PortProfileHost.Visibility == Visibility.Visible
            && Row("darner_launcher")?.InputControl is ComboBox { IsLoaded: true, ActualWidth: > 0 } &&
            Row(key) is null, "Darner profile and startup option visible");
        Program.Record("PASS WingVIn and Darner profiles");
    }
}
