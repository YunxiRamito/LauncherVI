using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CommandPaletteIndex BuildCommandPaletteIndex()
    {
        var index = new CommandPaletteIndex();
        string action = _text.Get("commandPaletteAction");
        string page = _text.Get("commandPalettePage");

        void Shortcut(string key, string hint, Func<Task> run) =>
            index.Add(new(-1, hint, _text.Get(key), hint, null, key), run, shortcut: true);

        Shortcut("taskCenterTitle", action + "  Ctrl+J", () =>
        {
            OpenTaskCenter();
            return Task.CompletedTask;
        });
        Shortcut("commandPaletteRecovery", action, ShowLaunchRecoveryAsync);
        Shortcut("shellProjects", action, () => OpenRepositoryPickerForAsync(null));
        Shortcut("consoleHeading", action, () =>
        {
            OpenConsolePane();
            return Task.CompletedTask;
        });
        Shortcut("gameDirOpenGame", action, RevealPaletteGameDirectoryAsync);
        Shortcut("updateCheck", action, () => CheckForUpdatesAsync(interactive: true));
        Shortcut("shellHome", page + "  Ctrl+1", () => NavigateToAsync(ShellPage.Home));
        if (MultiplayerPageEnabled)
            Shortcut("shellMultiplayer", page + "  Ctrl+5", () => NavigateToAsync(ShellPage.Multiplayer));
        Shortcut("shellLaunch", page + "  Ctrl+2", () => NavigateToAsync(ShellPage.Launch));
        Shortcut("workshopSection", page + "  Ctrl+3", () => NavigateToAsync(ShellPage.Workshop));
        Shortcut("settings", page + "  Ctrl+4", () => NavigateToAsync(ShellPage.Settings));
        Shortcut("modsSection", _text.Get("workshopSection"), () => NavigatePaletteAsync(ShellPage.Workshop, PreferencesPane.SelectModsCategory));
        Shortcut("pluginsSection", _text.Get("workshopSection"), () => NavigatePaletteAsync(ShellPage.Workshop, PreferencesPane.SelectPluginsCategory));
        Shortcut("skinThemesSection", _text.Get("workshopSection"), () => NavigatePaletteAsync(ShellPage.Workshop, PreferencesPane.SelectThemesCategory));

        AddSource("settings", () => AddSettingCommands(index));
        AddSource("database", () => AddDatabaseCommands(index));
        AddSource("repositories", () => AddRepositoryCommands(index));
        AddSource("workshop", () => AddWorkshopCommands(index));
        return index;

        static void AddSource(string source, Action build)
        {
            // A stale catalog or a pane still being initialized must not
            // disable unrelated commands or prevent opening the task center.
            try { build(); }
            catch (Exception error)
            {
                LauncherLog.Write("ui", $"Command palette skipped {source} ({error.GetType().Name}).");
            }
        }
    }

    private async Task NavigatePaletteAsync(ShellPage page, Action reveal)
    {
        var navigation = NavigateToAsync(page);
        int ticket = _navigationGeneration;
        await navigation;
        if (!_closed && ticket == _navigationGeneration && _visiblePage == page &&
            PreferencesPane.IsOpenAndActive && !PreferencesPane.HasOpenTransientPopup) reveal();
    }

    private void AddSettingCommands(CommandPaletteIndex index)
    {
        foreach (var result in PreferencesPane.PaletteSettings())
        {
            index.Add(result, () => NavigatePaletteAsync(ShellPage.Settings,
                () => PreferencesPane.OpenPaletteSetting(result)));
        }
    }

    private void AddDatabaseCommands(CommandPaletteIndex index)
    {
        string database = _text.Get("shellLaunch");
        foreach (var section in Enum.GetValues<ScoutSection>())
        {
            string title = Db(ScoutTabKeys[(int)section]);
            index.Add(new(-1, database, title, database, null, Db("Title")),
                () => NavigateToAsync(ShellPage.Launch, section));
        }
    }

    private void AddRepositoryCommands(CommandPaletteIndex index)
    {
        string repository = _text.Get("repositorySection");
        var projects = ActiveRepositoryCatalog?.Repositories ?? [];
        foreach (var project in RepositoryPickerPanel.VisibleProjects().Concat(projects)
                     .DistinctBy(item => item.Repo, StringComparer.OrdinalIgnoreCase))
        {
            var id = project.Repo;
            var title = project.Title(_text.Language);
            var caption = title == id ? repository : $"{repository}  /  {id}";
            index.Add(new(-1, repository, title, caption, null, id + " " + RepositoryColors.Label(id)),
                () => OpenRepositoryPickerForAsync(id));
        }
    }

    private void AddWorkshopCommands(CommandPaletteIndex index)
    {
        string workshop = _text.Get("workshopSection");
        foreach (var item in PreferencesPane.PaletteWorkshopItems)
        {
            string kind = item.Kind, id = item.Id;
            string context = $"{workshop}  /  {item.DisplayAuthor}";
            string keywords = $"{kind} {id} {string.Join(' ', item.Tags)} {string.Join(' ', item.TargetRepos)}";
            index.Add(new(-1, workshop, item.LocalizedTitle(_text.Language), context, null, keywords),
                () => NavigatePaletteAsync(ShellPage.Workshop, () => _ = _modules.Workshop.RunAsync("FocusWorkshopItemSafe", () => FocusWorkshopItemSafeAsync(kind, id))));
        }
    }

    private readonly GameDirectoryCommand _directoryCommand = new();

    private Task RevealPaletteGameDirectoryAsync() =>
        _modules.GameLaunch.RunAsync("game.directory", () => _directoryCommand.RunAsync(
            () => _settingsSession.Current.GameDir, LauncherPaths.RevealInExplorer,
            () => NavigatePaletteAsync(ShellPage.Settings, PreferencesPane.SelectGameDirectoryCategory),
            _modules.GameLaunch.Token));
}
