using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane : UserControl
{
    private readonly List<RepositoryRow> _rows = [];
    private readonly List<Control> _focusStops = [];
    internal Func<bool>? PortInUse { get; set; }
    // 本站仓库目录（api.ramirinko.top）：与云档案分开加载，失败时只在列表位置提示。
    private IReadOnlyList<RepositoryRecord> _apiRepositories = [];
    private string _apiError = string.Empty;
    private bool _apiLoading;
    private bool _apiRequested;
    private string _language = "zh-CN";
    private RepositoryDownloader? _downloader;
    private Brush _installedBrush = null!;
    private Brush _availableBrush = null!;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromMilliseconds(2600) };
    private Func<string, string> _text = FallbackText;
    private Storyboard? _sectionStoryboard;
    private Storyboard? _noticeStoryboard;
    private bool _showSaves;
    private bool _hasSelectedSection;
    private bool _reduceMotion;
    private LauncherJob? _job;
    private LauncherJob? _cancelledByButton;
    private string? _actionNoticeKey;
    private Brush _cardBrush = null!;
    private Brush _lineBrush = null!;
    private Brush _titleBrush = null!;
    private Brush _textBrush = null!;
    private Brush _mutedBrush = null!;
    private Brush _accentBrush = null!;
    private Brush _accentSoftBrush = null!;
    private Brush _onAccentSoftBrush = null!;
    private Brush _dangerBrush = null!;

    public LauncherRepositoryPane()
    {
        InitializeComponent();
        // Settings hosts this control collapsed and explicitly selects the saves section.
        RepositoriesSection.Visibility = Visibility.Collapsed;
        _cardBrush = (Brush)Resources["RepositoryCardBrush"];
        _lineBrush = (Brush)Resources["RepositoryLineBrush"];
        _titleBrush = (Brush)Resources["RepositoryTitleBrush"];
        _textBrush = (Brush)Resources["RepositoryTextBrush"];
        _mutedBrush = (Brush)Resources["RepositoryMutedBrush"];
        _accentBrush = (Brush)Resources["RepositoryAccentBrush"];
        _accentSoftBrush = (Brush)Resources["RepositoryAccentSoftBrush"];
        _onAccentSoftBrush = (Brush)Resources["RepositoryOnAccentSoftBrush"];
        _focusStops.Add(DemoCancelButton);
        _installedBrush = StateBrush("SystemFillColorSuccessBrush");
        _availableBrush = StateBrush("SystemFillColorCautionBrush");
        _dangerBrush = StateBrush("SystemFillColorCriticalBrush");
        ApplyLocalization(FallbackText);
        _noticeTimer.Tick += NoticeTimer_Tick;
        InitSavesActions();
        ApplyPalette(_cardBrush, _lineBrush, _titleBrush, _textBrush, _mutedBrush,
            _accentBrush, _accentSoftBrush, _onAccentSoftBrush);
    }

    /// <summary>
    /// 仓库页没有弹出菜单（原来那个“本地操作预览”菜单已移除），所以始终为 false。
    /// SettingsPane 用它判断键盘导航是否要让位给打开中的菜单。
    /// </summary>
    internal bool IsMenuOpen => !_showSaves && _rows.Any(row => row.VersionBox.IsDropDownOpen || row.BuildBox.IsDropDownOpen);

    internal Control? FindHorizontalStop(Control focused, int direction)
    {
        if (_showSaves)
        {
            Control[][] groups =
            [
                [SavesRefreshButton, SaveRevealActionButton],
                [SaveProfiles, NewSaveButton, RenameProfileButton, DeleteProfileButton],
                [SaveSetActiveActionButton, SavesExportButton, SaveShareActionButton, SaveDeleteActionButton],
                [SavesBackupButton, SavesRestoreButton, SavesImportButton, SavesImportFolderButton],
            ];
            foreach (var group in groups)
            {
                var visible = group.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
                int index = Array.IndexOf(visible, focused);
                if (index >= 0)
                {
                    int next = index + (direction > 0 ? 1 : -1);
                    return next >= 0 && next < visible.Length ? visible[next] : null;
                }
            }
            return null;
        }
        foreach (var row in _rows)
        {
            if (row.UpdateButton is null)
                continue;
            if (ReferenceEquals(focused, row.UpdateButton) && direction > 0)
                return row.InstallButton;
            if (ReferenceEquals(focused, row.InstallButton) && direction < 0)
                return row.UpdateButton;
        }
        return null;
    }

    private bool _savesRefreshQueued;

    private void QueueSavesRefresh()
    {
        // Reopening the parent drawer need not raise Loaded. Coalesce requests
        // during the transition and skip a scan if the user already switched away.
        if (_savesRefreshQueued || !IsLoaded || Visibility != Visibility.Visible)
            return;
        _savesRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _savesRefreshQueued = false;
            if (IsLoaded && _showSaves && Visibility == Visibility.Visible)
                RefreshSaves();
        }))
            _savesRefreshQueued = false;
    }

    internal void ShowSection(bool showSaves, bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        if (_hasSelectedSection && _showSaves == showSaves)
        {
            if (showSaves)
                QueueSavesRefresh();
            return;
        }

        _sectionStoryboard?.Stop();
        _sectionStoryboard = null;
        var first = !_hasSelectedSection;
        var previousSaves = _showSaves;
        if (!first)
        {
            FrameworkElement selected = previousSaves ? SavesSection : RepositoriesSection;
            FrameworkElement hidden = previousSaves ? RepositoriesSection : SavesSection;
            selected.Visibility = Visibility.Visible;
            selected.Opacity = 1;
            hidden.Visibility = Visibility.Collapsed;
            hidden.Opacity = 1;
            (previousSaves ? SavesHeaderMotion : RepositoryHeaderMotion).Y = 0;
            (previousSaves ? RepositoryHeaderMotion : SavesHeaderMotion).Y = 0;
        }
        else
        {
            FrameworkElement other = showSaves ? RepositoriesSection : SavesSection;
            other.Visibility = Visibility.Collapsed;
            other.Opacity = 1;
        }
        FrameworkElement incoming = showSaves ? SavesSection : RepositoriesSection;
        var incomingMotion = showSaves ? SavesHeaderMotion : RepositoryHeaderMotion;
        FrameworkElement? outgoing = first ? null : previousSaves ? SavesSection : RepositoriesSection;
        var outgoingMotion = previousSaves ? SavesHeaderMotion : RepositoryHeaderMotion;
        _showSaves = showSaves;
        _hasSelectedSection = true;
        if (!showSaves)
            EnsureRepositorySection();
        else
            QueueSavesRefresh();
        PaneScroller.ChangeView(null, 0, null, true);
        incoming.IsHitTestVisible = true;
        if (outgoing is not null)
            outgoing.IsHitTestVisible = false;

        if (reduceMotion)
        {
            if (outgoing is not null)
            {
                outgoing.Visibility = Visibility.Collapsed;
                outgoing.Opacity = 1;
                outgoingMotion.Y = 0;
            }
            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 1;
            incomingMotion.Y = 0;
            return;
        }

        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;
        incomingMotion.Y = 8;
        var storyboard = new Storyboard();
        if (outgoing is not null)
        {
            AddAnimation(storyboard, outgoing, "Opacity", 1, 0, 0, 150, 0);
            AddAnimation(storyboard, outgoingMotion, "Y", 0, -5, 0, 180, 0);
        }
        AddAnimation(storyboard, incoming, "Opacity", 0, 1, first ? 0 : 65, 240, 0);
        AddAnimation(storyboard, incomingMotion, "Y", 8, 0, first ? 0 : 65, 290, 0);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_sectionStoryboard, storyboard))
                return;
            if (outgoing is not null)
            {
                outgoing.Visibility = Visibility.Collapsed;
                outgoing.Opacity = 1;
                outgoingMotion.Y = 0;
            }
            incoming.Opacity = 1;
            incomingMotion.Y = 0;
            storyboard.Stop();
            _sectionStoryboard = null;
        };
        _sectionStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>界面语言（zh-CN / zh-Hant / en / ja），仓库标题与说明按它取四语文案。</summary>
    internal void ApplyLanguage(string language)
    {
        if (!string.IsNullOrWhiteSpace(language))
            _language = language;
    }

    internal void ApplyLocalization(Func<string, string> text)
    {
        _text = text ?? FallbackText;
        RepositoryHeading.Text = Get("repositoryHeading");
        RepositoryDescription.Text = Get("repositoryDescription");
        DemoBannerTitle.Text = Get("repositoryDemoBannerTitle");
        DemoBannerBody.Text = Get("repositoryDemoBannerBody");
        // 空状态文案：标题 + 正文拼一行，复用原有两条 key，不再有“可用仓库”卡片。
        RepositoryEmptyText.Text = $"{Get("repositoryLocalEmptyTitle")}：{Get("repositoryLocalEmptyBody")}";
        CandidatesHeading.Text = Get("repositoryCandidatesHeading");
        CandidatesDescription.Text = Get("repositoryCandidatesDescription");
        DemoProgressTitle.Text = Get("repositoryDemoProgressTitle");
        DemoCancelText.Text = Get("repositoryDemoCancel");
        AutomationProperties.SetName(DemoCancelButton, DemoCancelText.Text);
        SavesHeading.Text = Get("savesHeading");
        SavesDescription.Text = Get("savesDescription");
        SavesUnavailableTitle.Text = Get("savesUnavailableTitle");
        SavesUnavailableBody.Text = Get("savesUnavailableBody");
        SavesEmptyTitle.Text = Get("savesEmptyTitle");
        SavesEmptyBody.Text = Get("savesEmptyBody");
        SavesRefreshText.Text = Get("savesRefreshAction");
        SaveRevealActionText.Text = Loc("savesOpenFolderAction", "打开目录");
        SavesExportText.Text = Get("savesExportAction");
        SaveShareActionText.Text = Get("workshopSaveShareShort");
        AutomationProperties.SetName(SaveShareActionButton, Get("workshopSaveShare"));
        ToolTipService.SetToolTip(SaveShareActionButton, Get("workshopSaveShare"));
        SaveDeleteActionText.Text = Get("savesDeleteAction");
        SavesBackupHeading.Text = Loc("savesBackupGroupHeading", "备份与迁移");
        SavesBackupDescription.Text = Get("savesBackupGroupDescription");
        SavesBackupText.Text = Get("savesBackupAction");
        SavesRestoreText.Text = Get("savesRestoreAction");
        SavesImportText.Text = Get("savesImportAction");
        SavesImportFolderText.Text = Get("savesFolderAction");
        SavesRepairButton.Content = Get("savesFolderRepair");
        SavesBrowseText.Text = Get("savesBrowsePreviewAction");
        SavesDirLabelText.Text = Loc("savesCurrentDirLabel", "当前目录：");
        AutomationProperties.SetName(SavesRefreshButton, SavesRefreshText.Text);
        AutomationProperties.SetName(SaveRevealActionButton, SaveRevealActionText.Text);
        AutomationProperties.SetName(SavesBackupButton, SavesBackupText.Text);
        AutomationProperties.SetName(SavesRestoreButton, SavesRestoreText.Text);
        AutomationProperties.SetName(SavesImportButton, SavesImportText.Text);
        AutomationProperties.SetName(SavesImportFolderButton, SavesImportFolderText.Text);
        AutomationProperties.SetName(SavesBrowseButton, SavesBrowseText.Text);
        string dismissLabel = Loc("savesDismissNoticeAction", "关闭提示");
        AutomationProperties.SetName(SavesNoticeCloseButton, dismissLabel);
        ToolTipService.SetToolTip(SavesNoticeCloseButton, dismissLabel);
        SavesActionNoticeText.Text = string.Empty;
        SavesNoticeBanner.Visibility = Visibility.Collapsed;
        UpdateSavesDirSummary();
        UpdateSaveSelectionActions();
        if (_showSaves && IsLoaded)
            RefreshSaves();

        foreach (var row in _rows)
        {
            ToolTipService.SetToolTip(row.InstallButton, Get("repositoryInstallTooltip"));
            AutomationProperties.SetName(row.InstallButton,
                $"{Get("repositoryInstallTooltip")} · {row.Name}");
            if (row.UpdateButton is not null)
            {
                row.UpdateButton.Content = Get("repositoryUpdatePreviewAction");
                ToolTipService.SetToolTip(row.UpdateButton, Get("repositoryUpdatePreviewTooltip"));
                AutomationProperties.SetName(row.UpdateButton,
                    $"{Get("repositoryUpdatePreviewAction")} · {Get("repositoryUpdatePreviewTooltip")}");
            }
        }
        if (_actionNoticeKey is not null)
            ActionNoticeText.Text = Get(_actionNoticeKey);
    }

    /// <summary>本页的弹窗配色：跟这里已经应用过的画刷与窗口圆角保持一致。</summary>
    private LauncherDialogTheme DialogTheme() => LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush,
        _titleBrush, _textBrush, _mutedBrush, _accentBrush, LauncherDialogTheme.RoundedFromResources());

    internal void ApplyPalette(Brush card, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush onAccentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _titleBrush = title;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        _onAccentSoftBrush = onAccentSoft;
        _dangerBrush = StateBrush("SystemFillColorCriticalBrush");

        Tint("RepositoryCardBrush", card);
        Tint("RepositoryLineBrush", line);
        Tint("RepositoryTitleBrush", title);
        Tint("RepositoryTextBrush", text);
        Tint("RepositoryMutedBrush", muted);
        Tint("RepositoryAccentBrush", accent);
        Tint("RepositoryAccentSoftBrush", accentSoft);
        Tint("RepositoryOnAccentSoftBrush", onAccentSoft);
        bool highContrast = IsHighContrastPalette();
        bool dark = LauncherControlFill.IsDark(card);
        Tint("RepositoryControlBrush", highContrast ? card : new SolidColorBrush(LauncherControlFill.Rest(dark)));
        Tint("RepositoryControlStrokeBrush", highContrast ? line : new SolidColorBrush(LauncherControlFill.Stroke(dark)));
        Tint("RepositoryControlHoverBrush", highContrast ? MixBrush(card, accent, 0.13, accentSoft)
            : new SolidColorBrush(LauncherControlFill.Hover(dark)));
        Tint("RepositoryControlPressedBrush", highContrast ? MixBrush(card, accent, 0.22, accentSoft)
            : new SolidColorBrush(LauncherControlFill.Pressed(dark)));
        Tint("RepositoryAccentHoverBrush", MixBrush(accentSoft, accent, 0.18, accentSoft));
        Tint("RepositoryAccentPressedBrush", MixBrush(accentSoft, accent, 0.30, accentSoft));
        Tint("RepositoryBorderHoverBrush", highContrast ? MixBrush(line, accent, 0.45, accent)
            : new SolidColorBrush(LauncherControlFill.Stroke(dark)));
        Tint("RepositoryDangerBrush", _dangerBrush);
        Tint("RepositoryDangerSoftBrush", MixBrush(card, _dangerBrush, 0.14, accentSoft));
        Tint("RepositoryDangerPressedBrush", MixBrush(card, _dangerBrush, 0.24, accentSoft));

        RepositoryHeading.Foreground = title;
        RepositoryDescription.Foreground = muted;
        DemoBanner.Background = accentSoft;
        DemoBanner.BorderBrush = line;
        DemoBannerTitle.Foreground = onAccentSoft;
        DemoBannerBody.Foreground = onAccentSoft;
        DemoBannerIcon.Foreground = onAccentSoft;
        foreach (var button in new[]
                 {
                     SavesRefreshButton, SaveRevealActionButton, SavesNoticeCloseButton, NewSaveButton, RenameProfileButton, DeleteProfileButton,
                     SaveSetActiveActionButton, SavesExportButton, SaveShareActionButton, SaveDeleteActionButton,
                     SavesBackupButton, SavesRestoreButton, SavesImportButton, SavesBrowseButton,
                     SavesRepairButton, SavesImportFolderButton,
                 })
        {
            SetFocusBrushes(button, accent, accentSoft);
        }
        SavesNoticeBanner.Background = accentSoft;
        SavesNoticeBanner.BorderBrush = line;
        SavesNoticeIcon.Foreground = onAccentSoft;
        SavesActionNoticeText.Foreground = onAccentSoft;
        SavesNoticeCloseIcon.Foreground = onAccentSoft;
        CandidatesHeading.Foreground = title;
        CandidatesDescription.Foreground = muted;
        RepositoryEmptyText.Foreground = muted;
        DemoProgressCard.Background = card;
        DemoProgressCard.BorderBrush = line;
        DemoProgressTitle.Foreground = text;
        DemoProgressStep.Foreground = muted;
        DemoProgressPercent.Foreground = accent;
        DemoProgressBar.Foreground = accent;
        DemoCancelButton.BorderBrush = line;
        DemoCancelButton.Foreground = muted;
        ActionNotice.Background = accentSoft;
        ActionNotice.BorderBrush = line;
        ActionNoticeText.Foreground = onAccentSoft;
        SavesHeading.Foreground = title;
        SavesDescription.Foreground = muted;
        SavesStatusIconFrame.Background = accentSoft;
        SavesUnavailableTitle.Foreground = text;
        SavesUnavailableBody.Foreground = muted;
        SavesIcon.Foreground = accent;
        SavesEmptyCard.Background = null;
        SavesEmptyCard.Padding = new Thickness(2, 12, 4, 15);
        SavesEmptyCard.BorderThickness = new Thickness(0, 0, 0, 1);
        SavesEmptyCard.CornerRadius = new CornerRadius(0);
        SavesEmptyCard.BorderBrush = line;
        SavesEmptyTitle.Foreground = text;
        SavesEmptyBody.Foreground = muted;
        SavesSelectionBar.Background = null;
        SavesSelectionBar.Padding = new Thickness(2, 12, 4, 15);
        SavesSelectionBar.BorderThickness = new Thickness(0, 0, 0, 1);
        SavesSelectionBar.CornerRadius = new CornerRadius(0);
        SavesSelectionBar.BorderBrush = line;
        SavesSelectedLabel.Foreground = muted;
        SavesBackupCard.Background = null;
        SavesBackupCard.Padding = new Thickness(2, 12, 4, 15);
        SavesBackupCard.BorderThickness = new Thickness(0, 0, 0, 1);
        SavesBackupCard.CornerRadius = new CornerRadius(0);
        SavesBackupCard.BorderBrush = line;
        SavesBackupHeading.Foreground = title;
        SavesBackupDescription.Foreground = muted;
        SavesDirStrip.BorderBrush = line;
        SavesDirGlyph.Foreground = muted;
        SavesDirLabelText.Foreground = muted;
        SavesDirPathText.Foreground = muted;
        ApplySaveCardsPalette();
        UpdateSaveSelectionActions();

        foreach (var row in _rows)
        {
            row.Card.Background = card;
            row.Card.BorderBrush = line;
            row.NameText.Foreground = text;
            row.Status.Foreground = muted;
            row.ApplyIconPalette(accentSoft, accent);
            row.ApplyChipPalette(accentSoft, accent);
            row.InstallButton.Background = accentSoft;
            row.InstallIcon.Foreground = onAccentSoft;
            if (row.UpdateButton is not null)
            {
                row.UpdateButton.Background = accentSoft;
                row.UpdateButton.Foreground = onAccentSoft;
                SetFocusBrushes(row.UpdateButton, accent, accentSoft);
            }
            row.DemoStatus.Foreground = accent;
            row.DemoBar.Foreground = accent;
            SetFocusBrushes(row.InstallButton, accent, accentSoft);
        }
        SetFocusBrushes(DemoCancelButton, accent, accentSoft);
    }

    internal Control[] FocusStops()
    {
        if (!_showSaves)
            return _focusStops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible && control.IsTabStop).ToArray();

        var stops = new List<Control> { SavesRefreshButton, SaveRevealActionButton };
        if (SavesNoticeBanner.Visibility == Visibility.Visible)
            stops.Add(SavesNoticeCloseButton);
        stops.Add(SavesBrowseButton);
        if (SavesEmptyCard.Visibility == Visibility.Visible)
            stops.Add(SavesRepairButton);
        stops.Add(SaveProfiles);
        stops.Add(NewSaveButton);
        stops.Add(RenameProfileButton);
        stops.Add(DeleteProfileButton);
        stops.AddRange(_saveRowStops);
        stops.Add(SaveSetActiveActionButton);
        stops.Add(SavesExportButton);
        stops.Add(SaveShareActionButton);
        stops.Add(SaveDeleteActionButton);
        stops.Add(SavesBackupButton);
        stops.Add(SavesRestoreButton);
        stops.Add(SavesImportButton);
        stops.Add(SavesImportFolderButton);
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible && control.IsTabStop).ToArray();
    }

    /// <summary>Re-resolve icons and rebuild the list without reopening the page.</summary>
    internal void ReloadRepositoryRows()
    {
        BuildRepositoryRows();
    }

    private void EnsureRepositorySection()
    {
        if (!IsLoaded || !_hasSelectedSection || _showSaves)
            return;
        if (_apiRequested)
            BuildRepositoryRows();
        else
        {
            _apiRequested = true;
            _ = LoadApiRepositoriesAsync();
        }
    }

    private void BuildRepositoryRows()
    {
        // Icon refreshes and completed downloads can arrive on the saves page.
        if (!IsLoaded || !_hasSelectedSection || _showSaves)
            return;
        RepositoryListPanel.Children.Clear();
        _rows.Clear();
        _focusStops.Clear();
        _focusStops.Add(DemoCancelButton);

        if (_apiLoading)
        {
            ShowRepositoryEmpty(Get("repositoryApiLoading"));
            return;
        }
        if (_apiError.Length > 0)
        {
            ShowRepositoryEmpty(_apiError);
            return;
        }
        if (_apiRepositories.Count == 0)
        {
            ShowRepositoryEmpty(Get("repositoryApiEmpty"));
            return;
        }
        RepositoryEmptyText.Visibility = Visibility.Collapsed;
        foreach (var repository in _apiRepositories)
            RepositoryListPanel.Children.Add(BuildRepositoryRow(repository).Card);
    }

    private void ShowRepositoryEmpty(string text)
    {
        RepositoryEmptyText.Text = text;
        RepositoryEmptyText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 一个仓库一张卡：版本下拉框（已部署=成功色，可部署=警示色）+ 多构建时才出现的构建下拉框。
    /// 版本与构建都只从本站目录取，不再走档案里的 GitHub Release 部署。
    /// </summary>
    private RepositoryRow BuildRepositoryRow(RepositoryRecord repository)
    {
        var row = new RepositoryRow(repository.Repo, false, BrandsOf(repository),
            LauncherIcons.Resolve(repository.Repo, repository.Icon));
        row.NameText.Text = repository.Title(TitleLocale);
        row.Status.Text = repository.Description(TitleLocale);
        row.ApplyIconPalette(_accentSoftBrush, _accentBrush);
        row.ApplyChipPalette(_accentSoftBrush, _accentBrush);
        foreach (var combo in new[] { row.VersionBox, row.BuildBox })
        {
            combo.Background = (Brush)Resources["RepositoryControlBrush"];
            combo.BorderBrush = (Brush)Resources["RepositoryControlStrokeBrush"];
        }

        // 版本列表跟随仓库页选中的牌子（与选择器一致）；已部署的版本永远保留。
        IReadOnlyList<RepositoryVersion> visibleVersions = RepositoryBuildMatcher.FilterVersionsByVendors(
            repository.Versions,
            LauncherRepositoryFilterStore.SelectedBrands,
            version => LauncherInstalledBuilds.IsVersionInstalled(repository.Repo, version.Name));

        // 下拉里的顺序与选择器一致：自定义版本号优先，构建时间兜底。
        foreach (var version in LauncherVersionOrder.Sort(visibleVersions))
        {
            bool installed = LauncherInstalledBuilds.IsVersionInstalled(repository.Repo, version.Name);
            var item = new ComboBoxItem
            {
                Content = $"{version.DisplayName} · {(!version.IsLauncherCompatible ? version.LauncherRequirementLabel(_language) : installed ? Get(version.Retired ? "repositoryVersionRetired" : "repositoryVersionInstalled") : Get("repositoryVersionAvailable"))}",
                IsEnabled = version.IsLauncherCompatible,
                Tag = version,
                FontSize = 11,
                Foreground = installed ? _installedBrush : _availableBrush,
            };
            row.VersionBox.Items.Add(item);
        }
        row.VersionBox.SelectionChanged += (_, _) =>
        {
            if (row.VersionBox.SelectedItem is ComboBoxItem { Tag: RepositoryVersion version })
                PopulateBuildBox(row, repository, version);
        };
        var firstCompatible = row.VersionBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.IsEnabled);
        if (firstCompatible is not null)
        {
            row.VersionBox.SelectedItem = firstCompatible;
        }
        else if (repository.Versions.Count > 0)
        {
            row.VersionBox.IsEnabled = false;
            row.BuildBox.Visibility = Visibility.Collapsed;
            row.InstallButton.IsEnabled = false;
            row.DemoStatus.Visibility = Visibility.Visible;
            row.DemoStatus.Text = visibleVersions.FirstOrDefault()?.LauncherRequirementLabel(_language)
                ?? Get("repositoryNoCompatibleVersions");
        }

        row.InstallButton.Click += (_, _) =>
        {
            if (SelectedVersion(row) is { } version && SelectedBuild(row) is { } build)
                StartApiInstall(repository, version, build, row);
            else
                ShowActionNotice("repositoryActionUnavailable");
        };
        ToolTipService.SetToolTip(row.InstallButton, Get("repositoryDownloadAction"));
        AutomationProperties.SetName(row.InstallButton, $"{Get("repositoryDownloadAction")} · {row.NameText.Text}");
        AutomationProperties.SetName(row.VersionBox, $"{row.NameText.Text} · {Get("repositoryVersionLabel")}");
        AutomationProperties.SetName(row.BuildBox, $"{row.NameText.Text} · {Get("repositoryBuildLabel")}");
        row.RootGrid.SizeChanged += (_, args) => ConfigureResponsiveRow(row, args.NewSize.Width);
        _rows.Add(row);
        _focusStops.Add(row.VersionBox);
        _focusStops.Add(row.BuildBox);
        _focusStops.Add(row.InstallButton);
        // 仓库行是代码 new 的（卡片 6、图标框 5、品牌标签 3），建完按当前窗口风格落一次圆角。
        LauncherCornerStyle.Sweep(row.Card);
        return row;
    }

    private static RepositoryVersion? SelectedVersion(RepositoryRow row) =>
        (row.VersionBox.SelectedItem as ComboBoxItem)?.Tag as RepositoryVersion;

    private static RepositoryBuild? SelectedBuild(RepositoryRow row) =>
        (row.BuildBox.SelectedItem as ComboBoxItem)?.Tag as RepositoryBuild;

    /// <summary>多构建版本展开第二个下拉框；单构建隐藏，并把自动匹配结果写进状态行。</summary>
    private void PopulateBuildBox(RepositoryRow row, RepositoryRecord repository, RepositoryVersion version)
    {
        row.InstallButton.IsEnabled = version.IsLauncherCompatible && !version.Retired && _job is null;
        row.BuildBox.Items.Clear();
        var builds = version.Builds;
        // 默认构建也按选中的牌子挑：牌子切到 AMD 时不该默认选中本机那张 NVIDIA 卡的构建。
        RepositoryBuild? pick = builds.Count > 1
            ? RepositoryBuildMatcher.SelectByVendors(builds, LauncherRepositoryFilterStore.SelectedBrands)
            : null;
        if (builds.Count <= 1)
        {
            row.BuildBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            row.BuildBox.Visibility = Visibility.Visible;
            foreach (var build in builds)
            {
                bool installed = LauncherInstalledBuilds.Find(repository.Repo, version.Name, build.Id) is not null;
                var item = new ComboBoxItem
                {
                    // 「构建时间 · 描述」：时间取版本级的 builtAt（UTC），换成本地时区显示。
                    // 构建级没有独立时间戳，所以同一版本下多个构建会显示同一个时间，这是数据本身如此。
                    Content = $"{BuiltAtText(version.BuiltAt)} · {build.Label(TitleLocale)} · {VendorsOf(build)} · {(installed ? Get(version.Retired ? "repositoryVersionRetired" : "repositoryVersionInstalled") : Get("repositoryVersionAvailable"))}",
                    Tag = build,
                    FontSize = 11,
                    Foreground = installed ? _installedBrush : _availableBrush,
                };
                row.BuildBox.Items.Add(item);
            }
            var list = builds.ToList();
            row.BuildBox.SelectedIndex = pick is null ? 0 : Math.Max(0, list.IndexOf(pick));
        }

        bool anyInstalled = LauncherInstalledBuilds.IsVersionInstalled(repository.Repo, version.Name);
        row.InstallIcon.Glyph = anyInstalled ? "\uE72C" : "\uE896";
        ToolTipService.SetToolTip(row.InstallButton,
            anyInstalled ? Get("repositoryReinstallAction") : Get("repositoryDownloadAction"));
        if (builds.Count > 1)
        {
            row.DemoStatus.Visibility = Visibility.Visible;
            row.DemoStatus.Text = pick is null
                ? Get("repositoryBuildNoMatch")
                : string.Format(Get("repositoryBuildMatchedFormat"), pick.Label(TitleLocale));
        }
        else
        {
            row.DemoStatus.Visibility = Visibility.Collapsed;
        }
    }

    private static string VendorsOf(RepositoryBuild build) =>
        build.Vendors.Count == 0 ? "NVIDIA / AMD" : string.Join(" + ", build.Vendors);

    /// <summary>
    /// 目录里的 <c>builtAt</c> 是 UTC ISO 串（例如 2026-12-04T04:08:18Z），
    /// 显示成本地时区的「2026.12.04 12:08」—— 直接截字符串会让用户看到 UTC 时间，
    /// 和他本机对不上。解析失败就原样不显示，不要显示一个错的时间。
    /// </summary>
    private static string BuiltAtText(string builtAt)
    {
        if (string.IsNullOrWhiteSpace(builtAt))
            return string.Empty;
        if (!DateTimeOffset.TryParse(builtAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            return string.Empty;
        return parsed.ToLocalTime().ToString("yyyy.MM.dd HH:mm", CultureInfo.InvariantCulture);
    }

    // 双标签：一个仓库可能同时适配 N 卡和 A 卡，按 Categories 全列出来。
    private static IReadOnlyList<string> BrandsOf(RepositoryRecord repository) =>
        repository.Categories.Select(category => category switch
        {
            "Nvidia" => "nvidia",
            "AMD" => "amd",
            "Intel" => "intel",
            _ => null,
        }).OfType<string>().ToList();

    private string TitleLocale => _language switch
    {
        "zh-Hant" => "zh-TW",
        "en" => "en",
        "ja" => "ja",
        _ => "zh-CN",
    };

    private Brush StateBrush(string key)
    {
        // 已部署 / 可部署取系统语义色刷，跟随浅色、深色与高对比度；取不到时退回强调色。
        try
        {
            if (Application.Current?.Resources?.TryGetValue(key, out object? value) == true && value is Brush brush)
                return brush;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("repository", $"读取状态色失败：{error.Message}");
        }
        return _accentBrush;
    }

    private async Task LoadApiRepositoriesAsync()
    {
        _downloader ??= new RepositoryDownloader(LauncherHttpAccess.Client);
        _apiLoading = true;
        _apiError = string.Empty;
        BuildRepositoryRows();
        try
        {
            var catalog = await _downloader.FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = catalog;
            _apiRepositories = catalog.Repositories;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            _apiError = string.Format(Get("repositoryApiErrorFormat"), error.Message);
        }
        finally
        {
            _apiLoading = false;
            BuildRepositoryRows();
        }
    }

    private static void ConfigureResponsiveRow(RepositoryRow row, double width)
    {
        var narrow = width < 315;
        Grid.SetRow(row.Actions, narrow ? 1 : 0);
        Grid.SetColumn(row.Actions, narrow ? 1 : 2);
        Grid.SetColumnSpan(row.Actions, narrow ? 2 : 1);
        row.Actions.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Grid.SetColumnSpan(row.Main, narrow ? 2 : 1);
    }

    /// <summary>
    /// 下载所选版本的所选构建：目录按 repo / version / build 隔离，校验通过后才登记，
    /// 所以切换版本或构建不会把另一个 EXE 当成本次的安装结果。
    /// </summary>
    private async void StartApiInstall(RepositoryRecord repository, RepositoryVersion version, RepositoryBuild build,
        RepositoryRow row)
    {
        if (!version.IsLauncherCompatible)
        {
            row.DemoStatus.Text = version.LauncherRequirementLabel(_language);
            row.DemoStatus.Visibility = Visibility.Visible;
            return;
        }
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || _job is not null || PortInUse?.Invoke() == true)
        {
            ShowActionNotice("shaderCleanupBusy");
            return;
        }
        var download = new RepositoryDownloadTrace(version.Name) { TargetBuild = build.Id, AssetId = build.Asset.AssetId };
        if (version.Retired || !build.Asset.IsUsable)
        {
            MainWindow.ReportLaunchFailure("deploy-install", repo: repository.Repo, operation: "NoBuild", download: download);
            ShowActionNotice("repositoryActionUnavailable");
            return;
        }

        _downloader ??= new RepositoryDownloader(LauncherHttpAccess.Client);

        var job = LauncherRuntime.Jobs.Start("download", repository.Repo, $"{repository.Repo} {version.Name} {build.Id}");
        var token = job.Token;
        _job = job;
        DemoProgressCard.Visibility = Visibility.Visible;
        DemoProgressCard.Opacity = 1;
        DemoProgressMotion.Y = 0;
        DemoProgressBar.Value = 0;
        DemoProgressPercent.Text = "0%";
        DemoProgressStep.Text = Get("repositoryDemoStepPreparing");
        DemoCancelButton.Visibility = Visibility.Visible;
        DemoCancelButton.IsEnabled = true;
        row.DemoStatus.Visibility = Visibility.Visible;
        row.DemoBar.Visibility = Visibility.Visible;
        row.DemoBar.Value = 0;
        row.InstallButton.IsEnabled = false;

        var progress = new RepositoryProgress(value =>
        {
            if (!ReferenceEquals(_job, job) || token.IsCancellationRequested || !IsLoaded || _showSaves)
                return;
            double percent = value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : 0;
            string text = string.Format(Get("repositoryDownloadingFormat"), (int)percent,
                LauncherPaths.FormatBytes(value.Received));
            text = LauncherConnectionText.WithTransfer(_language, text, value);
            row.DemoBar.Value = percent;
            row.DemoStatus.Text = text;
            DemoProgressBar.Value = percent;
            DemoProgressPercent.Text = $"{(int)percent}%";
            DemoProgressStep.Text = text;
            AutomationProperties.SetName(DemoProgressBar,
                string.Format(Get("repositoryDemoProgressAutomationFormat"), (int)percent));
            job.SetProgress(percent, text);
        });

        bool installed = false;
        string stage = "deploy-install";
        void ReportInstallFailure(Exception error, string failureOperation)
        {
            if (!installed && !token.IsCancellationRequested && job.State != LauncherJobState.Cancelled && ReferenceEquals(_job, job))
                MainWindow.ReportLaunchFailure(stage, error: error, repo: repository.Repo, operation: failureOperation,
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
        }

        string repoLabel = repository.Repo.Contains('/') ? repository.Repo.Split('/')[^1] : repository.Repo;
        using var coordTask = LauncherRuntime.UpdateCoordinator.Track("repo", repoLabel, version.Name, repository.Repo, isUpdate: false);
        coordTask.ReportStatus(Get("workshopDownloading"));
        using var coordCts = CancellationTokenSource.CreateLinkedTokenSource(token, coordTask.Token);
        var coordProgress = new Progress<(long Received, long Total)>(p =>
        {
            coordTask.ReportBytes(p.Received, p.Total);
            progress.Report(p);
        });

        try
        {
            string directory = LauncherRuntime.Settings.RepoDirFor(repository.Repo, version.Name, build.Id);
            stage = "deploy-download";
            var outcome = await _downloader.DownloadAsync(build.Asset, directory, AccessToken(), coordProgress,
                coordCts.Token, deployRoot: LauncherRuntime.Settings.EffectivePortsDir, trace: download, reusePackage: true).ConfigureAwait(true);
            if (!ReferenceEquals(_job, job))
            {
                coordTask.Complete(false, Get("consoleStateCancelled"));
                return;
            }
            coordCts.Token.ThrowIfCancellationRequested();
            coordTask.ReportStatus(Get("updatesInstalling"));
            stage = "deploy-install";
            var installedRecord = LauncherRepositoryContractCache.RecordInstalled(version, new InstalledBuild
            {
                Repo = repository.Repo,
                Version = version.Name,
                BuildId = build.Id,
                Directory = directory,
                FileName = build.Asset.FileName,
                SizeBytes = build.Asset.SizeBytes,
                Sha256 = build.Asset.Sha256,
                InstalledAt = DateTime.UtcNow.ToString("o"),
            });
            var settings = LauncherRuntime.Settings;
            var port = LauncherRuntime.RegisterInstalledPort(settings, repository.Repo, installedRecord,
                LauncherRuntime.AdapterFor(repository.Repo));
            settings.Ui.SelectedRepo = port.Repo;
            settings.Ui.SelectedVersion = port.Version;
            settings.ForgetShaderCompiled(port.Repo);
            if (!LauncherSettingsStore.Save(settings))
                throw new IOException(Get("dashboardSettingsSaveUnavailable"));
            try
            {
                var profile = settings.LaunchProfileFor(repository.Repo);
                var excluded = RepositoryExtras.MigrationExclusions(profile);
                var chosen = excluded == null ? null : RepositoryExtras.ParseIdList(profile.GetValueOrDefault(RepositoryExtras.ChosenKey));
                var migrated = await Task.Run(() => LauncherWorkshopStore.MigrateDefaultMods(installedRecord,
                    settings.Stats.LastLaunchedDirectory(repository.Repo), excluded, chosen));
                foreach (var warning in migrated.Warnings) job.Log(warning, "warn");
                if (migrated.MigratedCount > 0)
                    job.Log(string.Format(Get("modsTransferCounts"), migrated.MigratedCount, migrated.SkippedCount) + " · " +
                        string.Format(Get("modsTransferSettings"), migrated.Configs.Copied, migrated.Configs.Preserved,
                            migrated.Configs.Missing, migrated.Configs.Failed));
            }
            catch (Exception migrateError)
            {
                LauncherLog.Write("repository", $"自动迁移 Mod 时发生异常（不影响仓库部署）：{migrateError.Message}");
            }
            installed = true;
            coordTask.Complete(true, Get("updatesDone"));
            job.SetProgress(100, "完成", outcome.File);
            row.DemoStatus.Text = string.Format(Get("repositoryDownloadDoneFormat"), version.DisplayName);
            row.InstallIcon.Glyph = "\uE73C";
        }
        catch (RepositoryMirrorQuotaException error)
        {
            // CC limits apply to the IP, independent of the user's account.
            if (ReferenceEquals(_job, job) && !token.IsCancellationRequested)
                DemoProgressStep.Text = row.DemoStatus.Text = error.Message;
        }
        catch (RepositoryQuotaException error)
        {
            ReportInstallFailure(error, "Quota");
            string quota = string.Format(Get("repositoryQuotaFormat"), error.RetryAfterSeconds);
            // 游客额度用尽时顺带提示登录：登录后走账号额度，而不是等一小时。
            row.DemoStatus.Text = LauncherAuth.IsSignedIn
                ? quota
                : $"{quota} {Get("repositoryQuotaGuestHint")}";
            DemoProgressStep.Text = row.DemoStatus.Text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || job.State == LauncherJobState.Cancelled)
        {
            // Do not report voluntary cancellation as a failure. If the mirror already
            // failed, record the transport failure and how the subsequent fallback ended.
            if (ReferenceEquals(_cancelledByButton, job) && download is { MirrorTransferFailed: true, Fallback: "cancelled" })
            {
                download.CancelledFallbackByUser = true;
                MainWindow.ReportLaunchFailure("deploy-download", repo: repository.Repo, operation: "Network",
                    elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
            }
            row.DemoStatus.Text = Get("repositoryDemoStepStopped");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException
                                          or UnauthorizedAccessException or RepositoryAuthorizationException
                                          or OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            ReportInstallFailure(error, error switch
            {
                RepositoryAuthorizationException => "Authorization",
                OperationCanceledException => "Timeout",
                _ => "Manual"
            });
            row.DemoStatus.Text = string.Format(Get("repositoryDownloadFailedFormat"), error.Message);
            DemoProgressStep.Text = row.DemoStatus.Text;
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                job.Finish(installed ? LauncherJobState.Done : LauncherJobState.Failed);
                _job = null;
                _cancelledByButton = null;
                DemoCancelButton.Visibility = Visibility.Collapsed;
                row.InstallButton.IsEnabled = SelectedVersion(row) is { Retired: false, IsLauncherCompatible: true };
                row.DemoBar.Visibility = Visibility.Collapsed;
                BuildRepositoryRows();
                if (installed)
                    ShowActionNotice("repositoryDeployRecorded");
            }
        }
    }

    /// <summary>账号令牌：登录系统接入后由 LauncherAuth 提供，未登录按游客下载。</summary>
    private static string? AccessToken() => LauncherAuth.AccessToken;
    private void DemoCancelButton_Click(object sender, RoutedEventArgs args)
    {
        if (_job is null)
            return;
        _cancelledByButton = _job;
        _job.Cancel();
        DemoProgressStep.Text = Get("repositoryDemoStepStopped");
    }

    private async void SavesBackup_Click(object sender, RoutedEventArgs args) =>
        await WriteSaveArchiveAsync(backup: true);

    private void SavesRefresh_Click(object sender, RoutedEventArgs args) => RefreshSaves(recover: true);

    // Only one scan runs at a time. A queued read cannot turn an automatic refresh
    // into a repair, and a stale result cannot replace the new repository's list.
    internal void RefreshSaves(bool recover = false)
    {
        if (_readingSlots)
        {
            _refreshSlotsAgain = true;
            return;
        }
        _ = RefreshSavesAsync(recover);
    }

    private async Task RefreshSavesAsync(bool recover)
    {
        _readingSlots = true;
        _saveRowsCurrent = false;
        UpdateSaveWorkButtons();
        try
        {
            var live = LauncherRuntime.Settings;
            var snapshot = SaveSnapshot(live);
            string repo = snapshot.Ui.SelectedRepo;
            string active = LauncherSaves.ActiveSlotFor(live, repo);
            string pending = LauncherSaves.PendingSlotSourceFor(live, repo);
            RefreshProfiles(snapshot.Saves.Profile);
            string profileLabel = ProfileLabel(snapshot.Saves.Profile);
            var rows = await Task.Run(() => ReadSaveRows(snapshot, profileLabel, active, pending, recover));
            if (!IsLoaded || !_showSaves || Visibility != Visibility.Visible) return;
            if (!SameSaveContext(snapshot) || active != ActiveSlotForCurrentRepo()
                || pending != LauncherSaves.PendingSlotSourceFor(LauncherRuntime.Settings, repo))
                _refreshSlotsAgain = true;
            if (_refreshSlotsAgain) return;
            ApplySaveRows(snapshot, rows, active);
            _saveRowsCurrent = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or InvalidDataException or System.Runtime.InteropServices.COMException)
        {
            if (IsLoaded && _showSaves) ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _readingSlots = false;
            bool repeat = _refreshSlotsAgain;
            _refreshSlotsAgain = false;
            if (repeat && IsLoaded && _showSaves && Visibility == Visibility.Visible)
                RefreshSaves();
            else if (IsLoaded)
                UpdateSaveWorkButtons();
        }
    }

    private sealed record SaveRows(bool HasRoots, bool CanBackup, string Current, bool Exists, string ActiveRoot,
        string PendingSource, bool ContainsActive, List<(SaveRoot Root, SaveSlot Slot)> Slots,
        Dictionary<SaveRoot, string> RootPaths);

    private static SaveRows ReadSaveRows(LauncherSettings settings, string profileLabel, string activeSlotId, string pendingSource, bool recover)
    {
        // Navigation (including AI page requests) and automatic refreshes must stay read-only.
        // Only an explicit local refresh may recover a displaced slot before discovery.
        string currentSavesDir = LauncherSaves.ResolveSavesDirFor(settings, settings.Ui.SelectedRepo);
        bool discover = settings.Saves.Profile == 0 && settings.Saves.Dir.Length == 0;
        if (recover && !discover)
            LauncherSaves.EnsureReplacementsRecovered(currentSavesDir);
        var roots = new List<SaveRoot> { new() { SavesDir = currentSavesDir, Label = profileLabel } };
        if (discover)
            roots.AddRange(LauncherSaves.DiscoverRoots(settings));
        var slots = new List<(SaveRoot Root, SaveSlot Slot)>();
        string activeSavesDir = LauncherSaves.CanonicalPath(currentSavesDir);
        var activeRoot = roots.FirstOrDefault(r =>
            string.Equals(LauncherSaves.CanonicalPath(r.SavesDir), activeSavesDir, StringComparison.OrdinalIgnoreCase));

        // 优先展示当前仓库实际生效的 saves 目录；未手动锁定存档目录时，再补充其它根中不同槽位或不同进度的存档
        // （按 SlotId + Title + Size 去重，既避免导入/同步后出现两份完全相同的副本，也能及时看到游戏内新建或跨仓库的存档）。
        var activeSlots = activeRoot is not null ? LauncherSaves.ListSlots(activeRoot.SavesDir, recover: recover && discover) : [];
        var seenSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (activeRoot is not null)
        {
            foreach (var slot in activeSlots)
            {
                seenSignatures.Add($"{slot.Id}|{slot.Title}|{slot.Size}");
                slots.Add((activeRoot, slot));
            }
        }
        if (discover)
        {
            foreach (var root in roots)
            {
                if (activeRoot is not null && string.Equals(
                        LauncherSaves.CanonicalPath(root.SavesDir), activeSavesDir, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    foreach (var slot in LauncherSaves.ListSlots(root.SavesDir, recover: recover))
                    {
                        if (seenSignatures.Add($"{slot.Id}|{slot.Title}|{slot.Size}"))
                            slots.Add((root, slot));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
            }
        }

        string pendingSourceDir = LauncherSaves.CanonicalPath(pendingSource);
        bool activeRootHasActiveSlot = activeSlotId.Length > 0 && activeSlots.Any(s =>
            string.Equals(s.Id, activeSlotId, StringComparison.OrdinalIgnoreCase));

        return new SaveRows(roots.Count > 0, activeSlots.Count > 0, currentSavesDir, Directory.Exists(currentSavesDir),
            activeSavesDir, pendingSourceDir, activeRootHasActiveSlot, slots,
            roots.ToDictionary(root => root, root => LauncherSaves.CanonicalPath(root.SavesDir)));
    }

    private void ApplySaveRows(LauncherSettings settings, SaveRows rows, string activeSlotId)
    {
        string previousRoot = LauncherSaves.CanonicalPath(_selectedSaveRoot);
        string previousId = _selectedSaveId;
        SavesSlotsPanel.Children.Clear();
        _saveRowStops.Clear();
        _saveCards.Clear();

        var slots = rows.Slots;
        string currentSavesDir = _currentSavesDir = rows.Current;
        _currentSavesDirExists = rows.Exists;
        string activeSavesDir = rows.ActiveRoot;
        string pendingSourceDir = rows.PendingSource;
        bool activeRootHasActiveSlot = rows.ContainsActive;
        bool hasRoots = rows.HasRoots;
        _hasSaveRoots = hasRoots;
        _hasAnySaveSlots = slots.Count > 0;
        SavesDescription.Visibility = SavesSlotsPanel.Visibility = SavesSelectionBar.Visibility =
            _hasAnySaveSlots ? Visibility.Visible : Visibility.Collapsed;
        SavesDirInfoGrid.Visibility = hasRoots ? Visibility.Visible : Visibility.Collapsed;
        SaveRevealActionButton.Visibility = _currentSavesDirExists || _hasAnySaveSlots ? Visibility.Visible : Visibility.Collapsed;
        SavesBackupButton.Visibility = rows.CanBackup ? Visibility.Visible : Visibility.Collapsed;
        ConfigureResponsiveSavesLayout(SavesSection.ActualWidth);
        SavesStatusCard.Visibility = hasRoots ? Visibility.Collapsed : Visibility.Visible;
        SavesEmptyCard.Visibility = hasRoots && slots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavesEmptyTitle.Text = Get("savesEmptyTitle");
        SavesEmptyBody.Text = Get("savesEmptyBody");
        _saveFolderHint?.Cancel();
        SavesRepairButton.Visibility = Visibility.Collapsed;
        if (slots.Count == 0 && settings.Saves.Profile == 0 && settings.Saves.Dir.Length > 0)
            _ = CheckConfiguredFolderAsync(currentSavesDir);

        SaveSlotCardView? matchPrevious = null;
        SaveSlotCardView? matchActive = null;
        SaveSlotCardView? firstView = null;

        foreach (var (root, slot) in slots.Take(30))
        {
            var (displayTitle, slotBadge) = SaveSlotLabels(slot);
            string metaText = slot.IsAutosave
                ? $"{root.Label} · {Get("savesSlotAutosaveHint")} · {slot.ModifiedLabel} · {slot.SizeLabel}"
                : $"{root.Label} · {slot.ModifiedLabel} · {slot.SizeLabel}";
            string rootCanonical = rows.RootPaths[root];
            bool idMatches = activeSlotId.Length > 0 && string.Equals(activeSlotId, slot.Id, StringComparison.OrdinalIgnoreCase);
            bool isActive = idMatches && (pendingSourceDir.Length > 0
                ? string.Equals(rootCanonical, pendingSourceDir, StringComparison.OrdinalIgnoreCase)
                : !activeRootHasActiveSlot || string.Equals(rootCanonical, activeSavesDir, StringComparison.OrdinalIgnoreCase));

            var card = new Button
            {
                Style = (Style)Resources["SaveSlotCardStyle"],
            };
            ToolTipService.SetToolTip(card, slot.Dir);
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var selectionIndicator = new Border
            {
                Width = 3,
                Height = 26,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0,
            };
            AutomationProperties.SetAccessibilityView(selectionIndicator,
                Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            Grid.SetColumn(selectionIndicator, 0);
            grid.Children.Add(selectionIndicator);

            var slotIcon = new FontIcon
            {
                Glyph = slot.IsAutosave ? "\uE81C" : "\uE74E",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 17,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAccessibilityView(slotIcon,
                Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            var thumbnail = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = slotIcon,
            };
            Grid.SetColumn(thumbnail, 1);
            grid.Children.Add(thumbnail);

            var stack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var titleGrid = new Grid
            {
                ColumnSpacing = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = displayTitle,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(titleText, 0);
            titleGrid.Children.Add(titleText);

            Border? slotBadgeBorder = null;
            TextBlock? slotBadgeLabel = null;
            if (slotBadge is not null)
            {
                slotBadgeLabel = new TextBlock
                {
                    Text = slotBadge,
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                };
                slotBadgeBorder = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2, 7, 2),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = slotBadgeLabel,
                };
                Grid.SetColumn(slotBadgeBorder, 1);
                titleGrid.Children.Add(slotBadgeBorder);
            }
            stack.Children.Add(titleGrid);

            var metaBlock = new TextBlock
            {
                Text = metaText,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
            };
            stack.Children.Add(metaBlock);
            Grid.SetColumn(stack, 2);
            grid.Children.Add(stack);

            Border? activeBadgeBorder = null;
            FontIcon? activeBadgeIcon = null;
            TextBlock? activeBadgeLabel = null;
            if (isActive)
            {
                activeBadgeIcon = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAccessibilityView(activeBadgeIcon,
                    Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                activeBadgeLabel = new TextBlock
                {
                    Text = Get("savesActiveAction"),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var activeBadgeContent = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                activeBadgeContent.Children.Add(activeBadgeIcon);
                activeBadgeContent.Children.Add(activeBadgeLabel);
                activeBadgeBorder = new Border
                {
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(9, 3, 9, 3),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = activeBadgeContent,
                };
                Grid.SetColumn(activeBadgeBorder, 3);
                grid.Children.Add(activeBadgeBorder);
            }

            card.Content = grid;
            var view = new SaveSlotCardView
            {
                RootDir = root.SavesDir,
                SlotId = slot.Id,
                SlotDir = slot.Dir,
                DisplayTitle = displayTitle,
                SlotBadgeText = slotBadge,
                IsAutosave = slot.IsAutosave,
                IsActive = isActive,
                Card = card,
                SelectionIndicator = selectionIndicator,
                IconFrame = thumbnail,
                SlotIcon = slotIcon,
                TitleText = titleText,
                SlotBadgeBorder = slotBadgeBorder,
                SlotBadgeLabel = slotBadgeLabel,
                MetaText = metaBlock,
                ActiveBadgeBorder = activeBadgeBorder,
                ActiveBadgeIcon = activeBadgeIcon,
                ActiveBadgeLabel = activeBadgeLabel,
            };

            ApplyCardVisualState(view, selected: false);
            card.Click += (_, _) => SelectSave(view);
            string automationSummary = isActive
                ? $"{displayTitle} · {Get("savesActiveAction")} · {metaText}"
                : $"{displayTitle} · {metaText}";
            AutomationProperties.SetName(card, automationSummary);
            AutomationProperties.SetAutomationId(card, $"SaveSlot_{slot.Id}");
            // 存档卡片是代码 new 的：建完按当前窗口风格落一次圆角（Win10 档直角）。
            LauncherCornerStyle.Sweep(card);
            _saveCards.Add(view);
            _saveRowStops.Add(card);
            SavesSlotsPanel.Children.Add(card);

            firstView ??= view;
            if (isActive && matchActive is null)
                matchActive = view;
            if (previousId.Length > 0
                && string.Equals(previousId, slot.Id, StringComparison.OrdinalIgnoreCase)
                && (previousRoot.Length == 0 || string.Equals(previousRoot, rootCanonical, StringComparison.OrdinalIgnoreCase)))
            {
                matchPrevious = view;
            }
        }

        var initialSelection = matchPrevious ?? matchActive ?? firstView;
        if (initialSelection is not null)
            SelectSave(initialSelection);
        else
            ClearSaveSelection();

        UpdateSavesDirSummary();
    }

    private void SavesSection_SizeChanged(object sender, SizeChangedEventArgs args) =>
        ConfigureResponsiveSavesLayout(args.NewSize.Width);

    private void ConfigureResponsiveSavesLayout(double width)
    {
        if (width <= 0)
            return;

        bool narrowHeader = width < 410;
        SavesHeader.RowSpacing = narrowHeader ? 8 : 0;
        Grid.SetRow(SavesHeaderActions, narrowHeader ? 1 : 0);
        Grid.SetColumn(SavesHeaderActions, narrowHeader ? 0 : 1);
        Grid.SetColumnSpan(SavesHeaderActions, narrowHeader ? 2 : 1);
        SavesHeaderActions.HorizontalAlignment = narrowHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumnSpan(SavesHeaderTextPanel, narrowHeader ? 2 : 1);

        bool narrowSelection = width < 650;
        SavesSelectionGrid.RowSpacing = narrowSelection ? 10 : 0;
        Grid.SetRow(SavesSelectionActions, narrowSelection ? 1 : 0);
        Grid.SetColumn(SavesSelectionActions, narrowSelection ? 0 : 1);
        Grid.SetColumnSpan(SavesSelectionActions, narrowSelection ? 2 : 1);
        SavesSelectionActions.HorizontalAlignment = narrowSelection ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumnSpan(SavesSelectionSummaryPanel, narrowSelection ? 2 : 1);

        bool narrowSelectionButtons = width < 520;
        SaveProfileGrid.RowSpacing = narrowSelectionButtons ? 8 : 0;
        Grid.SetColumnSpan(SaveProfiles, narrowSelectionButtons ? 2 : 1);
        Grid.SetRow(SaveProfileActions, narrowSelectionButtons ? 1 : 0);
        Grid.SetColumn(SaveProfileActions, narrowSelectionButtons ? 0 : 1);
        Grid.SetColumnSpan(SaveProfileActions, narrowSelectionButtons ? 2 : 1);
        SavesSelectionActions.RowSpacing = narrowSelectionButtons ? 8 : 0;
        Grid.SetRow(SaveShareActionButton, narrowSelectionButtons ? 1 : 0);
        Grid.SetColumn(SaveShareActionButton, narrowSelectionButtons ? 0 : 2);
        Grid.SetRow(SaveDeleteActionButton, narrowSelectionButtons ? 1 : 0);
        Grid.SetColumn(SaveDeleteActionButton, narrowSelectionButtons ? 1 : 3);

        bool canBackup = SavesBackupButton.Visibility == Visibility.Visible;
        bool narrowBackup = width < (canBackup ? 640 : 490);
        SavesBackupActionsGrid.RowSpacing = narrowBackup ? 8 : 0;
        Grid.SetColumn(SavesRestoreButton, canBackup ? 1 : 0);
        Grid.SetRow(SavesImportButton, narrowBackup ? 1 : 0);
        Grid.SetColumn(SavesImportButton, narrowBackup ? 0 : canBackup ? 2 : 1);
        Grid.SetRow(SavesImportFolderButton, narrowBackup ? 1 : 0);
        Grid.SetColumn(SavesImportFolderButton, narrowBackup ? 1 : canBackup ? 3 : 2);

        bool narrowDir = width < 480;
        SavesDirStrip.RowSpacing = narrowDir ? 10 : 0;
        Grid.SetColumnSpan(SavesStatusCard, narrowDir ? 2 : 1);
        Grid.SetRow(SavesBrowseButton, narrowDir ? 1 : 0);
        Grid.SetColumn(SavesBrowseButton, narrowDir ? 0 : 1);
        Grid.SetColumnSpan(SavesBrowseButton, narrowDir ? 2 : 1);
        SavesBrowseButton.HorizontalAlignment = narrowDir ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumnSpan(SavesDirInfoGrid, narrowDir ? 2 : 1);
    }

    private void SavesNoticeCloseButton_Click(object sender, RoutedEventArgs args)
    {
        SavesNoticeBanner.Visibility = Visibility.Collapsed;
        SavesNoticeBanner.Opacity = 0;
        SavesActionNoticeText.Text = string.Empty;
    }

    private void ShowSavesNotice(string key) => ShowSavesNoticeText(Get(key));

    private void ShowSavesNoticeText(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            SavesNoticeBanner.Visibility = Visibility.Collapsed;
            SavesActionNoticeText.Text = string.Empty;
            return;
        }
        SavesActionNoticeText.Text = message;
        SavesActionNoticeText.Visibility = Visibility.Visible;
        SavesNoticeBanner.Visibility = Visibility.Visible;
        if (_reduceMotion)
        {
            SavesNoticeBanner.Opacity = 1;
            SavesActionNoticeMotion.Y = 0;
            return;
        }
        AnimatePair(SavesNoticeBanner, SavesActionNoticeMotion, 0, 1, 5, 0, 0, 190);
    }

    private void ShowActionNotice(string key)
    {
        _actionNoticeKey = key;
        ActionNoticeText.Text = Get(key);
        _noticeTimer.Stop();
        _noticeStoryboard?.Stop();
        ActionNotice.Visibility = Visibility.Visible;
        if (_reduceMotion)
        {
            ActionNotice.Opacity = 1;
            ActionNoticeMotion.Y = 0;
        }
        else
        {
            ActionNotice.Opacity = 0;
            ActionNoticeMotion.Y = 5;
            AnimatePair(ActionNotice, ActionNoticeMotion, 0, 1, 5, 0, 0, 190);
        }
        _noticeTimer.Start();
    }

    private void NoticeTimer_Tick(object? sender, object args)
    {
        _noticeTimer.Stop();
        if (_reduceMotion)
        {
            ActionNotice.Visibility = Visibility.Collapsed;
            _actionNoticeKey = null;
            return;
        }

        _noticeStoryboard?.Stop();
        var storyboard = new Storyboard();
        AddAnimation(storyboard, ActionNotice, "Opacity", 1, 0, 0, 150, 0);
        AddAnimation(storyboard, ActionNoticeMotion, "Y", 0, -4, 0, 170, 0);
        storyboard.Completed += (_, _) =>
        {
            ActionNotice.Visibility = Visibility.Collapsed;
            ActionNotice.Opacity = 1;
            ActionNoticeMotion.Y = 0;
            _actionNoticeKey = null;
        };
        _noticeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void Pane_Loaded(object sender, RoutedEventArgs args)
    {
        // Loaded also fires for collapsed settings controls. Wait for ShowSection
        // instead of silently selecting the legacy repository page.
        if (!_hasSelectedSection)
            return;
        if (_showSaves)
            QueueSavesRefresh();
        else
            EnsureRepositorySection();
    }

    private void Pane_Unloaded(object sender, RoutedEventArgs args)
    {
        _noticeTimer.Stop();
    }

    private static void SetFocusBrushes(Control control, Brush primary, Brush secondary)
    {
        control.FocusVisualPrimaryBrush = primary;
        control.FocusVisualSecondaryBrush = secondary;
    }

    private void AnimatePair(FrameworkElement element, TranslateTransform translation,
        double fromOpacity, double toOpacity, double fromY, double toY, int delay, int duration)
    {
        var storyboard = new Storyboard();
        AddAnimation(storyboard, element, "Opacity", fromOpacity, toOpacity, 0, duration, delay);
        AddAnimation(storyboard, translation, "Y", fromY, toY, 0, duration + 35, delay);
        if (ReferenceEquals(element, ActionNotice))
            _noticeStoryboard = storyboard;
        storyboard.Begin();
    }

    private static void AddAnimation(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int delayMilliseconds, int durationMilliseconds, int beginMilliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            BeginTime = TimeSpan.FromMilliseconds(beginMilliseconds),
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void Tint(string key, Brush source)
    {
        if (Resources.TryGetValue(key, out object? existing) && existing is SolidColorBrush target
            && source is SolidColorBrush solid)
        {
            target.Color = solid.Color;
            return;
        }
        Resources[key] = source;
    }

    private static Brush MixBrush(Brush baseBrush, Brush accentBrush, double weight, Brush fallback)
    {
        if (baseBrush is not SolidColorBrush a || accentBrush is not SolidColorBrush b)
            return fallback;
        byte Blend(byte from, byte to) => (byte)Math.Clamp(Math.Round(from + (to - from) * weight), 0, 255);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(
            a.Color.A == 0 ? b.Color.A : a.Color.A,
            Blend(a.Color.R, b.Color.R),
            Blend(a.Color.G, b.Color.G),
            Blend(a.Color.B, b.Color.B)));
    }

    private string Loc(string key, string fallback)
    {
        var localized = _text(key);
        return string.IsNullOrWhiteSpace(localized) || string.Equals(localized, key, StringComparison.Ordinal)
            ? fallback
            : localized;
    }

    private string Get(string key)
    {
        var localized = _text(key);
        return string.IsNullOrWhiteSpace(localized) || localized == key ? FallbackText(key) : localized;
    }

    private static string FallbackText(string key) => key switch
    {
        "repositoryHeading" => "游戏仓库",
        "repositoryDescription" => "从云档案与内置清单读取仓库，按需部署到本地端口目录。",
        "repositoryDemoBannerTitle" => "部署来源",
        "repositoryDemoBannerBody" => "仓库列表来自云档案与内置适配清单；部署只下载元数据声明的发布包，写入端口目录。",
        // “可用仓库”卡片已删除；空状态复用原来的标题/正文两条 key。
        "repositoryLocalEmptyTitle" => "没有可用的仓库",
        "repositoryLocalEmptyBody" => "云档案为空且内置清单没有可部署的仓库；请在“云服务”里刷新档案。",
        "repositoryCandidatesHeading" => "支持仓库",
        "repositoryCandidatesDescription" => "候选仓库来自适配清单；更新按钮表示可检查上游发布。",
        "repositoryStatusUnknown" => "状态未知",
        "repositoryRowInstalled" => "已部署 · {0}",
        "repositoryRowAvailable" => "可部署 · {0} 星",
        "repositoryRowAvailableNoStars" => "可部署",
        "repositoryRowBuildOnly" => "仅源码编译",
        "repositoryRowUnavailable" => "暂不可部署",
        "repositoryInstalledFormat" => "已部署 · {0}",
        "repositoryInstallTooltip" => "下载并部署该仓库",
        "repositoryUpdatePreviewAction" => "更新",
        "repositoryUpdatePreviewTooltip" => "检查并安装上游更新",
        "repositoryActionUnavailable" => "该仓库没有可用的适配定义。",
        "shaderCleanupBusy" => "请先退出游戏，等待其他任务结束后重试。",
        "repositoryDeployRecorded" => "部署完成，已登记为本地端口。",
        "repositoryDeployDone" => "部署完成：{0}",
        "repositoryDeployFailed" => "部署失败：{0}",
        "repositoryDeploySkipped" => "已跳过：{0}",
        "repositoryDemoProgressTitle" => "部署进度",
        "repositoryDemoCancel" => "取消部署",
        "repositoryDemoProgressAutomationFormat" => "总进度 {0}%",
        "repositoryDemoStepPreparing" => "准备中…",
        "repositoryDemoStepStopped" => "已取消。",
        "savesHeading" => "存档管理",
        "savesDescription" => "备份、导入与还原游戏存档。",
        "savesUnavailableTitle" => "未找到存档目录",
        "savesUnavailableBody" => "没有发现游戏存档目录；请手动选择存档所在文件夹。",
        "savesEmptyTitle" => "存档目录为空",
        "savesEmptyBody" => "目录存在但还没有存档槽位。",
        "savesBrowsePreviewAction" => "选择目录",
        "savesBackupAction" => "立即备份",
        "savesRestoreAction" => "还原备份",
        "savesImportAction" => "导入存档",
        "savesExportAction" => "导出存档",
        "savesRefreshAction" => "刷新",
        "savesRevealAction" => "打开",
        "savesOpenFolderAction" => "打开目录",
        "savesSetActiveAction" => "设为默认",
        "savesActiveAction" => "当前默认",
        "savesReapplyAction" => "重新应用此存档",
        "savesDeleteAction" => "删除",
        "savesSlotAutosaveBadge" => "自动保存槽",
        "savesSlotManualBadgeFormat" => "手动槽位 {0}",
        "savesSlotAutosaveHint" => "游戏自动写入，与手动槽位独立",
        "savesBrowseDone" => "已更新存档目录。",
        "repositoryApiLoading" => "正在读取本站仓库…",
        "repositoryApiEmpty" => "本站仓库目录为空。",
        "repositoryApiErrorFormat" => "仓库目录读取失败：{0}",
        "repositoryVersionInstalled" => "已部署",
        "repositoryVersionRetired" => "已部署（已下架）",
        "repositoryVersionAvailable" => "可部署",
        "repositoryVersionLabel" => "版本",
        "repositoryBuildLabel" => "构建",
        "repositoryDownloadAction" => "下载并安装",
        "repositoryReinstallAction" => "重新安装",
        "repositoryDownloadingFormat" => "下载中 {0}% · {1}",
        "repositoryDownloadDoneFormat" => "已部署 {0}",
        "repositoryDownloadFailedFormat" => "下载失败：{0}",
        "repositoryQuotaFormat" => "下载额度已用尽，约 {0} 秒后再试",
        "repositoryAuthExpired" => "启动器授权已失效，请重新登录",
        "repositoryBuildMatchedFormat" => "已自动匹配：{0}",
        "repositoryBuildNoMatch" => "没有匹配本机显卡的构建，请手动选择",
        "savesBackupDone" => "备份完成。",
        _ => key
    };

    private sealed class RepositoryRow
    {
        private readonly List<(Border Frame, TextBlock Label)> _chips = [];
        private readonly Border _iconFrame;
        private readonly Image _icon;
        private readonly FontIcon _iconFallback;

        public RepositoryRow(string name, bool showUpdatePreview, IReadOnlyList<string> brands, string iconPath)
        {
            Name = name;
            Card = new Border
            {
                Padding = new Thickness(11, 9, 9, 9),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6)
            };
            RootGrid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Card.Child = RootGrid;

            // 项目图标：Image 铺满 22x22 的圆角框；档案里没有图标（或解码失败）时退回仓库字形。
            // 圆角裁剪靠外层 Border：只有 Border 会把子元素裁到 CornerRadius。
            _icon = new Image
            {
                Stretch = Stretch.UniformToFill,
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAccessibilityView(_icon,
                Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            _iconFallback = new FontIcon
            {
                Glyph = RepositoryGlyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
            };
            _iconFrame = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            var iconHost = new Grid();
            iconHost.Children.Add(_icon);
            iconHost.Children.Add(_iconFallback);
            _iconFrame.Child = iconHost;
            // 位图解码是异步的：文件损坏时不会在 SetIcon 里抛异常，只能靠这个回调退回字形。
            _icon.ImageFailed += (_, _) => ShowFallback();
            Grid.SetRowSpan(_iconFrame, 2);
            RootGrid.Children.Add(_iconFrame);
            SetIcon(iconPath);

            Main = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(Main, 1);
            RootGrid.Children.Add(Main);
            NameText = new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            Main.Children.Add(NameText);
            Status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Main.Children.Add(Status);

            // 显卡品牌标签照官网的 NVIDIA / AMD / Intel 写法，标签判据来自档案 tags。
            BrandChips = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Margin = new Thickness(0, 2, 0, 0),
            };
            foreach (string brand in brands)
            {
                string label = LauncherRepositoryBrands.LabelOf(brand);
                if (label.Length == 0)
                    continue;
                var chipText = new TextBlock { Text = label, FontSize = 9 };
                var frame = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = chipText,
                };
                AutomationProperties.SetAccessibilityView(frame,
                    Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                _chips.Add((frame, chipText));
                BrandChips.Children.Add(frame);
            }
            BrandChips.Visibility = _chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Main.Children.Add(BrandChips);
            // 版本下拉框：一项一个版本，文字前缀是“已部署/可部署”，颜色用系统语义色。
            VersionBox = new LauncherComboBox
            {
                MinWidth = 128,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 0),
            };
            Main.Children.Add(VersionBox);
            // 只有多构建版本才显示；单构建时保持折叠，避免多余的下拉框。
            BuildBox = new LauncherComboBox
            {
                MinWidth = 128,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
            };
            Main.Children.Add(BuildBox);
            DemoStatus = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            Main.Children.Add(DemoStatus);
            DemoBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 4, Visibility = Visibility.Collapsed };
            Main.Children.Add(DemoBar);

            Actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(Actions, 2);
            RootGrid.Children.Add(Actions);

            if (showUpdatePreview)
            {
                UpdateButton = new Button
                {
                    MinWidth = 52,
                    Height = 32,
                    Padding = new Thickness(7, 3, 7, 3),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5)
                };
                Actions.Children.Add(UpdateButton);
            }

            InstallButton = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5)
            };
            InstallIcon = new FontIcon
            {
                Glyph = "\uE896",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 14
            };
            InstallButton.Content = InstallIcon;
            Actions.Children.Add(InstallButton);


        }

        /// <summary>没有项目图标时用的仓库字形（Segoe MDL2 Assets 的“库”）。</summary>
        private const string RepositoryGlyph = "\uE81E";

        public string Name { get; }
        public Border Card { get; }
        public Grid RootGrid { get; }
        public StackPanel Main { get; }
        public StackPanel BrandChips { get; }
        public ComboBox VersionBox { get; }
        public ComboBox BuildBox { get; }
        public StackPanel Actions { get; }
        public TextBlock NameText { get; }
        public TextBlock Status { get; }
        public TextBlock DemoStatus { get; }
        public ProgressBar DemoBar { get; }
        public Button? UpdateButton { get; }
        public Button InstallButton { get; }
        public FontIcon InstallIcon { get; }

        internal void ApplyChipPalette(Brush background, Brush foreground)
        {
            foreach (var (frame, label) in _chips)
            {
                frame.Background = background;
                label.Foreground = foreground;
            }
        }

        /// <summary>图标框与回退字形跟随调色板：底色用柔和强调色，字形用强调色。</summary>
        internal void ApplyIconPalette(Brush background, Brush foreground)
        {
            _iconFrame.Background = background;
            _iconFallback.Foreground = foreground;
        }

        /// <summary>
        /// 载入本地图标文件；路径为空、文件不存在时直接保留回退字形。
        /// 位图解码是异步的，损坏文件由构造函数里挂的 ImageFailed 回调退回字形。
        /// </summary>
        internal void SetIcon(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowFallback();
                return;
            }
            try
            {
                if (!File.Exists(path))
                {
                    ShowFallback();
                    return;
                }
                // 与仓库选择器同一个解码尺寸，列表里不需要原始分辨率的位图。
                var image = new BitmapImage { DecodePixelWidth = 48 };
                image.UriSource = new Uri(Path.GetFullPath(path));
                _icon.Source = image;
                _icon.Visibility = Visibility.Visible;
                _iconFallback.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException or UriFormatException)
            {
                ShowFallback();
            }
        }

        private void ShowFallback()
        {
            _icon.Visibility = Visibility.Collapsed;
            _iconFallback.Visibility = Visibility.Visible;
        }
    }
}
