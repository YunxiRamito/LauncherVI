using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace LauncherVI;

/// <summary>
/// 右栏画面参数浮层的专项配置档适配（参考设置一级页面子页面系统）：
/// - 命中专项配置档时自动覆盖右栏经典画面参数，并自适应放宽抽屉宽度；
/// - 顶部采用与设置页一致的分段子页面导航（图标 + 标题 + 已修改计数徽章，宽栏横排、多页自动折行）；
/// - 内容按分区采用圆角边框卡片分组，每项带修改圆点与单项恢复默认按钮；
/// - 对可搜索的高级引擎页提供紧凑关键词筛选与「仅看已修改」切换；
/// - 与设置页共享同一套存储（settings.ini / controls.ini / sidecar-ini / PortProfileValues）。
/// </summary>
public sealed partial class LaunchParamsFlyoutPane
{
    private sealed class FlyoutOptionEntry
    {
        internal required PortProfileOption Option { get; init; }
        internal required FrameworkElement InputControl { get; init; }
        internal Ellipse? ModifiedDot { get; init; }
        internal Button? ResetButton { get; init; }
        internal required Action<string> SyncControl { get; init; }
    }

    private PortLaunchProfile? _activeFlyoutProfile;
    private string _activeFlyoutRepo = string.Empty;
    private string _activeFlyoutVersion = string.Empty;
    private string? _activeFlyoutInstallDir;
    private string _activeFlyoutPageId = string.Empty;
    private string _flyoutSearchQuery = string.Empty;
    private bool _flyoutModifiedOnly;
    private PortIniDocument? _flyoutSettingsIni;
    private ControlsIniDocument? _flyoutControlsIni;
    private bool _flyoutProfileLoading;
    private int _flyoutCloudRefreshInFlight;
    private readonly List<FlyoutOptionEntry> _flyoutBindings = [];
    private readonly List<Control> _flyoutHeaderFocusStops = [];
    private readonly List<Control> _flyoutFocusStops = [];
    private StackPanel? _flyoutResultsHost;

    private string FlyoutLocale() =>
        string.IsNullOrWhiteSpace(LauncherRuntime.Settings.Ui.Language)
            ? "zh-CN"
            : LauncherRuntime.Settings.Ui.Language;

    private PortLaunchProfile? ResolveFlyoutProfile(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return null;

        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);
        var record = LauncherRuntime.RepositoryCatalog?.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = installed?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.Versions.FirstOrDefault();

