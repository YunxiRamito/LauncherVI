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
    internal void SetUpdateSnapshot(UpdateUiSnapshot snapshot, Func<string, string> text)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(text);

        UpdateControl.SetState(snapshot);
    }

    /// <summary>「更新」分类页里的焦点站（启动器更新 + 仓库更新）；面板没选中时为空（键盘不会飘到隐藏页）。</summary>
    private Control[] UpdateFocusStops()
    {
        if (_selectedIndex != Array.IndexOf(_categories, UpdatesButton))
            return [];

        Control[] repoStops = [PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox, PortCheckNowButton, PortUpdateAllButton];
        return UpdateControl.FocusStops()
            .Concat(repoStops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible))
            .ToArray();
    }

    /// <summary>更新页里同一行的水平相邻按钮（启动器检查/安装 或 仓库立即检查/全部更新）。</summary>
    private Control? FindUpdateHorizontalStop(Control focused, int direction)
    {
        if (UpdateControl.FindHorizontalStop(focused, direction) is { } launcherStop)
            return launcherStop;

        Control[] portRow = [PortCheckNowButton, PortUpdateAllButton];
        int index = Array.IndexOf(portRow, focused) + direction;
        if (index < 0 || index >= portRow.Length)
            return null;
        Control next = portRow[index];
        return next.IsEnabled && next.Visibility == Visibility.Visible ? next : null;
    }
}
