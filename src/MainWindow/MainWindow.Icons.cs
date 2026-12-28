using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Icon warm-up. The catalogue has 65 repositories; resolving every icon at once
/// would open 65 sockets and stall the list, so the source launcher walks them in
/// a small parallel window and repaints as each one lands. This mirrors that.
/// </summary>
public sealed partial class MainWindow
{
    private const int IconPrefetchConcurrency = 6;
    private CancellationTokenSource? _iconPrefetchAction;
    private int _iconPrefetchGeneration;
    private Task _selectedIconLoad = Task.CompletedTask;

    private async Task LoadSelectedIconAsync(string repo, string logo)
    {
        if (_closed || LauncherOnlineStatus.ManualOffline) return;
        try
        {
            string path = await LauncherRepositoryPickerPanel.EnsureIconAsync(repo, logo, _lifetime.Token);
            if (!_closed && path.Length > 0) RepositoryPicker.UpdateSelectionIcon(repo, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or HttpRequestException or OperationCanceledException or UriFormatException)
        {
            // Keep the local symbol. A missing image must not block switching versions.
        }
    }

    private void StartIconPrefetch()
    {
        // 只 Cancel 不 Dispose：上一轮预取任务可能还挂在 gate.WaitAsync(token) 上，
        // 提前 Dispose 会把它变成 ObjectDisposedException（虽然被吞，但那一轮预取就废了）。
        // CTS 没有非托管句柄，交给 GC 回收即可。
        _iconPrefetchAction?.Cancel();
        _iconPrefetchAction = new CancellationTokenSource();
        var token = _iconPrefetchAction.Token;
        int generation = ++_iconPrefetchGeneration;

        string selected = RepositoryPickerPanel.SelectedRepo;
        var repos = LauncherRuntime.Catalog.Projects()
            .Where(project => !string.IsNullOrWhiteSpace(project.Repo))
            .Select(project => (project.Repo, project.Logo))
            .DistinctBy(pair => pair.Repo, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(pair => string.Equals(pair.Repo, selected, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (repos.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(IconPrefetchConcurrency, IconPrefetchConcurrency);
            var tasks = repos.Select(async pair =>
            {
                if (token.IsCancellationRequested)
                    return;
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var path = await LauncherRepositoryPickerPanel.EnsureIconAsync(pair.Repo, pair.Logo, token).ConfigureAwait(false);
                    if (path.Length > 0 && !token.IsCancellationRequested &&
                        string.Equals(pair.Repo, selected, StringComparison.OrdinalIgnoreCase))
                        _appearanceDispatcher?.TryEnqueue(() =>
                        {
                            if (!_closed && generation == _iconPrefetchGeneration)
                                RepositoryPicker.UpdateSelectionIcon(pair.Repo, path);
                        });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or InvalidOperationException or HttpRequestException
                                                  or OperationCanceledException or TaskCanceledException
                                                  or System.Text.Json.JsonException or UriFormatException)
                {
                    // A missing icon falls back to initials; never fail the warm-up.
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (token.IsCancellationRequested || _closed || generation != _iconPrefetchGeneration)
                return;

            _appearanceDispatcher?.TryEnqueue(() =>
            {
                if (_closed || generation != _iconPrefetchGeneration)
                    return;
                PreferencesPane.RefreshRepositoryIcons();
            });
        }, CancellationToken.None);
    }

    private void DisposeIconPrefetch()
    {
        _iconPrefetchAction?.Cancel();
        _iconPrefetchAction?.Dispose();
        _iconPrefetchAction = null;
        _iconPrefetchGeneration++;
    }
}
