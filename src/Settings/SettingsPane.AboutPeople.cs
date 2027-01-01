using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

namespace LauncherVI;

/// <summary>
/// 关于页的品牌信息文案、快捷外部链接，以及「创作者 / 贡献者」板块：
/// 名单来自 GitHub contributors，头像与资料名取各账号资料。
/// 名单由 <see cref="LauncherContributors"/> 按天缓存，这里负责渲染与响应式重排，每次运行只拉一次。
/// </summary>
public sealed partial class SettingsPane
{
    private bool _aboutPeopleStarted;
    private IReadOnlyList<LauncherContributor>? _aboutPeople;
    private const int CreatorSize = 48, ContributorSize = 32;
    private (int Creator, int Contributor) _avatarSizes = (128, 128);
    private readonly Dictionary<string, PersonPicture> _aboutPictures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Pixels, BitmapImage Image)> _aboutAvatars = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _aboutAvatarLoad;
    private readonly List<Button> _aboutPeopleButtons = [];
    private int _lastCreatorCols;
    private int _lastContributorCols;
    private double _lastRenderedHostWidth;
    private bool _hasIncompletePeopleRow;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _aboutCopyResetTimer;

    private string AboutLoc(string key, string fallback)
    {
        string value = _text(key);
        return string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    internal static void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            LauncherLog.Write("about", $"打开外部链接失败（{uri.AbsoluteUri}）：{error.Message}");
        }
    }

    private void AboutExternalLink_Click(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: string url })
            OpenExternalUrl(url);
    }

    private void UpdateAboutStaticMetadata()
    {
        if (AboutBuildValue is null)
            return;

        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        AboutBuildValue.Text = $"Windows {arch}";
    }

    private void ApplyAboutLocalization()
    {
        AboutVersionLabel.Text = _text("aboutVersion");
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
        AboutChannelValue.Text = AboutChannelText(LauncherBuildInfo.DisplayVersion);
        AboutTaglineText.Text = AboutLoc("aboutTagline", "专为 GTA VI PC 移植社区打造的现代化启动器");
        AboutLinkWebsiteText.Text = AboutLoc("aboutLinkWebsite", "官网");
        AboutLinkChangelogText.Text = AboutLoc("aboutLinkChangelog", "更新日志");
        AboutLicenseLabel.Text = AboutLoc("aboutLicenseLabel", "开源协议");
        AboutStackLabel.Text = AboutLoc("aboutStackLabel", "技术框架");
        AboutBuildLabel.Text = AboutLoc("aboutBuildLabel", "运行环境");
        AboutFooterNote.Text = AboutLoc("aboutFooterNote", "由社区开源共建 · 本项目为非官方工具，与 Rockstar Games 无关联");
        AboutCopyInfoText.Text = AboutLoc("aboutCopyInfo", "复制版本信息");
        UpdateAboutStaticMetadata();

        AutomationProperties.SetName(AboutLinkWebsiteButton, AboutLinkWebsiteText.Text);
        AutomationProperties.SetName(AboutLinkGitHubButton, "GitHub");
        AutomationProperties.SetName(AboutLinkGtaHubButton, "gtahub");
        AutomationProperties.SetName(AboutLinkChangelogButton, AboutLinkChangelogText.Text);
        AutomationProperties.SetName(AboutCopyInfoButton, AboutCopyInfoText.Text);

        RebuildAboutPeopleIfLoaded();
    }

    private void AboutCopyInfoButton_Click(object sender, RoutedEventArgs args)
    {
        string version = LauncherBuildInfo.DisplayVersion;
        string channel = AboutChannelText(version);
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string os = RuntimeInformation.OSDescription.Trim();
        string repo = _access.Current.Ui.SelectedRepo;
        string info = string.IsNullOrWhiteSpace(repo)
            ? $"Launcher VI {version} ({channel}) | Windows {arch} | {os}"
            : $"Launcher VI {version} ({channel}) | Windows {arch} | {os} | Repo: {repo}";

        try
        {
            var dp = new DataPackage();
            dp.SetText(info);
            Clipboard.SetContent(dp);
            NotificationSoundRequested?.Invoke(this, "selected");
            AboutCopyInfoText.Text = AboutLoc("aboutCopyInfoDone", "已复制");
            _aboutCopyResetTimer ??= CreateAboutCopyResetTimer();
            _aboutCopyResetTimer.Stop();
            _aboutCopyResetTimer.Start();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            LauncherLog.Write("about", $"复制版本信息失败：{error.Message}");
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateAboutCopyResetTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1600);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => AboutCopyInfoText.Text = AboutLoc("aboutCopyInfo", "复制版本信息");
        return timer;
    }

    private string AboutChannelText(string version)
    {
        int dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0 || dash == version.Length - 1)
            return AboutLoc("updateChannelStable", "正式版");
        string suffix = version[(dash + 1)..];
        int dot = suffix.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
            suffix = suffix[..dot];
        return string.Format(CultureInfo.CurrentCulture, AboutLoc("updateChannelPrereleaseFormat", "{0} · 预发布"), suffix);
    }

    private void UpdateAboutAndPortResponsiveLayout(double detailWidth)
    {
        if (AboutLinksGrid is not null && AboutHeroGrid is not null && AboutMetaGrid is not null)
        {
            bool narrow = detailWidth > 0 && detailWidth < 430;
            if (narrow)
            {
                AboutHeroRightCol.Width = new GridLength(0);
                Grid.SetRow(AboutVersionCluster, 1);
                Grid.SetColumn(AboutVersionCluster, 1);
                Grid.SetColumnSpan(AboutVersionCluster, 2);
                AboutVersionCluster.HorizontalAlignment = HorizontalAlignment.Left;
                AboutVersionRow.HorizontalAlignment = HorizontalAlignment.Left;
                AboutChannelBadge.HorizontalAlignment = HorizontalAlignment.Left;

                AboutLinkCol0.Width = new GridLength(1, GridUnitType.Star);
                AboutLinkCol1.Width = new GridLength(1, GridUnitType.Star);
                AboutLinkCol2.Width = new GridLength(0);
                AboutLinkCol3.Width = new GridLength(0);
                Grid.SetRow(AboutLinkWebsiteButton, 0); Grid.SetColumn(AboutLinkWebsiteButton, 0);
                Grid.SetRow(AboutLinkGitHubButton, 0); Grid.SetColumn(AboutLinkGitHubButton, 1);
                Grid.SetRow(AboutLinkGtaHubButton, 1); Grid.SetColumn(AboutLinkGtaHubButton, 0);
                Grid.SetRow(AboutLinkChangelogButton, 1); Grid.SetColumn(AboutLinkChangelogButton, 1);

                AboutMetaCol0.Width = new GridLength(1, GridUnitType.Star);
                AboutMetaCol1.Width = new GridLength(0);
                AboutMetaCol2.Width = new GridLength(0);
                Grid.SetRow(AboutMetaLicense, 0); Grid.SetColumn(AboutMetaLicense, 0); Grid.SetColumnSpan(AboutMetaLicense, 3);
                Grid.SetRow(AboutMetaStack, 1); Grid.SetColumn(AboutMetaStack, 0); Grid.SetColumnSpan(AboutMetaStack, 3);
                Grid.SetRow(AboutMetaBuild, 2); Grid.SetColumn(AboutMetaBuild, 0); Grid.SetColumnSpan(AboutMetaBuild, 3);
            }
            else
            {
                AboutHeroRightCol.Width = GridLength.Auto;
                Grid.SetRow(AboutVersionCluster, 0);
                Grid.SetColumn(AboutVersionCluster, 2);
                Grid.SetColumnSpan(AboutVersionCluster, 1);
                AboutVersionCluster.HorizontalAlignment = HorizontalAlignment.Right;
                AboutVersionRow.HorizontalAlignment = HorizontalAlignment.Right;
                AboutChannelBadge.HorizontalAlignment = HorizontalAlignment.Right;

                AboutLinkCol0.Width = GridLength.Auto;
                AboutLinkCol1.Width = GridLength.Auto;
                AboutLinkCol2.Width = GridLength.Auto;
                AboutLinkCol3.Width = GridLength.Auto;
                Grid.SetRow(AboutLinkWebsiteButton, 0); Grid.SetColumn(AboutLinkWebsiteButton, 0);
                Grid.SetRow(AboutLinkGitHubButton, 0); Grid.SetColumn(AboutLinkGitHubButton, 1);
                Grid.SetRow(AboutLinkGtaHubButton, 0); Grid.SetColumn(AboutLinkGtaHubButton, 2);
                Grid.SetRow(AboutLinkChangelogButton, 0); Grid.SetColumn(AboutLinkChangelogButton, 3);

                AboutMetaCol0.Width = new GridLength(1, GridUnitType.Star);
                AboutMetaCol1.Width = new GridLength(1, GridUnitType.Star);
                AboutMetaCol2.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(AboutMetaLicense, 0); Grid.SetColumn(AboutMetaLicense, 0); Grid.SetColumnSpan(AboutMetaLicense, 1);
                Grid.SetRow(AboutMetaStack, 0); Grid.SetColumn(AboutMetaStack, 1); Grid.SetColumnSpan(AboutMetaStack, 1);
                Grid.SetRow(AboutMetaBuild, 0); Grid.SetColumn(AboutMetaBuild, 2); Grid.SetColumnSpan(AboutMetaBuild, 1);
            }
        }

        if (PortUpdateListHeaderGrid is not null)
        {
            bool stackPortHeader = detailWidth > 0 && detailWidth < 420;
            PortUpdateListHeaderGrid.RowSpacing = stackPortHeader ? 6 : 0;
            if (stackPortHeader)
            {
                PortListCol0.Width = new GridLength(1, GridUnitType.Star);
                PortListCol1.Width = new GridLength(0);
                Grid.SetRow(PortUpdateActionsPanel, 1);
                Grid.SetColumn(PortUpdateActionsPanel, 0);
                Grid.SetColumnSpan(PortUpdateActionsPanel, 2);
                PortUpdateActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                PortListCol0.Width = new GridLength(1, GridUnitType.Star);
                PortListCol1.Width = GridLength.Auto;
                Grid.SetRow(PortUpdateActionsPanel, 0);
                Grid.SetColumn(PortUpdateActionsPanel, 1);
                Grid.SetColumnSpan(PortUpdateActionsPanel, 1);
                PortUpdateActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }
    }

    private Control[] AboutFocusStops()
    {
        if (_selectedIndex != Array.IndexOf(_categories, AboutButton))
            return [];

        return new Control[]
        {
            AboutLinkWebsiteButton, AboutLinkGitHubButton, AboutLinkGtaHubButton, AboutLinkChangelogButton,
        }
        .Concat(_aboutPeopleButtons)
        .Append(AboutCopyInfoButton)
        .Where(control => control.IsEnabled && control.Visibility == Visibility.Visible)
        .ToArray();
    }

    private Control? FindAboutHorizontalStop(Control focused, int direction)
    {
        Control[] links = [AboutLinkWebsiteButton, AboutLinkGitHubButton, AboutLinkGtaHubButton, AboutLinkChangelogButton];
        int linkIndex = Array.IndexOf(links, focused);
        if (linkIndex >= 0)
        {
            int next = linkIndex + direction;
            return next >= 0 && next < links.Length ? links[next] : null;
        }

        if (focused is Button personButton)
        {
            int personIndex = _aboutPeopleButtons.IndexOf(personButton);
            if (personIndex >= 0)
            {
                int next = personIndex + direction;
                return next >= 0 && next < _aboutPeopleButtons.Count ? _aboutPeopleButtons[next] : null;
            }
        }

        return null;
    }

    /// <summary>创作者卡片列数：每卡至少 ~152px，宽屏 5 列刚好一行对称摆完 5 位主创。</summary>
    private int AboutCreatorColumns(double fallbackWidth)
    {
        double width = AboutPeopleHost.ActualWidth > 0 ? AboutPeopleHost.ActualWidth : fallbackWidth;
        if (width <= 0)
            return 3;
        return Math.Clamp((int)((width + 10) / 160), 2, 5);
    }

    /// <summary>贡献者胶囊列数：每卡至少 ~180px，保证较长 @handle 完整显示而不被边框硬截断。</summary>
    private int AboutContributorColumns(double fallbackWidth, int count)
    {
        double width = AboutPeopleHost.ActualWidth > 0 ? AboutPeopleHost.ActualWidth : fallbackWidth;
        if (width <= 0)
            return 2;
        int cols = Math.Clamp((int)((width + 8) / 188), 2, 4);
        // 避免 4+2 的稀疏尾行：恰好 6 位贡献者且宽屏能排 4 列时，收成 3×2 更均衡。
        if (count == 6 && cols == 4)
            cols = 3;
        return cols;
    }

    /// <summary>关于页第一次显示时调用；重复调用不会重复拉取。</summary>
    internal void RefreshAboutPeople()
    {
        if (_aboutPeopleStarted)
        {
            if (_aboutAvatarLoad == null) RefreshAboutAvatars();
            return;
        }

        _aboutPeopleStarted = true;
        _ = LoadAboutPeopleAsync();
    }

    private void AboutPeopleHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_aboutPeople is not { Count: > 0 } people || args.NewSize.Width <= 0)
            return;

        int contributorsCount = people.Count(person => !person.IsCreator);
        int creatorCols = AboutCreatorColumns(args.NewSize.Width);
        int contributorCols = AboutContributorColumns(args.NewSize.Width, Math.Min(30, contributorsCount));
        bool colsChanged = creatorCols != _lastCreatorCols || contributorCols != _lastContributorCols;
        bool widthShifted = _hasIncompletePeopleRow && Math.Abs(args.NewSize.Width - _lastRenderedHostWidth) >= 24;
        if (!colsChanged && !widthShifted)
            return;

        RenderAboutPeople();
    }

    private void RebuildAboutPeopleIfLoaded()
    {
        if (_aboutPeople is { Count: > 0 })
            RenderAboutPeople();
    }

    private void ClearAboutPeopleHost()
    {
        foreach (Button button in _aboutPeopleButtons)
            _focusFrost.Detach(button);
        _aboutPeopleButtons.Clear();
        _aboutPictures.Clear();
        AboutPeopleHost.Children.Clear();
    }

    /// <summary>按列数建一张表：列等宽，行高自适应。</summary>
    private static Grid BuildPeopleGrid(int cols, int rows, double colSpacing, double rowSpacing)
    {
        var grid = new Grid { ColumnSpacing = colSpacing, RowSpacing = rowSpacing };
        for (int c = 0; c < Math.Max(1, cols); c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < Math.Max(1, rows); r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return grid;
    }

    /// <summary>
    /// 把一张卡片放进它那一行：满行按等宽列铺满；不满的尾行放进居中定宽网格，
    /// 每张卡片与上方满行保持完全一致的像素宽度，彻底避免参差不齐。
    /// </summary>
    private static void PlaceInRow(Grid grid, FrameworkElement card, int index, int cols, int total,
        double hostWidth, double colSpacing, double fallbackCardWidth)
    {
        int columns = Math.Max(1, cols);
        int row = index / columns;
        int inRow = Math.Min(columns, total - row * columns);
        int positionInRow = index % columns;

        if (inRow == columns)
        {
            Grid.SetRow(card, row);
            Grid.SetColumn(card, positionInRow);
            grid.Children.Add(card);
            return;
        }

        Grid? centered = grid.Children
            .OfType<Grid>()
            .FirstOrDefault(panel => Grid.GetRow(panel) == row);

        if (centered is null)
        {
            double itemWidth = hostWidth > 0
                ? Math.Max(130, (hostWidth - colSpacing * (columns - 1)) / columns)
                : fallbackCardWidth;
            centered = new Grid
            {
                ColumnSpacing = colSpacing,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            for (int c = 0; c < inRow; c++)
                centered.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(itemWidth, GridUnitType.Pixel) });
            centered.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(centered, row);
            Grid.SetColumnSpan(centered, columns);
            grid.Children.Add(centered);
        }

        Grid.SetRow(card, 0);
        Grid.SetColumn(card, positionInRow);
        centered.Children.Add(card);
    }

    private async Task LoadAboutPeopleAsync()
    {
        try
        {
            ShowAboutPeopleState(_text("aboutPeopleLoading"));
            var (people, _) = await LauncherContributors
                .LoadAsync(LauncherHttpAccess.Client, CancellationToken.None)
                .ConfigureAwait(true);

            if (people.Count == 0)
            {
                ShowAboutPeopleState(_text("aboutPeopleEmpty"));
                return;
            }

            _aboutPeople = people;
            RenderAboutPeople();
            RefreshAboutAvatars();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or OperationCanceledException or TaskCanceledException or KeyNotFoundException)
        {
            LauncherLog.Write("about", $"贡献者板块加载失败：{error.Message}");
            ShowAboutPeopleState(_text("aboutPeopleEmpty"));
        }
    }

    private void RenderAboutPeople()
    {
        if (_aboutPeople is not { Count: > 0 } people)
            return;

        ClearAboutPeopleHost();

        var creators = people.Where(person => person.IsCreator).ToList();
        var contributors = people.Where(person => !person.IsCreator).Take(30).ToList();
        double hostWidth = AboutPeopleHost.ActualWidth > 0 ? AboutPeopleHost.ActualWidth : 780;

        int creatorCols = AboutCreatorColumns(hostWidth);
        int contributorCols = AboutContributorColumns(hostWidth, contributors.Count);
        _lastCreatorCols = creatorCols;
        _lastContributorCols = contributorCols;
        _lastRenderedHostWidth = AboutPeopleHost.ActualWidth;
        _hasIncompletePeopleRow = (creators.Count > 0 && creators.Count % creatorCols != 0)
            || (contributors.Count > 0 && contributors.Count % contributorCols != 0);

        if (creators.Count > 0)
        {
            AboutPeopleHost.Children.Add(SectionHeading(_text("aboutCreatorsHeading"), creators.Count));
            var grid = BuildPeopleGrid(creatorCols, (creators.Count + creatorCols - 1) / creatorCols, 10, 10);
            for (int i = 0; i < creators.Count; i++)
            {
                Button card = BuildCreatorCard(creators[i]);
                PlaceInRow(grid, card, i, creatorCols, creators.Count, hostWidth, 10, 156);
            }
            AboutPeopleHost.Children.Add(grid);
        }

        AboutPeopleHost.Children.Add(SectionHeading(_text("aboutContributorsHeading"), contributors.Count));
        if (contributors.Count == 0)
        {
            AboutPeopleHost.Children.Add(new TextBlock
            {
                Text = _text("aboutContributorsEmpty"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = BrushOf("MutedBrush"),
            });
        }
        else
        {
            var grid = BuildPeopleGrid(contributorCols,
                (contributors.Count + contributorCols - 1) / contributorCols, 8, 8);
            for (int i = 0; i < contributors.Count; i++)
            {
                Button card = BuildContributorCard(contributors[i]);
                PlaceInRow(grid, card, i, contributorCols, contributors.Count, hostWidth, 8, 196);
            }
            AboutPeopleHost.Children.Add(grid);
        }

        LauncherCornerStyle.Sweep(AboutPeopleHost);
    }

    private void ShowAboutPeopleState(string text)
    {
        ClearAboutPeopleHost();
        AboutPeopleHost.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = BrushOf("MutedBrush"),
        });
    }

    private Style? PersonCardStyle()
    {
        if (AboutScrollViewer.Resources.TryGetValue("AboutPersonCardStyle", out object? local) && local is Style style)
            return style;
        return null;
    }

    /// <summary>
    /// 取调色板刷子。<c>TitleBrush</c>/<c>MutedBrush</c> 都定义在 <c>SettingsPane.xaml</c> 里，
    /// 所以必须先查本页 <see cref="FrameworkElement.Resources"/>；只查 App 级会取不到，
    /// 拿到透明兜底后文字就整块看不见了。
    /// </summary>
    private Brush BrushOf(string key)
    {
        if (Resources.TryGetValue(key, out object? value) && value is Brush brush)
            return brush;
        if (Application.Current.Resources.TryGetValue(key, out object? appValue) && appValue is Brush appBrush)
            return appBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private StackPanel SectionHeading(string text, int count)
    {
        var bar = new Border
        {
            Width = 3,
            Height = 14,
            CornerRadius = new CornerRadius(1.5),
            Background = BrushOf("AccentStrongBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var title = new TextBlock
        {
            Text = text,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TitleBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(2, 4, 0, 0),
        };
        header.Children.Add(bar);
        header.Children.Add(title);

        if (count > 0)
        {
            var badge = new Border
            {
                Background = BrushOf("AccentSoftBrush"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = count.ToString(CultureInfo.InvariantCulture),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("OnAccentSoftBrush"),
                },
            };
            header.Children.Add(badge);
        }

        return header;
    }

    internal void SetAboutAvatarScale(double pixelsPerDip)
    {
        var sizes = (ContributorAvatar.Pixels(CreatorSize, pixelsPerDip),
                     ContributorAvatar.Pixels(ContributorSize, pixelsPerDip));
        if (_avatarSizes == sizes) return;
        _avatarSizes = sizes;
        RefreshAboutAvatars();
    }

    private void CancelAboutAvatars()
    {
        var previous = _aboutAvatarLoad;
        _aboutAvatarLoad = null;
        previous?.Cancel();
    }

    private void RefreshAboutAvatars()
    {
        if (_aboutPeople is not { Count: > 0 } people || AboutScrollViewer.Visibility != Visibility.Visible ||
            _isClosing || !AboutPeopleHost.IsLoaded) return;
        CancelAboutAvatars();
        _aboutAvatarLoad = new CancellationTokenSource();
        _ = LoadAboutAvatarsAsync(people, _aboutAvatarLoad);
    }

    private async Task LoadAboutAvatarsAsync(IReadOnlyList<LauncherContributor> people, CancellationTokenSource load)
    {
        try
        {
            await Task.WhenAll(people.Where(person => _aboutPictures.ContainsKey(person.Login))
                .Select(person => LoadAvatarAsync(person, load.Token)));
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_aboutAvatarLoad, load)) _aboutAvatarLoad = null;
            load.Dispose();
        }
    }

    private async Task LoadAvatarAsync(LauncherContributor person, CancellationToken cancellation)
    {
        int pixels = person.IsCreator ? _avatarSizes.Creator : _avatarSizes.Contributor;
        if (_aboutAvatars.TryGetValue(person.Login, out var cached) && cached.Pixels == pixels) return;
        try
        {
            string path = await LauncherContributors.AvatarPathAsync(LauncherHttpAccess.Client, person, pixels, cancellation);
            if (cancellation.IsCancellationRequested || path.Length == 0 ||
                !_aboutPictures.TryGetValue(person.Login, out var picture)) return;
            var image = new BitmapImage
            {
                DecodePixelWidth = pixels, DecodePixelHeight = pixels, UriSource = new Uri(path)
            };
            _aboutAvatars[person.Login] = (pixels, image);
            picture.ProfilePicture = image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UriFormatException
            or ArgumentException or InvalidOperationException or COMException)
        {
            LauncherLog.Write("about", $"头像加载失败：{error.GetType().Name}");
        }
    }

    private PersonPicture CreateAvatar(LauncherContributor person)
    {
        var picture = new PersonPicture
        {
            Width = person.IsCreator ? CreatorSize : ContributorSize,
            Height = person.IsCreator ? CreatorSize : ContributorSize,
            DisplayName = person.DisplayName,
        };

        _aboutPictures[person.Login] = picture;
        if (_aboutAvatars.TryGetValue(person.Login, out var cached)) picture.ProfilePicture = cached.Image;

        return picture;
    }

    /// <summary>
    /// 创作者卡片：48px 头像光环 + 名字 + 始终对齐的 @login + 轻量主创角标；点击直达 GitHub 主页。
    /// </summary>
    private Button BuildCreatorCard(LauncherContributor person)
    {
        PersonPicture picture = CreateAvatar(person);
        var avatarRing = new Border
        {
            Width = 54,
            Height = 54,
            CornerRadius = new CornerRadius(27),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1.5),
            BorderBrush = BrushOf("AccentSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = picture,
        };
        // 圆形头像外环不受 Win10 直角扫树影响，与 PersonPicture 保持一致圆形。
        LauncherCornerStyle.Exclude(avatarRing);

        var nameText = new TextBlock
        {
            Text = person.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TitleBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var loginText = new TextBlock
        {
            Text = "@" + person.Login,
            FontSize = 12,
            Foreground = BrushOf("MutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var stack = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(avatarRing);
        stack.Children.Add(nameText);
        stack.Children.Add(loginText);

        string profileUrl = $"https://github.com/{Uri.EscapeDataString(person.Login)}";
        var card = new Button
        {
            Style = PersonCardStyle(),
            Padding = new Thickness(10, 14, 10, 12),
            Content = stack,
        };
        card.Click += (_, _) => OpenExternalUrl(profileUrl);
        ToolTipService.SetToolTip(card,
            string.Format(CultureInfo.CurrentCulture, AboutLoc("aboutOpenProfileFormat", "在 GitHub 查看 @{0}"), person.Login));
        AutomationProperties.SetAutomationId(card, "Creator_" + person.Login);
        AutomationProperties.SetName(card, $"{person.DisplayName} (@{person.Login})");

        _focusFrost.Attach(card);
        _aboutPeopleButtons.Add(card);
        return card;
    }

    /// <summary>
    /// 贡献者胶囊卡片：采用三列 Grid（头像 / 自适应名字区 / 弱化外链图标），
    /// 名字与 @login 均启用 CharacterEllipsis，彻底杜绝窄宽下硬裁切。
    /// </summary>
    private Button BuildContributorCard(LauncherContributor person)
    {
        PersonPicture picture = CreateAvatar(person);
        picture.VerticalAlignment = VerticalAlignment.Center;

        var names = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 0,
        };
        names.Children.Add(new TextBlock
        {
            Text = person.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TitleBrush"),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.Equals(person.DisplayName, person.Login, StringComparison.Ordinal))
        {
            names.Children.Add(new TextBlock
            {
                Text = "@" + person.Login,
                FontSize = 12,
                Foreground = BrushOf("MutedBrush"),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var externalIcon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Glyph = "\uE8A7",
            FontSize = 12,
            Foreground = BrushOf("MutedBrush"),
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(picture, 0);
        Grid.SetColumn(names, 1);
        Grid.SetColumn(externalIcon, 2);
        row.Children.Add(picture);
        row.Children.Add(names);
        row.Children.Add(externalIcon);

        string profileUrl = $"https://github.com/{Uri.EscapeDataString(person.Login)}";
        var card = new Button
        {
            Style = PersonCardStyle(),
            Padding = new Thickness(11, 9, 11, 9),
            Content = row,
        };
        card.Click += (_, _) => OpenExternalUrl(profileUrl);
        ToolTipService.SetToolTip(card,
            string.Format(CultureInfo.CurrentCulture, AboutLoc("aboutOpenProfileFormat", "在 GitHub 查看 @{0}"), person.Login));
        AutomationProperties.SetAutomationId(card, "Contributor_" + person.Login);
        AutomationProperties.SetName(card, $"{person.DisplayName} (@{person.Login})");

        _focusFrost.Attach(card);
        _aboutPeopleButtons.Add(card);
        return card;
    }
}