        return LauncherPortProfiles.ResolveForRepo(repo, version, record, installed?.PortDir);
    }

    private string? FlyoutInstallDir(string repo) => LauncherRuntime.InstalledFor(repo)?.PortDir;

    /// <summary>
    /// 若当前仓库命中专项配置档则返回 true 并渲染专项子页系统；否则恢复经典画面参数并返回 false。
    /// </summary>
    private bool RefreshPortProfileMode(string repo)
    {
        ApplyButton.IsEnabled = true;
        ApplyButton.Opacity = 1;
        TriggerFlyoutCloudProfileRefresh();
        PortLaunchProfile? profile = ResolveFlyoutProfile(repo);
        if (profile is null)
        {
            _activeFlyoutProfile = null;
            _activeFlyoutRepo = repo;
            _activeFlyoutPageId = string.Empty;
            _flyoutSearchQuery = string.Empty;
            _flyoutModifiedOnly = false;
            _flyoutSettingsIni = null;
            _flyoutControlsIni = null;
            _flyoutBindings.Clear();
            _flyoutHeaderFocusStops.Clear();
            _flyoutFocusStops.Clear();
            _flyoutResultsHost = null;
            PortProfileRoot.Children.Clear();
            PortProfileRoot.Visibility = Visibility.Collapsed;
            ClassicParamsRoot.Visibility = Visibility.Visible;
            return false;
        }

        bool changed = _activeFlyoutProfile is null
            || !string.Equals(_activeFlyoutProfile.Id, profile.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_activeFlyoutRepo, repo, StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            _flyoutSearchQuery = string.Empty;
            _flyoutModifiedOnly = false;
        }

        _activeFlyoutProfile = profile;
        _activeFlyoutRepo = repo;
        _activeFlyoutVersion = LauncherRuntime.Settings.Ui.SelectedVersion;
        string? installDir = _activeFlyoutInstallDir = FlyoutInstallDir(repo);
        _flyoutSettingsIni = LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
        _flyoutControlsIni = LauncherControlsIni.Load(profile, installDir: installDir);

        ClassicParamsRoot.Visibility = Visibility.Collapsed;
        PortProfileRoot.Visibility = Visibility.Visible;

        string locale = FlyoutLocale();
        PaneHeading.Text = profile.Title(locale);
        ApplyHint.Text = Text("paramsFlyoutApplyHint");

        var flyoutPages = GetFlyoutPages(profile);
        if (changed || !flyoutPages.Any(p => string.Equals(p.Id, _activeFlyoutPageId, StringComparison.OrdinalIgnoreCase)))
            _activeFlyoutPageId = flyoutPages.Count > 0 ? flyoutPages[0].Id : string.Empty;

        RebuildFlyoutProfileUi(profile, flyoutPages, locale);
        return true;
    }

    private void RefreshPortProfilePalette()
    {
        if (_activeFlyoutProfile is null)
            return;
        RebuildFlyoutProfileUi(_activeFlyoutProfile, GetFlyoutPages(_activeFlyoutProfile), FlyoutLocale());
    }

    private static List<PortProfilePage> GetFlyoutPages(PortLaunchProfile profile)
    {
        // 参考设置一级页面的子页面系统：保留除纯键位大表之外的所有专项子页（含画面/常规/性能/高级等）。
        var pages = profile.Pages
            .Where(page => !string.Equals(page.Id, "keybinds", StringComparison.OrdinalIgnoreCase)
                && page.Sections.Any(section => section.Options.Any(opt => !string.Equals(opt.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))))
            .ToList();
        if (pages.Count == 0 && profile.Pages.Count > 0)
            pages.Add(profile.Pages[0]);
        return pages;
    }

    private int CountModifiedInPage(PortLaunchProfile profile, PortProfilePage page, IReadOnlyDictionary<string, string> stored)
    {
        int count = 0;
        foreach (PortProfileSection section in page.Sections)
        {
            foreach (PortProfileOption opt in section.Options)
            {
                if (string.Equals(opt.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = LauncherPortProfiles.ResolveEffectiveValue(profile, opt, stored, _flyoutSettingsIni, _flyoutControlsIni);
                if (IsFlyoutOptionModified(opt, value))
                    count++;
            }
        }
        return count;
    }

    private void TriggerFlyoutCloudProfileRefresh()
    {
        if (!LauncherPortProfiles.ShouldAutoRefreshCloud(TimeSpan.FromSeconds(30)))
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _flyoutCloudRefreshInFlight, 1, 0) != 0)
            return;

        _ = RefreshFlyoutCloudProfilesAsync();
    }

    private async Task RefreshFlyoutCloudProfilesAsync()
    {
        try
        {
            PortProfileCatalogRefreshResult result = await LauncherPortProfiles
                .RefreshCloudCatalogIfChangedAsync(
                    LauncherHttpAccess.Client,
                    CancellationToken.None,
                    LauncherPortProfiles.DefaultCloudRefreshTimeout,
                    markAutoRefresh: true)
                .ConfigureAwait(false);

            if (result.Updated)
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_isOpen && !_isClosing)
                        Refresh();
                });
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("port-profiles", $"浮层后台同步云端配置档异常：{error.Message}");
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _flyoutCloudRefreshInFlight, 0);
        }
    }

    private static bool IsFlyoutOptionModified(PortProfileOption option, string effectiveValue)
    {
        string def = option.Nullable ? string.Empty : option.DefaultValue;
        if (LauncherPortProfiles.IsBooleanKind(option.Kind))
            return IsFlyoutTruthy(effectiveValue) != IsFlyoutTruthy(def);
        if (string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(effectiveValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(def.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
        {
            return Math.Abs(a - b) >= 1e-9;
        }
        return !string.Equals(effectiveValue.Trim(), def.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveFlyoutPageGlyph(PortProfilePage page)
    {
        if (!string.IsNullOrWhiteSpace(page.IconGlyph) && page.IconGlyph != "\uE713")
            return page.IconGlyph;

        return page.Id.ToLowerInvariant() switch
        {
            "graphics" or "display" or "video" => "\uE7F4",
            "performance" or "fps" => "\uE945",
            "audio" or "sound" => "\uE767",
            "advanced" or "engine" => "\uE90F",
            "launch" or "general" or "basic" => "\uE713",
            _ => "\uE713",
        };
    }

    private void RebuildFlyoutProfileUi(PortLaunchProfile profile, IReadOnlyList<PortProfilePage> pages, string locale)
    {
        _flyoutProfileLoading = true;
        _flyoutBindings.Clear();
        _flyoutHeaderFocusStops.Clear();
        _flyoutFocusStops.Clear();
        _flyoutResultsHost = null;
        PortProfileRoot.Children.Clear();

        try
        {
            Brush textBrush = (Brush)Resources["FpTextBrush"];
            Brush mutedBrush = (Brush)Resources["FpMutedBrush"];
            Brush accentBrush = (Brush)Resources["FpAccentBrush"];
            Brush accentStrongBrush = (Brush)Resources["FpAccentStrongBrush"];
            Brush accentSoftBrush = (Brush)Resources["FpAccentSoftBrush"];
            Brush onAccentSoftBrush = (Brush)Resources["FpOnAccentSoftBrush"];
            Brush lineBrush = (Brush)Resources["FpLineBrush"];
            var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeFlyoutRepo);

            // 1) 顶栏专项配置徽章卡（底色为 AccentSoft，文字使用 OnAccentSoft 保证浅色柔色与高对比度均清晰可读）
            string badgeText = profile.Badge(locale);
            string descText = profile.Description(locale);
            if (badgeText.Length > 0 || descText.Length > 0)
            {
                var headerBox = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = lineBrush,
                    Background = accentSoftBrush,
                    Padding = new Thickness(12, 9, 12, 9),
                };
                var headerStack = new StackPanel { Spacing = 3 };
                if (badgeText.Length > 0)
                {
                    headerStack.Children.Add(new TextBlock
                    {
                        Text = badgeText,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = onAccentSoftBrush,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
                if (descText.Length > 0)
                {
                    headerStack.Children.Add(new TextBlock
                    {
                        Text = descText,
                        FontSize = 11,
                        Foreground = onAccentSoftBrush,
                        Opacity = 0.85,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
                headerBox.Child = headerStack;
                PortProfileRoot.Children.Add(headerBox);
            }

            // 2) 子页面系统分段导航（参考设置一级页面的自适应分段栏，带图标 + 标题 + 修改数徽章）
            if (pages.Count > 1)
            {
                int colsPerRow = pages.Count <= 3 ? pages.Count : (pages.Count == 4 ? 2 : 3);
                var navBorder = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = lineBrush,
                    Padding = new Thickness(4),
                };
                var navRows = new StackPanel { Spacing = 4 };
                for (int offset = 0; offset < pages.Count; offset += colsPerRow)
                {
                    int rowCount = Math.Min(colsPerRow, pages.Count - offset);
                    var rowGrid = new Grid { ColumnSpacing = 4 };
                    for (int c = 0; c < rowCount; c++)
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    for (int c = 0; c < rowCount; c++)
                    {
                        PortProfilePage page = pages[offset + c];
                        bool selected = string.Equals(page.Id, _activeFlyoutPageId, StringComparison.OrdinalIgnoreCase);
                        int modCount = CountModifiedInPage(profile, page, stored);

                        var contentPanel = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 5,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        contentPanel.Children.Add(new FontIcon
                        {
                            Glyph = ResolveFlyoutPageGlyph(page),
                            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                            FontSize = 12,
                            Foreground = selected ? onAccentSoftBrush : mutedBrush,
                        });
                        contentPanel.Children.Add(new TextBlock
                        {
                            Text = page.Title(locale),
                            FontSize = 12,
                            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = selected ? onAccentSoftBrush : textBrush,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });
                        if (modCount > 0)
                        {
                            contentPanel.Children.Add(new Border
                            {
                                CornerRadius = new CornerRadius(8),
                                Padding = new Thickness(5, 0, 5, 0),
                                Background = accentBrush,
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = new TextBlock
                                {
                                    Text = modCount.ToString(CultureInfo.InvariantCulture),
                                    FontSize = 10,
                                    FontWeight = FontWeights.SemiBold,
                                    Foreground = (Brush)Resources["FpControlOnAccent"],
                                },
                            });
                        }

                        var tabBtn = new Button
                        {
                            Content = contentPanel,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            MinHeight = 32,
                            Padding = new Thickness(8, 4, 8, 4),
                            CornerRadius = new CornerRadius(6),
                            BorderThickness = new Thickness(selected ? 1 : 0),
                            BorderBrush = selected ? accentStrongBrush : new SolidColorBrush(Colors.Transparent),
                            Background = selected ? accentSoftBrush : new SolidColorBrush(Colors.Transparent),
                        };
                        AutomationProperties.SetName(tabBtn, page.Title(locale));
                        string targetPageId = page.Id;
                        tabBtn.Click += (_, _) =>
                        {
                            if (!IsCurrentFlyoutProfile(profile) || !_flyoutHeaderFocusStops.Contains(tabBtn)
                                || string.Equals(_activeFlyoutPageId, targetPageId, StringComparison.OrdinalIgnoreCase))
                                return;
                            SoundRequested?.Invoke(this, "selected");
                            _activeFlyoutPageId = targetPageId;
                            _flyoutSearchQuery = string.Empty;
                            _flyoutModifiedOnly = false;
                            RebuildFlyoutProfileUi(profile, pages, FlyoutLocale());
                        };
                        Grid.SetColumn(tabBtn, c);
                        rowGrid.Children.Add(tabBtn);
                        _flyoutHeaderFocusStops.Add(tabBtn);
                    }
                    navRows.Children.Add(rowGrid);
                }
                navBorder.Child = navRows;
                PortProfileRoot.Children.Add(navBorder);
            }

            PortProfilePage? activePage = pages.FirstOrDefault(p =>
                string.Equals(p.Id, _activeFlyoutPageId, StringComparison.OrdinalIgnoreCase)) ?? pages.FirstOrDefault();

            if (activePage is not null)
            {
                // 3) 可搜索高级页：搜索框与「仅已改」按钮常驻，筛选时仅重建下方结果区，避免按键失焦或打断输入法
                if (activePage.Searchable)
                {
                    var searchRow = new Grid { ColumnSpacing = 8 };
                    searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var searchBox = new TextBox
                    {
                        Text = _flyoutSearchQuery,
                        PlaceholderText = "筛选参数名称或键名…",
                        FontSize = 12,
                    };
                    AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);
                    searchBox.TextChanged += (_, _) =>
                    {
                        if (!IsCurrentFlyoutProfile(profile) || !_flyoutHeaderFocusStops.Contains(searchBox))
                            return;
                        _flyoutSearchQuery = searchBox.Text;
                        RebuildFlyoutResults(profile, activePage, FlyoutLocale());
                    };
                    Grid.SetColumn(searchBox, 0);
                    searchRow.Children.Add(searchBox);
                    _flyoutHeaderFocusStops.Add(searchBox);

                    var modFilterBtn = new Button
                    {
                        FontSize = 11.5,
                        Padding = new Thickness(9, 5, 9, 5),
                        CornerRadius = new CornerRadius(5),
                        BorderThickness = new Thickness(1),
                    };
                    void SyncModFilterVisual()
                    {
                        modFilterBtn.Content = _flyoutModifiedOnly ? "仅已改 ✓" : "仅已改";
                        modFilterBtn.BorderBrush = _flyoutModifiedOnly ? accentStrongBrush : lineBrush;
                        modFilterBtn.Background = _flyoutModifiedOnly ? accentSoftBrush : new SolidColorBrush(Colors.Transparent);
                        modFilterBtn.Foreground = _flyoutModifiedOnly ? onAccentSoftBrush : textBrush;
                        AutomationProperties.SetName(modFilterBtn, _flyoutModifiedOnly ? "仅已改 已开启" : "仅已改");
                    }
                    SyncModFilterVisual();
                    modFilterBtn.Click += (_, _) =>
                    {
                        if (!IsCurrentFlyoutProfile(profile) || !_flyoutHeaderFocusStops.Contains(modFilterBtn))
                            return;
                        SoundRequested?.Invoke(this, "toggle");
                        _flyoutModifiedOnly = !_flyoutModifiedOnly;
                        SyncModFilterVisual();
                        RebuildFlyoutResults(profile, activePage, FlyoutLocale());
                    };
                    Grid.SetColumn(modFilterBtn, 1);
                    searchRow.Children.Add(modFilterBtn);
                    _flyoutHeaderFocusStops.Add(modFilterBtn);
                    PortProfileRoot.Children.Add(searchRow);
                }

                // 4) 分区结果容器：搜索与筛选只刷新此容器
                _flyoutResultsHost = new StackPanel { Spacing = 12 };
                PortProfileRoot.Children.Add(_flyoutResultsHost);
                RebuildFlyoutResults(profile, activePage, locale);
            }
            else
            {
                _flyoutFocusStops.AddRange(_flyoutHeaderFocusStops);
            }

            if (profile.Pages.Count > pages.Count)
            {
                PortProfileRoot.Children.Add(new TextBlock
                {
                    Text = "键位映射可在「设置 → 启动参数」中完整配置。",
                    FontSize = 11,
                    Foreground = mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 2, 2, 0),
                });
            }
        }
        finally
        {
            _flyoutProfileLoading = false;
        }
    }

    private void RebuildFlyoutResults(PortLaunchProfile profile, PortProfilePage activePage, string locale)
    {
        if (_flyoutResultsHost is null)
            return;

        bool wasLoading = _flyoutProfileLoading;
        _flyoutProfileLoading = true;
        _flyoutBindings.Clear();
        _flyoutFocusStops.Clear();
        _flyoutFocusStops.AddRange(_flyoutHeaderFocusStops);
        _flyoutResultsHost.Children.Clear();

        try
        {
            Brush mutedBrush = (Brush)Resources["FpMutedBrush"];
            Brush accentStrongBrush = (Brush)Resources["FpAccentStrongBrush"];
            Brush lineBrush = (Brush)Resources["FpLineBrush"];
            var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeFlyoutRepo);
            string query = _flyoutSearchQuery.Trim();

            int renderedCards = 0;
            foreach (PortProfileSection section in activePage.Sections)
            {
                var options = section.Options
                    .Where(o => !string.Equals(o.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                    .Where(o =>
                    {
                        if (!activePage.Searchable)
                            return true;
                        if (_flyoutModifiedOnly)
                        {
                            string cur = LauncherPortProfiles.ResolveEffectiveValue(profile, o, stored, _flyoutSettingsIni, _flyoutControlsIni);
                            if (!IsFlyoutOptionModified(o, cur))
                                return false;
                        }
                        if (query.Length == 0)
                            return true;
                        return o.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || o.Label(locale).Contains(query, StringComparison.OrdinalIgnoreCase)
                            || (VodkaAspectEditor.Supports(profile, o)
                                && VodkaAspectEditor.Label(locale).Contains(query, StringComparison.OrdinalIgnoreCase))
                            || o.Description(locale).Contains(query, StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();
                if (options.Count == 0)
                    continue;

                var card = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = lineBrush,
                    Padding = new Thickness(14, 12, 14, 12),
                };
                var cardStack = new StackPanel { Spacing = 11 };

                string sectionTitle = section.Title(locale);
                string sectionDesc = section.Description(locale);
                if (sectionTitle.Length > 0 || sectionDesc.Length > 0)
                {
                    var titleStack = new StackPanel { Spacing = 2 };
                    if (sectionTitle.Length > 0)
                    {
                        titleStack.Children.Add(new TextBlock
                        {
                            Text = sectionTitle,
                            FontSize = 12.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = accentStrongBrush,
                            TextWrapping = TextWrapping.Wrap,
                        });
                    }
                    if (sectionDesc.Length > 0)
                    {
                        titleStack.Children.Add(new TextBlock
                        {
                            Text = sectionDesc,
                            FontSize = 11,
                            Foreground = mutedBrush,
                            TextWrapping = TextWrapping.Wrap,
                        });
                    }
                    cardStack.Children.Add(titleStack);
                }

                for (int idx = 0; idx < options.Count; idx++)
                {
                    if (idx > 0 || sectionTitle.Length > 0)
                    {
                        cardStack.Children.Add(new Border
                        {
                            Height = 1,
                            Background = lineBrush,
                            Opacity = 0.55,
                        });
                    }
                    PortProfileOption option = options[idx];
                    string currentValue = LauncherPortProfiles.ResolveEffectiveValue(
                        profile, option, stored, _flyoutSettingsIni, _flyoutControlsIni);
                    cardStack.Children.Add(BuildFlyoutOptionRow(profile, option, currentValue, locale));
                }

                card.Child = cardStack;
                _flyoutResultsHost.Children.Add(card);
                renderedCards++;
            }

            if (renderedCards == 0 && activePage.Searchable)
            {
                _flyoutResultsHost.Children.Add(new TextBlock
                {
                    Text = "没有匹配的参数项。",
                    FontSize = 12,
                    Foreground = mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 12, 0, 12),
                });
            }

            RefreshFlyoutDependsOn(profile);
        }
        finally
        {
            _flyoutProfileLoading = wasLoading;
        }
    }

    private FrameworkElement BuildFlyoutOptionRow(PortLaunchProfile profile, PortProfileOption option, string currentValue, string locale)
    {
        Style labelStyle = (Style)Resources["FpLabelStyle"];
        Style hintStyle = (Style)Resources["FpHintStyle"];
        Style comboStyle = (Style)Resources["FpComboStyle"];
        Brush accentBrush = (Brush)Resources["FpAccentStrongBrush"];
        Brush mutedBrush = (Brush)Resources["FpMutedBrush"];

        string label = option.Label(locale);
        bool vodkaConsole = VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, option);
        if (vodkaConsole)
            currentValue = VodkaConsolePreset.DisplayValue(currentValue, _flyoutSettingsIni);
        string desc = vodkaConsole ? VodkaConsolePreset.Hint(locale) : option.Description(locale);
        string kind = option.Kind.ToLowerInvariant();
        bool modified = IsFlyoutOptionModified(option, currentValue);

        var modifiedDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = modified ? Visibility.Visible : Visibility.Collapsed,
        };
        var resetBtn = new Button
        {
            Content = new FontIcon
            {
                Glyph = "\uE777",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11,
                Foreground = mutedBrush,
            },
            Padding = new Thickness(4),
            MinWidth = 0,
            MinHeight = 0,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Visibility = modified ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(resetBtn, "恢复默认");
        AutomationProperties.SetName(resetBtn, $"{label} 恢复默认");

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(new TextBlock { Text = label, Style = labelStyle });
        titleRow.Children.Add(modifiedDot);
        titleRow.Children.Add(resetBtn);

        if (kind == "toggle")
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Spacing = 3 };
            textStack.Children.Add(titleRow);
            if (desc.Length > 0)
                textStack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });
            grid.Children.Add(textStack);

            var toggle = new ToggleSwitch
            {
                MinWidth = 0,
                OnContent = string.Empty,
                OffContent = string.Empty,
                VerticalAlignment = VerticalAlignment.Center,
                IsOn = IsFlyoutTruthy(currentValue),
            };
            AutomationProperties.SetName(toggle, label);
            toggle.GotFocus += FocusStop_GotFocus;
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);

            var entry = new FlyoutOptionEntry
            {
                Option = option,
                InputControl = toggle,
                ModifiedDot = modifiedDot,
                ResetButton = resetBtn,
                SyncControl = val => toggle.IsOn = IsFlyoutTruthy(val),
            };
            toggle.Toggled += (_, _) =>
            {
                if (_flyoutProfileLoading)
                    return;
                SoundRequested?.Invoke(this, "toggle");
                CommitFlyoutOptionValue(profile, entry, FormatFlyoutToggleValue(option, toggle.IsOn));
            };
            resetBtn.Click += (_, _) => ResetFlyoutOption(profile, entry);
            _flyoutBindings.Add(entry);
            _flyoutFocusStops.Add(toggle);
            return grid;
        }

        if (kind == "checkbox")
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Spacing = 3 };
            textStack.Children.Add(titleRow);
            if (desc.Length > 0)
                textStack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });
            grid.Children.Add(textStack);

            var checkBox = new CheckBox
            {
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = IsFlyoutTruthy(currentValue),
            };
            AutomationProperties.SetName(checkBox, label);
            checkBox.GotFocus += FocusStop_GotFocus;
            Grid.SetColumn(checkBox, 1);
            grid.Children.Add(checkBox);

            var entry = new FlyoutOptionEntry
            {
                Option = option,
                InputControl = checkBox,
                ModifiedDot = modifiedDot,
                ResetButton = resetBtn,
                SyncControl = val => checkBox.IsChecked = IsFlyoutTruthy(val),
            };
            checkBox.Click += (_, _) =>
            {
                if (_flyoutProfileLoading)
                    return;
                SoundRequested?.Invoke(this, "toggle");
                CommitFlyoutOptionValue(profile, entry, FormatFlyoutToggleValue(option, checkBox.IsChecked == true));
            };
            resetBtn.Click += (_, _) => ResetFlyoutOption(profile, entry);
            _flyoutBindings.Add(entry);
            _flyoutFocusStops.Add(checkBox);
            return grid;
        }

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(titleRow);

        if (kind == "radio" && option.Choices.Count > 0)
        {
            bool horizontal = string.Equals(option.Layout, "horizontal", StringComparison.OrdinalIgnoreCase)
                || (option.Layout.Length == 0 && option.Choices.Count <= 3
                    && option.Choices.All(c => c.Label(locale).Length <= 16));
            var radios = new RadioButtons
            {
                MaxColumns = horizontal ? Math.Max(1, option.Choices.Count) : 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(radios, label);
            radios.GotFocus += FocusStop_GotFocus;
            Brush textBrush = (Brush)Resources["FpTextBrush"];
            int selectedIndex = 0;
            for (int i = 0; i < option.Choices.Count; i++)
            {
                PortProfileChoice choice = option.Choices[i];
                radios.Items.Add(new RadioButton
                {
                    Content = choice.Label(locale),
                    Tag = choice.Value,
                    Foreground = textBrush,
                    FontSize = 12.5,
                    MinWidth = 0,
                });
                if (string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = i;
            }
            radios.SelectedIndex = selectedIndex;
            stack.Children.Add(radios);
            if (desc.Length > 0)
                stack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });

            var entry = new FlyoutOptionEntry
            {
                Option = option,
                InputControl = radios,
                ModifiedDot = modifiedDot,
                ResetButton = resetBtn,
                SyncControl = val =>
                {
                    for (int i = 0; i < radios.Items.Count; i++)
                    {
                        if (radios.Items[i] is RadioButton { Tag: string tag }
                            && string.Equals(tag, val, StringComparison.OrdinalIgnoreCase))
                        {
                            radios.SelectedIndex = i;
                            return;
                        }
                    }
                    if (radios.Items.Count > 0)
                        radios.SelectedIndex = 0;
                },
            };
            radios.SelectionChanged += (_, _) =>
            {
                if (_flyoutProfileLoading)
                    return;
                if (radios.SelectedItem is RadioButton { Tag: string selected })
                {
                    SoundRequested?.Invoke(this, "select");
                    CommitFlyoutOptionValue(profile, entry, selected);
                }
            };
            resetBtn.Click += (_, _) => ResetFlyoutOption(profile, entry);
            _flyoutBindings.Add(entry);
            _flyoutFocusStops.Add(radios);
            return stack;
        }

        if (kind == "number")
        {
            var numberBox = new NumberBox
            {
                // Inline steppers scroll and clip with the field, including inside a scaled flyout.
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = option.Placeholder(locale),
            };
            if (option.Min is { } min) numberBox.Minimum = min;
            if (option.Max is { } max) numberBox.Maximum = max;
            if (option.Step is { } step && step > 0) numberBox.SmallChange = step;
            numberBox.Value = double.TryParse(currentValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                && double.IsFinite(parsed)
                ? parsed
                : double.NaN;
            AutomationProperties.SetName(numberBox, label);
            numberBox.GotFocus += FocusStop_GotFocus;
            stack.Children.Add(numberBox);
            if (desc.Length > 0)
                stack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });

            var numEntry = new FlyoutOptionEntry
            {
                Option = option,
                InputControl = numberBox,
                ModifiedDot = modifiedDot,
                ResetButton = resetBtn,
                SyncControl = val => numberBox.Value =
                    double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
                        ? v
                        : double.NaN,
            };
            numberBox.ValueChanged += (_, args) =>
            {
                if (_flyoutProfileLoading)
                    return;
                if (double.IsNaN(args.NewValue))
                {
                    if (option.Nullable)
                        CommitFlyoutOptionValue(profile, numEntry, string.Empty);
                    return;
                }
                double clamped = args.NewValue;
                if (option.Min is { } lo) clamped = Math.Max(lo, clamped);
                if (option.Max is { } hi) clamped = Math.Min(hi, clamped);
                string formatted = option.Step is { } s && s > 0 && s < 1
                    ? clamped.ToString("0.####", CultureInfo.InvariantCulture)
                    : (Math.Abs(clamped - Math.Round(clamped)) < 1e-6
                        ? ((long)Math.Round(clamped)).ToString(CultureInfo.InvariantCulture)
                        : clamped.ToString("0.####", CultureInfo.InvariantCulture));
                CommitFlyoutOptionValue(profile, numEntry, formatted);
            };
            resetBtn.Click += (_, _) => ResetFlyoutOption(profile, numEntry);
            _flyoutBindings.Add(numEntry);
            _flyoutFocusStops.Add(numberBox);
            return stack;
        }

        if (kind == "select" && option.Choices.Count > 0)
        {
            var combo = new ComboBox { Style = comboStyle };
            AutomationProperties.SetName(combo, label);
            combo.GotFocus += FocusStop_GotFocus;
            int selectedIndex = 0;
            var choices = vodkaConsole ? VodkaConsolePreset.Choices(option) : option.Choices;
            for (int i = 0; i < choices.Count; i++)
            {
                PortProfileChoice choice = choices[i];
                combo.Items.Add(new ComboBoxItem { Content = choice.Label(locale), Tag = choice.Value });
                if (string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = i;
            }
            combo.SelectedIndex = selectedIndex;
            if (VodkaAspectEditor.Supports(profile, option))
            {
                AutomationProperties.SetAutomationId(combo, "PortOption_resolution");
                ComboBox aspect = VodkaAspectEditor.Attach(combo, _activeFlyoutRepo, locale);
                aspect.Style = comboStyle;
                aspect.GotFocus += FocusStop_GotFocus;
                stack.Children.Insert(0, new TextBlock { Text = VodkaAspectEditor.Label(locale), Style = labelStyle });
                stack.Children.Insert(1, aspect);
                _flyoutFocusStops.Add(aspect);
            }
            stack.Children.Add(combo);
            if (desc.Length > 0)
                stack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });

            var entry = new FlyoutOptionEntry
            {
                Option = option,
                InputControl = combo,
                ModifiedDot = modifiedDot,
                ResetButton = resetBtn,
                SyncControl = val => SelectByValue(combo, val),
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (_flyoutProfileLoading)
                    return;
                string selected = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? option.DefaultValue;
                CommitFlyoutOptionValue(profile, entry, selected);
            };
            resetBtn.Click += (_, _) => ResetFlyoutOption(profile, entry);
            _flyoutBindings.Add(entry);
            _flyoutFocusStops.Add(combo);
            return stack;
        }

        var box = new TextBox
        {
            Text = currentValue,
            PlaceholderText = option.Placeholder(locale),
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(box, label);
        box.GotFocus += FocusStop_GotFocus;
        stack.Children.Add(box);
        if (desc.Length > 0)
            stack.Children.Add(new TextBlock { Text = desc, Style = hintStyle });

        var textEntry = new FlyoutOptionEntry
        {
            Option = option,
            InputControl = box,
            ModifiedDot = modifiedDot,
            ResetButton = resetBtn,
            SyncControl = val => box.Text = val,
        };
        box.LostFocus += (_, _) =>
        {
            if (_flyoutProfileLoading)
                return;
            CommitFlyoutOptionValue(profile, textEntry, box.Text.Trim());
        };
        resetBtn.Click += (_, _) => ResetFlyoutOption(profile, textEntry);
        _flyoutBindings.Add(textEntry);
        _flyoutFocusStops.Add(box);
        return stack;
    }

    private void ResetFlyoutOption(PortLaunchProfile profile, FlyoutOptionEntry entry)
    {
        if (!IsCurrentFlyoutProfile(profile) || !_flyoutBindings.Contains(entry))
            return;
        SoundRequested?.Invoke(this, "selected");
        string def = entry.Option.Nullable ? string.Empty : entry.Option.DefaultValue;
        CommitFlyoutOptionValue(profile, entry, def);
    }

    private static bool IsFlyoutTruthy(string value) =>
        value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    private static string FormatFlyoutToggleValue(PortProfileOption option, bool isOn)
    {
        if (option.Target is "ini" or "controls-ini")
        {
            string def = option.DefaultValue.Trim();
            if (def is "0" or "1")
                return isOn ? "1" : "0";
            if (def.Equals("on", StringComparison.OrdinalIgnoreCase) || def.Equals("off", StringComparison.OrdinalIgnoreCase))
                return isOn ? "on" : "off";
            return isOn ? "true" : "false";
        }
        return isOn ? "true" : "false";
    }

    private bool IsCurrentFlyoutProfile(PortLaunchProfile profile) =>
        _isOpen && !_isClosing && !_flyoutProfileLoading && ReferenceEquals(profile, _activeFlyoutProfile)
        && string.Equals(_activeFlyoutRepo, LauncherRuntime.Settings.Ui.SelectedRepo, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_activeFlyoutVersion, LauncherRuntime.Settings.Ui.SelectedVersion, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_activeFlyoutInstallDir, FlyoutInstallDir(_activeFlyoutRepo), StringComparison.OrdinalIgnoreCase);

    private void CommitFlyoutOptionValue(PortLaunchProfile profile, FlyoutOptionEntry entry, string newValue)
    {
        // LostFocus / SelectionChanged can arrive after a search, palette or catalog rebuild.
        if (!IsCurrentFlyoutProfile(profile) || !_flyoutBindings.Contains(entry))
            return;
        PortProfileOption option = entry.Option;
        string target = option.Target.ToLowerInvariant();
        var settings = LauncherRuntime.Settings;
        bool vodkaConsole = VodkaConsolePreset.Supports(_activeFlyoutRepo, profile, option);
        string Effective()
        {
            string value = LauncherPortProfiles.ResolveEffectiveValue(profile, option,
                settings.PortProfileValuesFor(_activeFlyoutRepo), _flyoutSettingsIni, _flyoutControlsIni);
            return vodkaConsole ? VodkaConsolePreset.DisplayValue(value, _flyoutSettingsIni) : value;
        }
        if (string.Equals(newValue, Effective(), StringComparison.Ordinal))
            return;

        string error;
        bool saved;
        if (vodkaConsole)
        {
            saved = VodkaConsoleEditor.TrySave(_activeFlyoutRepo, profile, option, newValue,
                _activeFlyoutInstallDir, ref _flyoutSettingsIni, out error);
        }
        else if (target is "ini" or "controls-ini")
        {
            saved = FlyoutIniEdit.TrySave(profile, option, newValue, _activeFlyoutInstallDir,
                ref _flyoutSettingsIni, ref _flyoutControlsIni, out error);
        }
        else
        {
            settings.PortProfileValuesFor(_activeFlyoutRepo).TryGetValue(option.Key, out string? previous);
            bool isDefault = LauncherPortProfiles.IsBooleanKind(option.Kind)
                ? IsFlyoutTruthy(newValue) == IsFlyoutTruthy(option.DefaultValue)
                : string.Equals(newValue, option.DefaultValue, StringComparison.OrdinalIgnoreCase)
                  || (option.Nullable && string.IsNullOrWhiteSpace(newValue));
            settings.SetPortProfileValue(_activeFlyoutRepo, option.Key, isDefault ? null : newValue);
            saved = LauncherSettingsStore.Save(settings);
            error = System.IO.Path.GetFileName(LauncherPaths.SettingsFile);
            if (!saved)
                settings.SetPortProfileValue(_activeFlyoutRepo, option.Key, previous);

            if (saved && target == "sidecar-ini")
            {
                var installed = LauncherRuntime.InstalledFor(_activeFlyoutRepo);
                if (installed is not null)
                {
                    LauncherPortProfiles.SyncSidecars(profile, settings.PortProfileValuesFor(_activeFlyoutRepo),
                        installed.PortDir, LauncherPaths.DataDir, settings.GameDir);
                }
            }
        }

        _flyoutProfileLoading = true;
        try
        {
            string actual = Effective();
            entry.SyncControl(actual);
            bool modified = IsFlyoutOptionModified(option, actual);
            if (entry.ModifiedDot is not null)
                entry.ModifiedDot.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
            if (entry.ResetButton is not null)
                entry.ResetButton.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
            RefreshFlyoutDependsOn(profile);
            // LostFocus can fail just before the Apply click. Keep the error visible
            // until a successful edit; Close, Back and Esc remain available.
            ApplyButton.IsEnabled = saved;
            ApplyButton.Opacity = saved ? 1 : 0.5;
            ApplyHint.Text = saved ? Text("paramsFlyoutApplyHint")
                : string.Format(CultureInfo.CurrentCulture, Text("portProfileSaveFailedFormat"), error);
        }
        finally { _flyoutProfileLoading = false; }
        if (saved)
            ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFlyoutDependsOn(PortLaunchProfile profile)
    {
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeFlyoutRepo);
        string Lookup(string key)
        {
            PortProfileOption? opt = profile.FindOption(key);
            if (opt is null)
                return stored.TryGetValue(key, out string? raw) ? raw : string.Empty;
            return LauncherPortProfiles.ResolveEffectiveValue(profile, opt, stored, _flyoutSettingsIni, _flyoutControlsIni);
        }

        foreach (FlyoutOptionEntry entry in _flyoutBindings)
        {
            if (entry.Option.DependsOn is null)
                continue;
            bool enabled = LauncherPortProfiles.EvaluateCondition(entry.Option.DependsOn, Lookup);
            if (entry.InputControl is Control ctrl)
                ctrl.IsEnabled = enabled;
        }
    }

    private Control[] BuildProfileFocusStops()
    {
        var stops = new List<Control> { CloseButton };
        stops.AddRange(_flyoutFocusStops);
        stops.Add(ApplyButton);
        return [.. stops];
    }
}
