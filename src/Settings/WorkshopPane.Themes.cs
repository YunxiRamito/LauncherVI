using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool _themeManagement;
    private bool _themeBatchMode;
    private bool _removingThemes;
    private readonly Dictionary<string, Grid> _themeArtworkHosts = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<WorkshopItem> _themeArtwork = [];
    private CancellationTokenSource? _artworkRequest;
    internal Func<string[], Task>? RemoveThemesAsync { get; set; }

    private void InstalledThemesHost_SizeChanged(object sender, SizeChangedEventArgs args) =>
        ArrangeCardGrid(InstalledThemesHost, args.NewSize.Width, false);

    private void ThemeBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_themeReadFailed || _removingThemes) return;
        SoundRequested?.Invoke(this, "toggle");
        _themeBatchMode = !_themeBatchMode;
        RenderInstalledThemes();
    }

    private void AttachThemeArtwork(IReadOnlyList<WorkshopItem> catalog)
    {
        foreach (var item in catalog)
        {
            if (item.Kind != "theme" || item.ThemeEntry is null ||
                !_themeArtworkHosts.TryGetValue(item.Id, out var host) || host.Children.Count != 0) continue;
            var image = item.PreviewImage ?? item.PreviewImages.FirstOrDefault();
            if (image is not null)
                AttachPreview(host, item with { PreviewImage = image }, ThemeManagementScroll);
        }
    }

    private void EnsureThemeArtwork()
    {
        if (!_themeManagement || _loading || WorkshopOffline || _lifetime.IsCancellationRequested ||
            _artworkRequest != null || _themeArtworkHosts.Count == 0 ||
            _items.Any(i => i.Kind == "theme") || _themeArtwork.Count > 0) return;
        _ = LoadThemeArtworkAsync();
    }

    private async Task LoadThemeArtworkAsync()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, LauncherOnlineStatus.NetworkToken);
        _artworkRequest = request;
        try
        {
            var snapshot = await LauncherWorkshopClient.FetchCatalogAsync(request.Token, allowPreview: true, themesOnly: true);
            if (request.IsCancellationRequested || !_themeManagement) return;
            // Artwork never changes installation eligibility or the live discovery inventory.
            _themeArtwork = snapshot.Items;
            AttachThemeArtwork(_themeArtwork);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { LauncherLog.Write("workshop", $"Theme artwork unavailable: {error.GetType().Name}"); }
        finally { if (_artworkRequest == request) _artworkRequest = null; }
    }

    private async Task ConfirmBatchRemovalAsync(string[] ids, PackageSelection<string> batch)
    {
        var targets = ids.Select(id => (Id: id, Pack: _installedThemes.GetValueOrDefault(id),
            Blocked: _unsupportedThemes.GetValueOrDefault(id))).ToArray();
        bool Unchanged() => targets.All(item => (item.Pack != null || item.Blocked != null) &&
            ReferenceEquals(item.Pack, _installedThemes.GetValueOrDefault(item.Id)) &&
            ReferenceEquals(item.Blocked, _unsupportedThemes.GetValueOrDefault(item.Id)));
        bool Current() => Unchanged() && _themeManagement && !_removingThemes && !_lifetime.IsCancellationRequested &&
            IsLoaded && Visibility == Visibility.Visible && CanShowSummary?.Invoke() != false &&
            ThemeBatchHost.Child == batch.Tools && batch.Selected.SequenceEqual(ids) &&
            ids.All(id => !ThemeBusy(id) && _installedThemeIds.Contains(id) && id != _activeThemeId);
        if (!Current() || RemoveThemesAsync is not { } remove) return;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text(string.Format(T("themeBatchConfirm", "卸载选中的 {0} 个主题？"), ids.Length), DialogTheme));
        var names = ids.Select(id => _installedThemes.GetValueOrDefault(id)?.DisplayName ?? _unsupportedThemes[id].DisplayName);
        body.Children.Add(new ScrollViewer { MaxHeight = 240, Content = LauncherDialog.Text(string.Join("\n", names), DialogTheme) });
        string title = T("themeBatchRemove", "卸载所选");
        var dialog = WorkshopForm("ThemeBatchConfirm", title, body, title);
        if (await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current) != ContentDialogResult.Primary || !Current()) return;
        _removingThemes = true;
        _themeBatchMode = false;
        RenderInstalledThemes();
        try { if (!_lifetime.IsCancellationRequested && Unchanged()) await remove(ids); }
        finally
        {
            _removingThemes = false;
            RenderInstalledThemes();
        }
    }

    private readonly Dictionary<string, LauncherThemePack> _installedThemes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LauncherThemePackIncompatibility> _unsupportedThemes = new(StringComparer.OrdinalIgnoreCase);

    private string ThemeReadError => T("themePackInvalidInstalled", "已安装主题包无法读取，请重新安装或移除损坏的主题包。");
    private string UnsupportedThemeFormat => T("themePackInstallUnsupported", "当前版本不支持此主题格式。");
    private string IncompatibleThemeMessage(LauncherThemePackIncompatibility pack) => pack.UnsupportedFormat
        ? UnsupportedThemeFormat
        : string.Format(CultureInfo.CurrentCulture, T("skinIncompatibleInstalled", "已停用“{0}”，需要 Launcher VI {1} 或更高版本。"),
            pack.DisplayName, pack.MinLauncherVersion);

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
        if (!storeUnavailable)
        {
            foreach (var pack in packs) _installedThemes[pack.Id] = pack;
            foreach (var pack in incompatible) _unsupportedThemes[pack.Id] = pack;
            _installedThemeIds.UnionWith(_installedThemes.Keys);
            _installedThemeIds.UnionWith(_unsupportedThemes.Keys);
        }
        else
        {
            _themeBatchMode = false;
            ThemeManagementStatus.Visibility = Visibility.Collapsed;
        }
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
        _themeBatchMode = false;
        _artworkRequest?.Cancel();
        _artworkRequest = null;
        _themeArtworkHosts.Clear();
        ThemeBatchHost.Child = null;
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
        if (!_themeManagement || _themeReadFailed || _removingThemes || _lifetime.IsCancellationRequested) return;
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

    // The direct install and Mod dependency paths share the same live catalog and
    // local inventory. A dependency never authorizes replacing an existing theme.
    private async Task<string?> InstallThemePackageAsync(WorkshopItem item, IProgress<LauncherThemeDownloadProgress> progress,
        CancellationToken cancellation, bool allowUpgrade)
    {
        if (_themeStore is not { } store || _themeClient is not { } client || item.ThemeEntry is not { } entry)
            return T("workshopThemeUnavailable", "主题包商店暂不可用。");
        var lifetime = _lifetime;
        var expected = allowUpgrade ? _installedThemes.GetValueOrDefault(item.Id) : null;
        bool Current() => lifetime == _lifetime && !lifetime.IsCancellationRequested && ReferenceEquals(store, _themeStore) &&
            !_removingThemes && InstallationBlock(item) is null && _installedThemeIds.Contains(item.Id) == (expected != null) &&
            _installedThemes.GetValueOrDefault(item.Id)?.ManifestDigest == expected?.ManifestDigest;

        try
        {
            var installed = await ThemePackageInstall.RunAsync(client, store, entry,
                Path.Combine(LauncherPaths.CacheDir, "theme-packs"), progress, cancellation, Current, expected?.ManifestDigest);
            if (lifetime.IsCancellationRequested || lifetime != _lifetime) throw new OperationCanceledException(lifetime);
            _installedThemeIds.Add(installed.Id);
            return null;
        }
        catch (LauncherThemePackChangedException)
        {
            return InstallationBlock(item) ?? T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
        }
        catch (LauncherThemePackVersionException error)
        {
            return error.Requirement.UnsupportedFormat ? UnsupportedThemeFormat
                : LauncherVersionRequirement.Label(error.MinLauncherVersion, _language);
        }
        catch (LauncherThemePackAlreadyInstalledException)
        {
            return T("themePackInstallConflict", "此主题已安装。请先卸载当前版本再安装。");
        }
    }

    private void RenderInstalledThemes()
    {
        if (!_themeManagement || _lifetime.IsCancellationRequested) return;
        ClearDynamicButtons();
        _picks.Clear();
        _themeArtworkHosts.Clear();
        var batch = _themeBatchMode ? new PackageSelection<string>("ThemeBatch", T, _picks,
            () => SoundRequested?.Invoke(this, "toggle")) : null;
        ThemeBatchButton.Content = _themeBatchMode ? T("cancel", "取消") : T("themeBatchMode", "批量管理");
        ThemeBatchButton.IsEnabled = !_removingThemes && (_themeBatchMode ||
            _installedThemeIds.Any(id => id != _activeThemeId && !ThemeBusy(id)));
        ImportThemeButton.IsEnabled = !_themeReadFailed && !_removingThemes;
        ThemeBatchHost.Child = batch?.Tools;
        ThemeBatchHost.Visibility = batch is null ? Visibility.Collapsed : Visibility.Visible;
        if (batch is not null)
        {
            var uninstall = CreateActionButton(T("themeBatchRemove", "卸载所选"), false, false, "ThemeBatchRemove");
            batch.Action(uninstall, ids => ConfirmBatchRemovalAsync(ids, batch));
        }
        InstalledThemesHost.Children.Clear();
        int count = _installedThemes.Count + _unsupportedThemes.Count;
        InstalledThemesSummary.Text = _themeReadFailed ? ThemeReadError : count == 0
            ? T("workshopNoInstalledThemes", "还没有安装主题。可从工坊下载，也可导入本地主题包。")
            : string.Format(CultureInfo.CurrentCulture, T("workshopInstalledThemes", "已安装 {0} 个主题"), count);
        var themes = _installedThemes.Values.Select(p => (p.Id, p.DisplayName))
            .Concat(_unsupportedThemes.Values.Select(p => (p.Id, p.DisplayName)));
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
            var artwork = new Grid();
            _themeArtworkHosts[pack.Id] = artwork;
            body.Children.Add(artwork);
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
                    Text = unavailable is not null ? IncompatibleThemeMessage(unavailable)
                        : blocked ? ThemeUnavailableMessage : tags,
                    Foreground = _mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                });

            var actions = new LauncherRankBadgeWrapPanel();
            bool busy = _removingThemes || ThemeBusy(pack.Id);
            if (batch != null && !active && !busy)
                actions.Children.Add(batch.Add(pack.Id, pack.DisplayName, "ThemeBatchPick_" + pack.Id));
            string applyText = active ? T("workshopActiveTheme", "当前主题") : T("workshopApplyTheme", "立即应用");
            var apply = CreateActionButton(applyText, !active, !active && !blocked && !busy && batch is null, $"WorkshopManageApply_{pack.Id}");
            AutomationProperties.SetName(apply, $"{applyText} {pack.DisplayName}");
            apply.Click += (_, _) =>
            {
                if (blocked || !Current()) return;
                SoundRequested?.Invoke(this, "selected");
                ThemeSetActiveRequested?.Invoke(pack.Id);
            };
            actions.Children.Add(apply);
            if (batch is null)
            {
                string removeText = T("workshopUninstall", "卸载");
                var remove = CreateActionButton(removeText, false, !busy, $"WorkshopManageRemove_{pack.Id}");
                AutomationProperties.SetName(remove, $"{removeText} {pack.DisplayName}");
                remove.Click += async (_, _) =>
                {
                    if (!Current() || !await ConfirmThemeRemovalAsync(pack.Id, pack.DisplayName) || !Current()) return;
                    SoundRequested?.Invoke(this, "selected");
                    if (Current() && !_lifetime.IsCancellationRequested) ThemeRemoveRequested?.Invoke(pack.Id);
                };
                actions.Children.Add(remove);
            }
            var layout = new Grid { RowSpacing = 8 };
            layout.RowDefinitions.Add(new RowDefinition());
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.Children.Add(body);
            Grid.SetRow(actions, 1);
            layout.Children.Add(actions);
            var card = new Border
            {
                Child = layout, Padding = new Thickness(12), BorderThickness = new Thickness(1),
                BorderBrush = active ? _accentBrush : _lineBrush, Background = _cardBrush,
                CornerRadius = new CornerRadius(8),
            };
            LauncherCornerStyle.Sweep(card, _rounded);
            if (_animateDetails) LauncherButtonMotion.AttachFade(card);
            InstalledThemesHost.Children.Add(card);
        }
        ArrangeCardGrid(InstalledThemesHost, InstalledThemesHost.ActualWidth, true);
        AttachThemeArtwork(_items);
        AttachThemeArtwork(_themeArtwork);
        EnsureThemeArtwork();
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
