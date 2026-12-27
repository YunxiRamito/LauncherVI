using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool _themeManagement;
    private readonly Dictionary<string, LauncherThemePack> _installedThemes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LauncherThemePackIncompatibility> _unsupportedThemes = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<string>? ThemeRemoveRequested;
    internal event Action? BrowseThemesRequested;
    internal event Action? ImportThemeRequested;

    private string ThemeAnimationLabel => T("workshopThemeAnimation", "动画");
    private string ThemeSoundLabel => T("workshopThemeSound", "音效");
    private string ThemeDualModeLabel => T("workshopThemeDualMode", "深浅色");

    private string ThemeLabels(WorkshopItem item) => item.Kind != "theme" ? "" :
        ThemeLabels(item.Tags.Contains("animation"), item.Tags.Contains("sound"), item.Tags.Contains("dualMode"));

    private string ThemeLabels(bool animation, bool sound, bool dualMode)
    {
        if (!animation && !sound && !dualMode) return "";
        var labels = new List<string>(3);
        if (animation) labels.Add(ThemeAnimationLabel);
        if (sound) labels.Add(ThemeSoundLabel);
        if (dualMode) labels.Add(ThemeDualModeLabel);
        return string.Join(_language == "en" ? ", " : "、", labels);
    }

    private void ThemeTag_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "toggle");
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        RenderList();
    }

    private void ResetThemeTags() =>
        ThemeAnimationCheckBox.IsChecked = ThemeSoundCheckBox.IsChecked = ThemeDualModeCheckBox.IsChecked = false;

    // Installed themes come from the same validated snapshot as the personalization
    // picker. A disconnected machine can manage local imports without a catalog read.
    internal void SetInstalledThemePacks(IReadOnlyList<LauncherThemePack> packs,
        IReadOnlyList<LauncherThemePackIncompatibility> incompatible, bool storeUnavailable)
    {
        _installedThemes.Clear();
        _unsupportedThemes.Clear();
        _installedThemeIds.Clear();
        _themeReadFailed = storeUnavailable;
        foreach (var pack in packs) _installedThemes[pack.Id] = pack;
        foreach (var pack in incompatible) _unsupportedThemes[pack.Id] = pack;
        _installedThemeIds.UnionWith(_installedThemes.Keys);
        _installedThemeIds.UnionWith(_unsupportedThemes.Keys);
        // An imported pack need not have a workshop history record. Invalidate the
        // card cache even when the other inventory files are byte-for-byte unchanged.
        _cardsComplete = false;
        _inventoryDirty = true;
        if (_themeManagement) RenderInstalledThemes();
        else if (_loadedOnce && IsWorkshopPageActive && !_loading && _kindFilter is not ("preset" or "save"))
            RenderList();
    }

    internal void SetThemeManagement(bool enabled)
    {
        if (_themeManagement == enabled) return;
        _themeManagement = enabled;
        StopSearchDelay();
        ++_cardGeneration;
        ClearRenderedItems();
        InstalledThemesHost.Children.Clear();
        DiscoveryStatus.Visibility = WorkshopScrollViewer.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ThemeManagementScroll.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        ThemeManagementStatus.Visibility = Visibility.Collapsed;
        if (enabled)
        {
            ThemeManagementScroll.ChangeView(null, 0, null, true);
            RenderInstalledThemes();
        }
    }

    internal void SetThemeManagementStatus(string message, bool error = false)
    {
        if (!_themeManagement) return;
        ThemeManagementStatus.Text = message;
        ThemeManagementStatus.Foreground = error ? _accentBrush : _mutedBrush;
        ThemeManagementStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BrowseThemes_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "select");
        BrowseThemesRequested?.Invoke();
    }

    private void ImportTheme_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "select");
        ImportThemeRequested?.Invoke();
    }

    // An old media-only listing can be the only reachable directory during
    // an outage. A different version string alone must never offer a downgrade.
    private int CompareToInstalledTheme(WorkshopItem item) =>
        item.ThemeEntry is { } entry && _installedThemes.TryGetValue(item.Id, out var pack)
            ? entry.ThemeSchema.CompareTo(pack.SchemaVersion) : 0;

    internal void ForgetThemeInstall(string id) => _themeRecords?.Forget(id);

    internal bool ThemeBusy(string id) =>
        _states.TryGetValue(ItemKey("theme", id), out var state) && state.Busy;

    private void RenderInstalledThemes()
    {
        if (!_themeManagement || _lifetime.IsCancellationRequested) return;
        ClearDynamicButtons();
        InstalledThemesHost.Children.Clear();
        int count = _installedThemes.Count + _unsupportedThemes.Count;
        InstalledThemesSummary.Text = count == 0
            ? T("workshopNoInstalledThemes", "还没有安装主题。可从工坊下载，也可导入本地主题包。")
            : string.Format(CultureInfo.CurrentCulture, T("workshopInstalledThemes", "已安装 {0} 个主题"), count);
        var themes = _installedThemes.Values.Select(p => (p.Id, p.DisplayName, p.MinLauncherVersion))
            .Concat(_unsupportedThemes.Values.Select(p => (p.Id, p.DisplayName, p.MinLauncherVersion)));
        foreach (var pack in themes.OrderByDescending(p => p.Id == _activeThemeId).ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var installed = _installedThemes.GetValueOrDefault(pack.Id);
            var unavailable = _unsupportedThemes.GetValueOrDefault(pack.Id);
            bool Current() => _themeManagement && !ThemeBusy(pack.Id) &&
                ReferenceEquals(_installedThemes.GetValueOrDefault(pack.Id), installed) &&
                ReferenceEquals(_unsupportedThemes.GetValueOrDefault(pack.Id), unavailable);
            bool active = installed is not null && string.Equals(pack.Id, _activeThemeId, StringComparison.OrdinalIgnoreCase);
            bool blocked = installed is null || (installed.Skin is null && !LauncherThemeSupport.IsSupported);
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(new TextBlock
            {
                Text = pack.DisplayName, FontSize = 15, Foreground = _textBrush,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            });
            string tags = installed is null ? string.Empty :
                ThemeLabels(installed.HasAnimations, installed.HasSounds, installed.Skin?.Appearance.SupportsDualMode == true);
            if (tags.Length != 0 || blocked)
                body.Children.Add(new TextBlock
                {
                    Text = unavailable is not null
                        ? string.Format(T("skinIncompatibleInstalled", "已停用“{0}”，需要 Launcher VI {1} 或更高版本。"),
                            pack.DisplayName, pack.MinLauncherVersion)
                        : blocked ? ThemeUnavailableMessage : tags,
                    Foreground = _mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                });

            var actions = new LauncherRankBadgeWrapPanel();
            bool busy = ThemeBusy(pack.Id);
            string applyText = active ? T("workshopActiveTheme", "当前主题") : T("workshopApplyTheme", "立即应用");
            var apply = CreateActionButton(applyText, !active, !active && !blocked && !busy, $"WorkshopManageApply_{pack.Id}");
            AutomationProperties.SetName(apply, $"{applyText} {pack.DisplayName}");
            apply.Click += (_, _) =>
            {
                if (blocked || !Current()) return;
                SoundRequested?.Invoke(this, "selected");
                ThemeSetActiveRequested?.Invoke(pack.Id);
            };
            string removeText = T("workshopUninstall", "卸载");
            var remove = CreateActionButton(removeText, false, !busy, $"WorkshopManageRemove_{pack.Id}");
            AutomationProperties.SetName(remove, $"{removeText} {pack.DisplayName}");
            remove.Click += async (_, _) =>
            {
                if (!Current() || !await ConfirmThemeRemovalAsync(pack.Id, pack.DisplayName) || !Current()) return;
                SoundRequested?.Invoke(this, "selected");
                ThemeRemoveRequested?.Invoke(pack.Id);
            };
            actions.Children.Add(apply);
            actions.Children.Add(remove);
            body.Children.Add(actions);
            var card = new Border
            {
                Child = body, Padding = new Thickness(12), BorderThickness = new Thickness(1),
                BorderBrush = active ? _accentBrush : _lineBrush, Background = _cardBrush,
                CornerRadius = new CornerRadius(8),
            };
            LauncherCornerStyle.Sweep(card, _rounded);
            if (_animateDetails) LauncherButtonMotion.AttachFade(card);
            InstalledThemesHost.Children.Add(card);
        }
    }

    private async Task<bool> ConfirmThemeRemovalAsync(string id, string title)
    {
        bool managing = _themeManagement;
        bool Current() => !_lifetime.IsCancellationRequested && !ThemeBusy(id) && IsLoaded &&
            Visibility == Visibility.Visible && CanShowSummary?.Invoke() != false &&
            (managing ? _themeManagement : IsWorkshopPageActive) && _installedThemeIds.Contains(id);
        if (!Current()) return false;
        var body = new StackPanel();
        body.Children.Add(LauncherDialog.Text(string.Format(CultureInfo.CurrentCulture,
            T("workshopRemoveThemeConfirm", "从本机卸载主题“{0}”？"), title), DialogTheme));
        var dialog = WorkshopForm("WorkshopRemoveTheme", T("workshopUninstall", "卸载"), body, T("workshopUninstall", "卸载"));
        return await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current) == ContentDialogResult.Primary && Current();
    }
}
