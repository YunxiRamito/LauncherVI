namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private static bool WorkshopOffline => LauncherOnlineStatus.Current.Mode == OnlineMode.Offline;
    private bool _catalogOffline;
    private bool _reloadOnReconnect;
    private CancellationTokenSource? _catalogRequest;

    private string CatalogReadOnlyMessage =>
        T("workshopCatalogReadOnly", "仅供浏览，成功刷新工坊后可安装。");

    // Update-center plugin requests can arrive before the workshop has ever
    // opened. Only a live response can populate _modUpdateCatalog. Disk
    // previews and stale dialog selections never grant permission to install.
    private bool CanInstallCatalogItem(WorkshopItem item)
    {
        if (WorkshopOffline) return false;
        if (item.Kind == "theme")
            return !_loading && !_themesUnavailable && CompareToInstalledTheme(item) >= 0 &&
                _items.Any(row => ReferenceEquals(row, item));
        return _modUpdateCatalog?.Any(row => ReferenceEquals(row, item)) == true;
    }

    private void WorkshopNetworkChanged() => DispatcherQueue.TryEnqueue(ApplyWorkshopNetwork);

    private void ApplyWorkshopNetwork()
    {
        bool offline = WorkshopOffline;
        if (!IsLoaded || _lifetime.IsCancellationRequested || offline == _catalogOffline) return;
        _catalogOffline = offline;
        if (offline)
        {
            _reloadOnReconnect = false;
            _extensionsUnavailable = _themesUnavailable = true;
            ++_modCheckGeneration;
            _modUpdateCatalog = null;
            _catalogRequest?.Cancel();
            if (_loadedOnce && IsWorkshopPageActive && _kindFilter is not ("save" or "preset"))
                RenderList();
            return;
        }

        // Reuse the shell's connectivity probe. No timer or retry loop in
        // the pane, and don't start a network request on an invisible page.
        _reloadOnReconnect = _loading || _loadedOnce;
        if (_reloadOnReconnect && !_loading) QueueWorkshopReconnect();
    }

    private void QueueWorkshopReconnect() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_reloadOnReconnect && !_loading && !WorkshopOffline && !_lifetime.IsCancellationRequested &&
            IsLoaded && IsWorkshopPageActive && _kindFilter is not ("save" or "preset"))
            _ = RefreshCatalogAsync();
    });

    private async Task<WorkshopCatalogSnapshot> ReadWorkshopCatalogAsync()
    {
        if (!WorkshopOffline)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _catalogRequest = request;
            try
            {
                var snapshot = await LauncherWorkshopClient.FetchCatalogAsync(request.Token, allowPreview: true);
                request.Token.ThrowIfCancellationRequested();
                if (!WorkshopOffline) return snapshot;
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested && request.IsCancellationRequested)
            {
                // Transition to offline while fetching. Keep the last visible catalogue.
            }
            finally { _catalogRequest = null; }
        }
        _lifetime.ThrowIfCancellationRequested();
        return new WorkshopCatalogSnapshot(_items, "", "offline", "offline", _items.Count > 0);
    }
}
