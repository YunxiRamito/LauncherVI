using LauncherVI.Ai;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private AiLauncherContext? CaptureAiLauncherContext()
    {
        if (_closed || !DispatcherQueue.HasThreadAccess)
            return null;

        // Describe the surface behind the drawer. Browsing a version list does not change
        // the launch target until a version is explicitly chosen.
        string page = RepositoryPicker.IsOpen ? "repository-picker"
            : ConsolePane.IsOpen ? "diagnostics"
            : ParamsFlyout.IsOpen ? "launch-params"
            : PreferencesPane.IsOpenAndActive ? PreferencesPane.AiContextPage
            : "home";
        var catalog = LauncherRuntime.RepositoryCatalog;
        var selected = SelectedRepository is { Length: > 0 } repo ? catalog?.Find(repo) : null;
        string? viewing = RepositoryPicker.IsOpen ? RepositoryPickerPanel.AiViewingRepository : null;
        string version = RepositoryPickerPanel.SelectedVersion;
        // Do not transmit custom local install names, custom paths or arbitrary version labels.
        return new AiLauncherContext(page, _text.Language, selected?.Repo,
            selected?.Versions.FirstOrDefault(v => string.Equals(v.Name, version, StringComparison.OrdinalIgnoreCase))?.Name,
            viewing is null ? null : catalog?.Find(viewing)?.Repo,
            selected is not null && LauncherRuntime.InstalledFor(selected.Repo) is not null,
            LauncherProcess.IsRunningNoPump(_gameProcess), catalog?.Repositories.Count,
            LauncherRuntime.Jobs.Active().Select(job => job.Kind).ToArray());
    }
}

public sealed partial class LauncherRepositoryPickerPanel
{
    internal string? AiViewingRepository => _level == Level.Versions ? _versionRepo : null;
}

public sealed partial class SettingsPane
{
    internal string AiContextPage => _selectedIndex < 0 || _selectedIndex >= _categories.Length
        ? "settings"
        : (_categories[_selectedIndex].Tag as string) switch
        {
            "gameDirectory" => "settings/directories",
            "launchParams" => "settings/launch-params",
            "savesSection" => "settings/saves",
            "repositorySection" => "settings/repositories",
            "modsSection" => "settings/mods",
            "workshopSection" => "settings/workshop",
            "pluginsSection" => "settings/plugins",
            "aiIntegration" => "settings/ai",
            string tag when LauncherProtocol.TryNormalizePage("settings/" + tag, out var page) => page,
            _ => "settings"
        };
}
