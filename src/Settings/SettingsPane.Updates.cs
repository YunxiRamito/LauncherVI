using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    /// <summary>
    /// 更新状态只有一个入口：外壳（<c>MainWindow.PublishUpdateState</c>）把快照交给设置页，
    /// 设置页原样转交「更新」面板。面板自己决定文案、进度、日志预览与按钮可用性，
    /// 这里不再另存一份状态，避免两处各说一套。
    /// </summary>
    private DateTimeOffset? _lastLauncherCheckAt;

    internal string ShowUpdatePreferenceFailure(Func<string, string> text) => UpdateControl.ShowPreferenceFailure(text);

    internal void ShowLauncherCheckHint(string hint) => UpdateControl.ShowCheckHint(hint);

    internal void SetUpdateSnapshot(UpdateUiSnapshot snapshot, Func<string, string> text)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(text);

        if (snapshot.Activity is UpdateUiActivity.UpToDate or UpdateUiActivity.Available or UpdateUiActivity.ReadyToInstall or UpdateUiActivity.Failed)
            _lastLauncherCheckAt = DateTimeOffset.Now;
        UpdateControl.SetState(snapshot);
        if (_contentFilters.Count > 0)
            RefreshUpdateFilters();
    }

    private Control[] UpdateFocusStops()
    {
        if (_selectedIndex != Array.IndexOf(_categories, UpdatesButton)) return [];

        static IEnumerable<Control> Actions(StackPanel section)
        {
            if (section.Visibility != Visibility.Visible) yield break;
            foreach (var child in section.Children)
            {
                if (child is Button action) yield return action;
                if (child is Border { Child: Grid row })
                    foreach (var button in row.Children.OfType<Button>()) yield return button;
            }
        }

        var stops = new List<Control>(UpdateControl.FocusStops());
        stops.AddRange(_contentFilters);
        stops.Add(PortCheckNowButton);
        if (RepositorySection.Visibility == Visibility.Visible)
        {
            stops.Add(PortUpdateAllButton);
            stops.AddRange(Actions(PortUpdatesPanel));
        }
        stops.AddRange(Actions(PluginSection));
        stops.AddRange(Actions(ModSection));
        stops.Add(PortOptionsButton);
        if (PortUpdateOptionsCard.Visibility == Visibility.Visible)
            stops.AddRange([PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox, PortConcurrencyComboBox]);
        return stops.Where(c => c.IsEnabled && c.Visibility == Visibility.Visible).ToArray();
    }

    private Control? FindUpdateHorizontalStop(Control focused, int direction)
    {
        if (UpdateControl.FindHorizontalStop(focused, direction) is { } launcherStop)
            return launcherStop;
        if (focused is not Button button || !_contentFilters.Contains(button)) return null;
        int next = _contentFilters.IndexOf(button) + direction;
        return next >= 0 && next < _contentFilters.Count &&
            Grid.GetRow(button) == Grid.GetRow(_contentFilters[next]) ? _contentFilters[next] : null;
    }
}
