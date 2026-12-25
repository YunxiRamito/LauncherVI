using System.Diagnostics;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class LaunchParamsPane
{
    private PortProfilePage? _renderedPage;
    private string? _renderedLocale, _renderedVersion, _renderedInstallDir, _pendingOptionReveal;
    private bool _renderedRounded;
    private IEnumerator<OptionBinding>? _pendingProfileRows;

    // Keep only the currently displayed page. Re-read both INIs in RefreshPortProfileMode
    // and sync the existing controls without turning a disk refresh into edits.
    private void SyncRenderedRows(PortLaunchProfile profile)
    {
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        _profileLoading = true;
        try
        {
            if (_filterSearch is not null && _filterSearch.Text != _advancedSearchQuery)
                _filterSearch.Text = _advancedSearchQuery;
            foreach (var binding in _activeOptionBindings)
            {
                var option = binding.Option;
                string value = LauncherPortProfiles.ResolveEffectiveValue(profile, option, stored, _settingsIni, _controlsIni);
                if (VodkaConsolePreset.Supports(_activeRepo, profile, option))
                    value = VodkaConsolePreset.DisplayValue(value, _settingsIni);
                binding.SyncControl(value);
                UpdateBindingModifiedVisual(profile, binding);
            }
        }
        finally { _profileLoading = false; }
        RefreshDependsOnStates();
        ApplyAdvancedFilter();
    }

    private void CancelPendingProfileRows()
    {
        _pendingOptionReveal = null;
        if (_pendingProfileRows is null) return;
        _pendingProfileRows.Dispose();
        _pendingProfileRows = null;
        _renderedPage = null;
    }

    // A page can contain 80+ complex rows. Give input and layout priority between
    // batches. An old callback owns only its iterator, never the next page's rows.
    private void AppendProfileRows(IEnumerator<OptionBinding> rows, bool initial)
    {
        if (!ReferenceEquals(rows, _pendingProfileRows)) return;
        if (Visibility != Visibility.Visible || _activeRepo != LauncherRuntime.Settings.Ui.SelectedRepo
            || _renderedVersion != LauncherRuntime.Settings.Ui.SelectedVersion)
        {
            CancelPendingProfileRows();
            return;
        }

        int first = _activeOptionBindings.Count;
        bool loading = _profileLoading;
        _profileLoading = true;
        try
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 8; i++)
            {
                if (!rows.MoveNext())
                {
                    rows.Dispose();
                    _pendingProfileRows = null;
                    SubPageContentHost.Children.Add(_searchableEmptyCard!);
                    break;
                }
                // The first batch is swept with the surrounding page by RenderActiveSubPage.
                if (!initial) LauncherCornerStyle.Sweep(rows.Current.RowRoot, _rounded);
                if (i >= (initial ? 4 : 0) && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 6) break;
            }
        }
        finally { _profileLoading = loading; }

        if (!initial) RefreshDependsOnStates(first);
        // Avoid rescanning earlier rows for every batch on the common unfiltered path.
        if (initial || _pendingProfileRows is null || _advancedModifiedOnly || _advancedSearchQuery.Length != 0)
            ApplyAdvancedFilter();
        if (_pendingOptionReveal is { } key) RevealRenderedOption(key, false, _activeProfilePageId);
        if (_pendingProfileRows is not null &&
            !DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => AppendProfileRows(rows, initial: false)))
            CancelPendingProfileRows();
    }
}
