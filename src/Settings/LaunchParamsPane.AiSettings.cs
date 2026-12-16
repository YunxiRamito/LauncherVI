using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal LaunchParamsPane AiLaunchParams => LaunchParamsControl;
}

public sealed partial class LaunchParamsPane
{
    internal PortLaunchProfile? AiSelectedProfile() => ResolveCurrentProfile();

    // A closed settings pane will render the correct subpage on its next normal Refresh.
    // If already visible, refresh the same controls and scroll to the modified row.
    internal void RevealAiOption(PortLaunchProfile profile, string key, bool binding)
    {
        var page = profile.Pages.FirstOrDefault(p => binding ? ShouldRenderAsKeybindsPage(profile, p) :
            p.Sections.Any(section => section.Options.Any(option => option.Key == key)));
        if (page is null || IsCapturingKeybind) return;
        _activeProfilePageId = page.Id;
        _advancedModifiedOnly = false;
        _advancedSearchQuery = _keybindsFilterQuery = string.Empty;
        if (!IsLoaded || Visibility != Visibility.Visible) return;
        Refresh();
        FrameworkElement? target = binding
            ? _keybindRows.FirstOrDefault(row => row.Action.Key == key)?.RowContainer
            : _activeOptionBindings.FirstOrDefault(row => row.Option.Key == key)?.RowRoot;
        if (target != null) DispatcherQueue.TryEnqueue(() =>
        {
            if (target.IsLoaded && _activeProfilePageId == page.Id) target.StartBringIntoView();
        });
    }
}
