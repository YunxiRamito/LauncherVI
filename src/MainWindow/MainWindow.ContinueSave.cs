using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly ContinueSave _continueSave = new();
    private MenuFlyout? _saveMenu;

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
                    _saveMenu?.Hide();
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

    private string DescribeSlot(SaveSlot slot) => string.Join(" · ",
        new[] { SlotLabel(slot), slot.CleanTitle, slot.ModifiedLabel }.Where(s => s.Length > 0));

    private string SaveSummary() => _continueSave.Featured is { } choice
        ? string.Format(_text.Get(choice.IsActive ? "homeSavePending" : "homeSaveModified"), DescribeSlot(choice.Slot))
        : _text.Get(_continueSave.HasPending ? "homeSaveUnverified" : !_continueSave.RouteAvailable ? "savesProfileUnavailable" : "homeSaveEmpty");

    private void UpdateSavePicker()
    {
        if (SavePickerButton is null) return;
        var slot = _continueSave.Featured?.Slot;
        SaveBadgeText.Text = slot is null ? "—" : slot.IsAutosave ? "AU" : LauncherSaves.ManualSlotLabel(slot.SlotNumber!.Value);
        var title = _text.Get("continueSavePickSlot");
        string summary = SaveSummary();
        AutomationProperties.SetName(SavePickerButton, title);
        AutomationProperties.SetItemStatus(SavePickerButton, summary);
        ToolTipService.SetToolTip(SavePickerButton, title);
        SavePickerButton.IsEnabled = !_launchInFlight && !GameSettingsSession.IsRunning;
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
        if (MainInteractionBlocked || _saveMenu != null || _launchInFlight || GameSettingsSession.IsRunning) return;
        HideFramePreview();
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight, AreOpenCloseAnimationsEnabled = false };
        bool available = CanPickHomeSave();
        var selected = _continueSave.Featured;
        bool manageRequested = false;
        if (available && _continueSave.Options.Count > 0)
        {
            foreach (var option in _continueSave.Options)
            {
                var slot = option.Slot;
                var item = new MenuFlyoutItem { Text = DescribeSlot(slot) };
                if (ReferenceEquals(option, selected))
                {
                    item.Icon = new SymbolIcon(Symbol.Accept);
                    AutomationProperties.SetItemStatus(item, SaveSummary());
                }
                AutomationProperties.SetAutomationId(item, $"HomeSaveSlot{slot.SlotNumber:D2}");
                ToolTipService.SetToolTip(item, item.Text);
                item.Click += (_, _) => SelectHomeSave(option);
                menu.Items.Add(item);
            }
        }
        else menu.Items.Add(new MenuFlyoutItem { Text = available ? SaveSummary() : _text.Get("homeSaveEmpty"), IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = _text.Get("continueSaveOpenManager") };
        AutomationProperties.SetAutomationId(manage, "HomeSaveManage");
        manage.Click += (_, _) => manageRequested = true;
        menu.Items.Add(manage);
        LauncherDialog.ApplyFlyoutPalette(menu, LauncherDialogTheme.FromPalette(
            _shellPalette, EffectiveWindowStyle == AppearanceWindowStyle.Windows11));
        if (ShellMotion && !_reduceMotion) AnimateSaveMenu(menu);
        menu.Closed += (_, _) =>
        {
            if (_saveMenu != menu) return;
            _saveMenu = null;
            SyncHomePanelShade();
            if (manageRequested) DispatcherQueue.TryEnqueue(() =>
            {
                if (!MainInteractionBlocked) OpenSettingsCategory(PreferencesPane.SelectSavesCategory, SavePickerButton, "savesSection");
            });
        };
        PlayThemeSound("selected");
        if (!SavePickerButton.IsLoaded || SavePickerButton.XamlRoot == null) return;
        menu.ShowAt(SavePickerButton);
        _saveMenu = menu;
        SyncHomePanelShade();
    }

    private static void AnimateSaveMenu(MenuFlyout menu)
    {
        var scale = new ScaleTransform { ScaleX = LauncherButtonMotion.SheetScale, ScaleY = LauncherButtonMotion.SheetScale };
        var offset = new TranslateTransform { Y = LauncherButtonMotion.SheetOffset };
        MenuFlyoutPresenter? surface = null;
        Storyboard? motion = null;
        bool closing = false, finished = false;
        menu.Opened += (_, _) =>
        {
            DependencyObject? node = menu.Items[0];
            while (node != null && node is not MenuFlyoutPresenter) node = VisualTreeHelper.GetParent(node);
            if (node is not MenuFlyoutPresenter presenter) return;
            surface = presenter;
            surface.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1);
            surface.RenderTransform = new TransformGroup { Children = { scale, offset } };
            surface.Opacity = 0;
            motion = LauncherButtonMotion.SheetTransition(surface, scale, offset, true);
            motion.Begin();
        };
        menu.Closing += (_, e) =>
        {
            if (finished || surface is not { IsLoaded: true }) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            surface.IsHitTestVisible = false;
            // 反向动画先读取当前帧，停止原动画后基础值会复原。
            var exit = LauncherButtonMotion.SheetTransition(surface, scale, offset, false);
            motion?.Stop();
            motion = exit;
            exit.Completed += (_, _) => { finished = true; menu.Hide(); };
            exit.Begin();
        };
        menu.Closed += (_, _) => motion?.Stop();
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
