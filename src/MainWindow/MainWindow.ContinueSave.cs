using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly ContinueSave _continueSave = new();

    private void RefreshHomeSaves(LaunchPlan? completedPlan = null)
    {
        if (_closed || SavePickerButton is null) return;
        _ = _modules.Save.RunAsync("saves.home", () =>
        {
            string? Selected() => !_closed && CanPickHomeSave() ? SelectedRepository : null;
            var settings = _settingsSession.Current;
            string? repo = Selected();
            Func<string?> route = static () => null;
            if (repo is not null && settings.FindInstalled(repo) is { } installed)
            {
                if (completedPlan is not null)
                {
                    var environment = new Dictionary<string, string>(completedPlan.Env, StringComparer.OrdinalIgnoreCase);
                    route = () => LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
                }
                else
                    route = GameLaunchPlanner.PreviewSaveRoute(settings, installed, _repositories.AdapterFor(repo),
                        VersionFor(repo, installed.Version), ActiveRepositoryCatalog);
            }
            return _continueSave.RefreshAsync(_settingsSession, Selected,
                profile => profile == 0 ? _text.Get("savesOriginal") : string.Format(_text.Get("savesProfile"), profile),
                () =>
                {
                    SavePickerPanel.Dismiss();
                    UpdateSavePicker();
                }, UpdateSavePicker, _modules.Save.Token, route);
        });
    }

    private bool CanPickHomeSave()
    {
        if (_launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen || GameSettingsSession.IsRunning ||
            LaunchButtonNeedsGameDirectory()) return false;
        string? repo = SelectedRepository;
        if (string.IsNullOrWhiteSpace(repo) || repo == CustomRepositoryId) return false;
        var installed = _settingsSession.Current.FindInstalled(repo);
        string wanted = RepositoryPickerPanel.SelectedVersion;
        return installed is not null && BlockedLaunchVersion(repo, wanted) is null && RepositoryInstallAction(installed, wanted) is null;
    }

    private string SlotLabel(SaveSlot slot) => slot.IsAutosave
        ? _text.Get("continueSaveAutosave")
        : string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveSlotFormat"), LauncherSaves.ManualSlotLabel(slot.SlotNumber!.Value));

    private LauncherSavePickerPanel.Entry SaveEntry(LauncherSaves.SlotChoice choice, string? status = null)
    {
        var slot = choice.Slot;
        var (title, percent) = slot.DisplayProgress();
        return new($"HomeSaveSlot{slot.SlotNumber:D2}", slot.SlotNumber!.Value, SlotLabel(slot), title, percent, slot.ModifiedLabel,
            status, () => SelectHomeSave(choice));
    }

    private string SaveSummary() => _continueSave.Featured is { } choice
        ? string.Format(_text.Get(choice.IsActive ? "homeSavePending" : "homeSaveModified"), SaveEntry(choice).Label)
        : _text.Get(_continueSave.HasPending ? "homeSaveUnverified" : !_continueSave.RouteAvailable ? "savesProfileUnavailable" : "homeSaveEmpty");

    private void UpdateSavePicker()
    {
        if (SavePickerButton is null) return;
        var slot = _continueSave.Featured?.Slot;
        SaveBadgeText.Text = slot is null ? "—" : slot.IsAutosave ? "AU" : LauncherSaves.ManualSlotLabel(slot.SlotNumber!.Value);
        RefreshSaveBadgeMask();
        var title = _text.Get("continueSavePickSlot");
        string summary = SaveSummary();
        AutomationProperties.SetName(SavePickerButton, title);
        AutomationProperties.SetItemStatus(SavePickerButton, summary);
        if (_frameAnchor == SavePickerButton && !_frameClosing && FramePreview.Visibility == Visibility.Visible)
            DisplayFramePreview();
        SavePickerButton.IsEnabled = !_launchInFlight && !GameSettingsSession.IsRunning;
        if (SavePickerPanel.IsOpen) FillSavePicker();
        _spatialCentersValid = false;
    }

    private void SavePickerButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) SavePickerButton_Click(sender, new RoutedEventArgs());
    }

    private void SavePickerButton_Click(object sender, RoutedEventArgs args)
    {
        if (MainInteractionBlocked || _launchInFlight || GameSettingsSession.IsRunning || !SavePickerButton.IsLoaded) return;
        HideFramePreview();
        if (_pickerPalettePending) ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        SavePickerPanel.SetCloudFeedback(_cloudSignInPending ? _text.Get("accountWaiting") : "");
        FillSavePicker();
        PlayThemeSound("selected");
        SavePickerPanel.Show(!ShellMotion || _reduceMotion);
    }

    private void FillSavePicker()
    {
        bool available = CanPickHomeSave();
        var selected = _continueSave.Featured;
        string summary = available ? SaveSummary() : _text.Get("homeSaveEmpty");
        SavePickerPanel.SetRows(available ? _continueSave.Options.Select(option =>
            SaveEntry(option, ReferenceEquals(option, selected) ? summary : null)) : [],
            summary, _text.Get("continueSaveOpenManager"));
        RefreshPickerCloud();
    }

    private void SelectHomeSave(LauncherSaves.SlotChoice option)
    {
        if (MainInteractionBlocked || !CanPickHomeSave() || SelectedRepository is not { Length: > 0 } repo) return;
        var result = _continueSave.Select(_settingsSession, repo, option);
        if (result == ContinueSave.Selection.Ready) PlayThemeSound("select");
        else ShowLauncherNotice("saves.changed", _text.Get("savesHeading"),
            _text.Get(result == ContinueSave.Selection.Stale ? "savesFolderChanged" : "savesSelectionSaveFailed"));
        RefreshHomeSaves();
    }
}
