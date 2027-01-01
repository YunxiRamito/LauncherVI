namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly RepositoryIcons _icons;
    private Task _selectedIconLoad = Task.CompletedTask;

    private async Task LoadSelectedIconAsync(string repo, string? logo)
    {
        if (_closed) return;
        try
        {
            bool Current() => !_closed && string.Equals(SelectedRepository, repo, StringComparison.OrdinalIgnoreCase);
            string path = await _icons.SelectedAsync(repo, logo, () => !_network.ManualOffline, Current);
            if (Current() && path.Length > 0) RepositoryPicker.UpdateSelectionIcon(repo, path);
        }
        catch (OperationCanceledException) when (_closed) { }
    }

    private void StartIconPrefetch() => _ = _modules.Repository.RunAsync("icons.prefetch", PrefetchAsync);

    private Task PrefetchAsync()
    {
        string selected = RepositoryPickerPanel.SelectedRepo;
        var projects = _repositories.Local().Projects().Select(project => (project.Repo, project.Logo));
        return _icons.RefreshAsync(_modules.Repository, projects, selected,
            action => _appearanceDispatcher?.TryEnqueue(action.Invoke),
            path => RepositoryPicker.UpdateSelectionIcon(selected, path), PreferencesPane.RefreshRepositoryIcons);
    }

    private void DisposeIconPrefetch() => _icons.Stop(_modules.Repository);
}
