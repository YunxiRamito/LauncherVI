using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static LauncherVI.AiChatDrawerPane;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPickerPanel
{
    internal static async Task CheckVersionBadgesAsync(Window window)
    {
        var host = new Grid { Width = 510, Height = 460 };
        window.Content = host;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1200, 900));
        window.AppWindow.Show(false);
        await Until(() => host.IsLoaded && host.ActualWidth > 0, "repository badge host ready");
        foreach (var (language, width, dark) in new[] { ("zh-CN", 510, true), ("en", 354, false),
                     ("ja", 354, true), ("zh-Hant", 510, false) })
        {
            host.Width = width;
            var picker = new LauncherRepositoryPickerPanel { ReduceMotion = true,
                RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light };
            host.Children.Add(picker);
            await picker.CheckRowsAsync(language, dark);
            picker.Shutdown();
            host.Children.Remove(picker);
        }
    }

    private async Task CheckRowsAsync(string language, bool dark)
    {
        var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
        var palette = LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), dark, false);
        static Brush Paint(Windows.UI.Color color) => new SolidColorBrush(color);
        ApplyPalette(Paint(palette.Surface), Paint(palette.Line), Paint(palette.Text), Paint(palette.Muted),
            Paint(palette.AccentStrong), Paint(palette.AccentSoft), isDark: dark,
            installedStatus: Paint(palette.InstalledStatus), deployableStatus: Paint(palette.DeployableStatus));
        ApplyLocalization(text);
        var build = new RepositoryBuild { Id = "NVIDIA", Asset = new RepositoryBuildAsset
            { AssetId = "fixture", FileName = "fixture.exe", SizeBytes = 1 } };
        RepositoryVersion Version(string name, bool retired = false) => new()
        {
            Name = name, Retired = retired, Builds = [build], Notes = ["Fixture"], BuiltAt = "2026-12-31T10:00:00Z"
        };
        var local = Version("2.4.0", true);
        var remote = Version("3.0.2");
        _versionRepo = "test/fixture";
        _repositories.Add(new RepositoryRecord { Repo = _versionRepo, Versions = [Version("3.1.0"), remote, local] });
        _level = Level.Versions;
        _installedSnapshot = (_, version) => version != remote.Name;
        ApplyLevelChrome();
        Visibility = Sheet.Visibility = Visibility.Visible;
        ApplySheetState(true);
        SetDockAnchor(420, 12, 12);
        Rebuild(switchingLevel: true);
        UpdateLayout();

        bool Fits(LauncherRepositoryPickerItem item)
        {
            if (List.ContainerFromItem(item) is not ListViewItem row ||
                FindDescendantByName<Border>(row, "VersionBadge") is not { Child: StackPanel badge } border ||
                FindDescendantByName<TextBlock>(row, "VersionTitle") is not { ActualWidth: > 0, IsTextTrimmed: false } title ||
                badge.Children[1] is not TextBlock label || label.Text != item.StatusLabel || label.IsTextTrimmed ||
                label.Foreground is not SolidColorBrush ink || border.Background is not SolidColorBrush fill ||
                fill.Color.A != 255 || LauncherPalette.Contrast(ink.Color, fill.Color) < 4.5 ||
                ToolTipService.GetToolTip(border) as string != item.Status) return false;
            double left = border.TransformToVisual(row).TransformPoint(default).X;
            return left >= title.TransformToVisual(row).TransformPoint(default).X + title.ActualWidth - 1 &&
                left + border.ActualWidth <= row.ActualWidth + 1 && border.ActualHeight >= 18;
        }
        string[] labels = [text.Get("repositoryBadgeInstalled"), text.Get("repositoryBadgeDownload"), text.Get("repositoryRowRetiredTag")];
        await Until(() => _items.Select(i => i.StatusLabel).SequenceEqual(labels) && _items.All(Fits) &&
            _items.Select(i => i.StatusGlyph).Distinct().Count() == 3 && _items[2].CanUninstall && !_items[2].Deployable &&
            _items[2].AutomationName.Contains(string.Format(text.Get("repositoryRowRetired"), local.Name)) && _items[1].Deployable,
            $"{language}: installed, download and local-only badges fit with uninstall and accessible warning");
        var row = (ListViewItem)List.ContainerFromItem(_items[2]);
        ToggleNotes(_items[2], row);
        await Until(() => _items[2].NotesExpanded && FindDescendantByName<Border>(row, "NotesHost")?.Visibility == Visibility.Visible,
            $"{language}: local-only changelog opens");
        ToggleNotes(_items[2], row);
        var missing = CreateVersionItem(local, false);
        var blocked = CreateVersionItem(new RepositoryVersion { Name = "future", Requirement = new("99.0", "", false), Builds = [build] }, false);
        await Until(() => !missing.CanUninstall && missing.StatusLabel == text.Get("repositoryBadgeUnavailable") &&
            blocked.RequiresLauncherUpdate && !blocked.Deployable && blocked.StatusLabel == text.Get("repositoryBadgeUpdate"),
            $"{language}: absent and incompatible builds are not advertised as downloadable");
        _cachedListing = true;
        Rebuild(switchingLevel: true);
        await Until(() => _items[1].StatusLabel == text.Get("repositoryBadgeOffline") && !_items[1].Deployable &&
            _items[2].StatusLabel == labels[0] && _items[2].Status == labels[0], $"{language}: cache is not proof of delisting");
        _cachedListing = false;
        _installedOnly = true;
        await Until(() => CreateVersionItem(local, true).StatusLabel == labels[0], $"{language}: local snapshot fallback");
        _installedOnly = false;
        Rebuild(switchingLevel: true);
        await Until(() => _items.Select(i => i.StatusLabel).SequenceEqual(labels) && _items.All(Fits), $"{language}: live labels restored");
    }
}
