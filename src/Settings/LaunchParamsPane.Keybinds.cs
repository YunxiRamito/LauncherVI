using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace LauncherVI;

public sealed partial class LaunchParamsPane
{
    private KeybindEditor? _keybindEditor;
    private Border? _bindingsCard;
    private Border? _mouseOptionsCard;
    internal bool IsCapturingKeybind => _keybindEditor?.IsCapturing == true;
    internal bool TryHandleCaptureKeyDown(KeyRoutedEventArgs args) => _keybindEditor?.TryHandleCaptureKeyDown(args) == true;
    private void CancelKeybindCapture(bool playSound) => _keybindEditor?.CancelCapture(playSound);
    private void RefreshKeybindThemeVisuals() => _keybindEditor?.RefreshTheme();
    private void ApplyKeybindCornerRadius()
    {
        if (_keybindEditor != null) LauncherCornerStyle.Sweep(_keybindEditor.Root, _rounded);
    }

    private void ClearKeybindEditor()
    {
        _keybindEditor?.CancelCapture();
        _keybindEditor = null;
        _bindingsCard = null;
        _mouseOptionsCard = null;
    }

    private static IEnumerable<PortProfileOption> KeybindOptions(PortProfilePage page, PortKeybindSchema schema) =>
        page.Sections.SelectMany(s => s.Options).Concat(schema.Settings)
            .Where(o => !o.Kind.Equals("keybinds", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(o => o.Key, StringComparer.OrdinalIgnoreCase);

    private void RenderKeybindsPage(PortLaunchProfile profile, PortProfilePage page)
    {
        if (profile.KeybindSchema is not { } schema) return;
        string? installDir = CurrentProfileInstallDir();
        string version = LauncherRuntime.Settings.Ui.SelectedVersion;
        _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
        AddProfileFilterBar(_loc("paramsFlyoutSearchKeys"), ApplyKeybindsFilter);
        _keybindEditor = new KeybindEditor(this, profile, _controlsIni, installDir, CurrentLocale, _loc,
            id => SoundRequested?.Invoke(this, id), SetProfileSyncStatus, () =>
            {
                _controlsIni = _keybindEditor!.Document;
                UpdateSubPageNavVisuals();
                ApplyKeybindsFilter();
                UpdatePreview();
            }, () => _activeProfile == profile && _activeProfilePageId == page.Id
                && _activeRepo == LauncherRuntime.Settings.Ui.SelectedRepo && version == LauncherRuntime.Settings.Ui.SelectedVersion
                && installDir == CurrentProfileInstallDir(), _profileMotion, () => DialogTheme);

        _subPageFocusStops.AddRange(_keybindEditor.FocusStops);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = _loc("keybindsBindingsHint"), Style = (Style)Resources["PaneHintStyle"] });
        stack.Children.Add(_keybindEditor.Root);
        _bindingsCard = new Border { Style = (Style)Resources["PaneCardStyle"], Child = stack };
        SubPageContentHost.Children.Add(_bindingsCard);

        var options = KeybindOptions(page, schema).ToList();
        if (options.Count > 0)
        {
            var body = new StackPanel { Spacing = 10 };
            var title = new TextBlock { Text = _loc("keybindsSettingsTitle"), Style = (Style)Resources["PaneLabelStyle"] };
            AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            body.Children.Add(title);
            foreach (var option in options)
            {
                var binding = BuildOptionRow(profile, option, CurrentLocale, showIniKey: false);
                _activeOptionBindings.Add(binding);
                if (binding.ResetButton is not null) _subPageFocusStops.Add(binding.ResetButton);
                body.Children.Add(binding.RowRoot);
            }
            _mouseOptionsCard = new Border { Style = (Style)Resources["PaneCardStyle"], Child = body };
            SubPageContentHost.Children.Add(_mouseOptionsCard);
        }
        _searchableEmptyCard = CreateProfileEmptyState();
        SubPageContentHost.Children.Add(_searchableEmptyCard);
        ApplyKeybindsFilter();
    }

    private void ApplyKeybindsFilter()
    {
        if (_keybindEditor == null || _activeProfile == null) return;
        var terms = _advancedSearchQuery.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        int modified = _keybindEditor.ModifiedCount;
        bool any = false;
        foreach (var binding in _activeOptionBindings)
        {
            var option = binding.Option;
            bool changed = LauncherPortProfiles.IsModified(_activeProfile, option, stored, _settingsIni, _controlsIni);
            if (changed) modified++;
            string value = LauncherPortProfiles.ResolveEffectiveValue(_activeProfile, option, stored, _settingsIni, _controlsIni);
            string search = $"{option.Key} {option.Label(CurrentLocale)} {option.Description(CurrentLocale)} {value}";
            bool show = (!_advancedModifiedOnly || changed)
                && terms.All(t => search.Contains(t, StringComparison.OrdinalIgnoreCase));
            binding.RowRoot.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            any |= show;
        }
        if (_mouseOptionsCard != null) _mouseOptionsCard.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _keybindEditor.Filter(_advancedSearchQuery, _advancedModifiedOnly);
        _bindingsCard!.Visibility = _keybindEditor.HasResults ? Visibility.Visible : Visibility.Collapsed;
        _searchableEmptyCard!.Visibility = any || _keybindEditor.HasResults ? Visibility.Collapsed : Visibility.Visible;
        UpdateProfileFilterCount(modified);
    }
}
