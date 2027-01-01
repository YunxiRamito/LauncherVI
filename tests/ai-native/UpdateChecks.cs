using LauncherVI.Engine;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class UpdatePane
{
    internal static async Task CheckPreferencesAsync(Window host)
    {
        var pane = new UpdatePane();
        host.Content = pane;
        host.AppWindow.IsShownInSwitchers = false;
        host.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 960, 720));
        host.AppWindow.Show(false);
        var text = new LauncherText(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), "zh-CN");
        pane.ApplyLocalization(text);
        var snapshot = new UpdateUiSnapshot(UpdateUiActivity.Downloading, "fixture", SourceConfigured: true,
            BackgroundDownload: true, UpdateMode: UpdateSettings.ModeSilent, AutoProbeSource: true);
        pane.SetState(snapshot);
        await Task.Delay(100);
        using var modules = new ModuleManager(fault => Program.Fail(new Exception(fault.ToString())));
        using var pending = new CancellationTokenSource();
        var download = new UpdateOperation();
        download.TryBegin(pending, automatic: true);
        int writes = 0, rejected = 0, effects = 0;
        bool accept = false;
        bool Commit() { writes++; return accept; }
        void Effect() => effects++;
        string failure = text.Get("updatePreferenceSaveFailed");
        void Failed()
        {
            rejected++;
            pane.SetState(snapshot);
            pane.ShowPreferenceFailure(key => text.Get(key));
        }
        var binding = new UpdatePreferences(modules.Update, new(_ => Commit(), (_, _) => Commit(), _ => Commit()),
            new(), new(), download, () => false, Effect, Effect, Effect, () => snapshot,
            () => "fixture", next => snapshot = next, Failed);
        pane.UpdateModeChanged += binding.ModeChanged;
        pane.SourcePreferenceChanged += binding.SourceChanged;
        pane.UpdateModeComboBox.SelectedItem = pane.UpdateModeManualItem;
        await Task.Delay(50);
        if (writes != 1 || rejected != 1 || !ReferenceEquals(pane.UpdateModeComboBox.SelectedItem, pane.UpdateModeSilentItem) ||
            pane.StatusDetail.Text != failure || pane.StatusDetail.Visibility != Visibility.Visible)
            throw new Exception($"Mode rollback failed {writes}/{rejected} {pane.StatusDetail.Text}");
        pane.AutoProbeToggle.IsOn = false;
        await Task.Delay(50);
        if (writes != 2 || rejected != 2 || !pane.AutoProbeToggle.IsOn || pane.StatusDetail.Text != failure ||
            effects != 0 || !download.Busy || pending.IsCancellationRequested)
            throw new Exception($"Source rollback failed {writes}/{rejected} {effects}");
        accept = true;
        pane.UpdateModeComboBox.SelectedItem = pane.UpdateModeManualItem;
        if (writes != 3 || effects != 2 || download.Busy || snapshot.Activity != UpdateUiActivity.Available ||
            !snapshot.CanInstall) throw new Exception("Manual update transition failed");
        modules.Dispose();
        pane.AutoProbeToggle.IsOn = false;
        if (writes != 3) throw new Exception("Preference write after close");
        await SettingsPane.CheckLanguageAsync(host);
        Program.Record("PASS rejected mode/source, hint, active transfer, manual transition and shutdown");
    }
}

public sealed partial class SettingsPane
{
    internal static async Task CheckLanguageAsync(Window host)
    {
        var text = new LauncherText(System.Globalization.CultureInfo.GetCultureInfo("en"), "en");
        var pane = new SettingsPane { _launcherText = text, _text = text.Get };
        host.Content = pane;
        pane.UpdateLanguageControls();
        await Task.Delay(100);
        int count = 0;
        pane.LanguageChangeRequested += code =>
        {
            if (++count == 2) text.SetLanguage(code);
        };
        pane.LanguageSelector.SelectedIndex = pane.IndexOfLanguage("ja");
        await Task.Delay(50);
        if (count != 1 || pane.LanguageSelector.SelectedIndex != pane.IndexOfLanguage("en"))
            throw new InvalidOperationException("Language rejection not restored");
        pane.LanguageSelector.SelectedIndex = pane.IndexOfLanguage("ja");
        await Task.Delay(50);
        if (count != 2 || text.LanguageOverride != "ja" || pane.LanguageSelector.SelectedIndex != pane.IndexOfLanguage("ja"))
            throw new InvalidOperationException("Language change reentry");
        Program.Record("PASS language rejection, rollback and retry");
    }
}
