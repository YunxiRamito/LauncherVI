using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

internal sealed record PendingRepositoryExtra(
    RepositoryExtra Extra,
    string Target,
    bool IsSeedExtra,
    string Title,
    string Description,
    long SizeBytes,
    string? ModId = null,
    bool Migrate = false,
    string[]? Requires = null,
    bool DefaultMigration = false);

internal enum RepositoryExtrasDialogAction
{
    DownloadSelected,
    SkipAllTemporary,
    Interrupted,
}

internal sealed record RepositoryExtrasSelection(
    RepositoryExtrasDialogAction Action,
    IReadOnlyList<PendingRepositoryExtra> Selected,
    IReadOnlyList<PendingRepositoryExtra> Unselected,
    bool RememberChoice = false);

/// <summary>
/// 部署 / 启动前的可选组件批量勾选弹窗：把同一仓库缺失的 extras 汇总成一张清单。
/// <para>
/// 有 Mod 时按 <see cref="RepositoryExtra.IsMod"/> 分成两步：第一页「可选组件」、第二页「Mod」，
/// 两页的勾选互不影响，最后一次性提交；组件默认勾选，Mod 默认不勾。只有一类时保持单页。
/// </para>
/// </summary>
internal static class RepositoryExtrasDialog
{
    /// <summary>两页共用的列表视口高度上限：切页不改变弹窗高度，内容少的页把余量摊到上下留白。</summary>
    private const double PageViewportHeight = 320;

    private sealed class Section
    {
        internal required StackPanel Panel { get; init; }
        internal required List<(PendingRepositoryExtra Item, CheckBox Box)> Boxes { get; init; }
        internal CheckBox? SelectAll { get; init; }
        internal TextBlock? SelectAllLabel { get; init; }
        internal TextBlock? SizeText { get; init; }
    }

    internal static async Task<RepositoryExtrasSelection> ShowAsync(
        XamlRoot root,
        IReadOnlyList<PendingRepositoryExtra> items,
        string buildLabel,
        IReadOnlyList<string> transferNotes,
        LauncherText text,
        LauncherDialogTheme theme,
        DispatcherQueue dispatcher,
        CancellationToken token)
    {
        if (items.Count == 0)
            return new(RepositoryExtrasDialogAction.DownloadSelected, [], []);

        token.ThrowIfCancellationRequested();

        var mutedBrush = new SolidColorBrush(theme.Muted);
        var titleBrush = new SolidColorBrush(theme.Title);
        var accentBrush = new SolidColorBrush(theme.Accent);
        var onAccentBrush = new SolidColorBrush(theme.OnAccent);
        var itemBackground = new SolidColorBrush(theme.IsDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(10, 0, 0, 0));
        var itemBorder = new SolidColorBrush(theme.Line);
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);

        var rootPanel = new StackPanel
        {
            Spacing = 10,
            MinWidth = 380,
        };
        ApplyCheckBoxThemeResources(rootPanel.Resources, accentBrush, onAccentBrush);

        var mods = items.Where(item => item.Extra.IsMod).ToList();
        int transfers = mods.Count(item => item.Migrate);
        string intro = mods.Any(item => item.ModId != null)
            ? LauncherWorkshopStore.Loc(text.Language,
                $"可迁移 {transfers} 个 Mod。请核对勾选项，新装 Mod 默认不选。",
                $"可移轉 {transfers} 個 Mod。請核對勾選項目，新裝 Mod 預設不選。",
                $"{transfers} mods available to transfer. Review the selection. New mods start unchecked.",
                $"移行可能な Mod は {transfers} 件です。選択内容をご確認ください。新規 Mod は初期状態では未選択です。")
            : mods.Count > 0 ? LauncherWorkshopStore.Loc(text.Language,
                "这里只列出端口附带的 Mod。更多适配项请到创意工坊查看。",
                "這裡只列出移植版附帶的 Mod。更多支援項目請到創意工坊查看。",
                "Only bundled mods are listed here. See the Workshop for more compatible mods.",
                "ここには同梱 Mod のみ表示されます。ほかの対応 Mod はワークショップで確認できます。")
            : text.Get("extraBatchIntro");
        rootPanel.Children.Add(new TextBlock
        {
            Text = buildLabel + "\n" + intro,
            FontSize = 12.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        });

        var components = items.Where(item => !item.Extra.IsMod).ToList();
        bool splitPages = mods.Count > 0 && components.Count > 0;

        var sections = new List<Section>();

        Section BuildSection(IReadOnlyList<PendingRepositoryExtra> sectionItems,
            bool defaultChecked, string selectAllAutomationId)
        {
            var panel = new StackPanel { Spacing = 6 };
            var boxes = new List<(PendingRepositoryExtra Item, CheckBox Box)>(sectionItems.Count);
            CheckBox? sectionSelectAll = null;
            TextBlock? sectionSelectAllLabel = null;
            TextBlock? sectionSizeText = null;

            // The page title already names the category, so each page only carries its
            // Select All / estimated size row on top of the item cards.
            if (sectionItems.Count > 1)
            {
                var header = new Grid { ColumnSpacing = 12 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                sectionSelectAllLabel = new TextBlock
                {
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = titleBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                sectionSelectAll = new CheckBox
                {
                    Content = sectionSelectAllLabel,
                    IsChecked = defaultChecked,
                    IsThreeState = true,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(sectionSelectAll, selectAllAutomationId);
                AutomationProperties.SetName(sectionSelectAll, text.Get("extraBatchSelectAllName"));

                sectionSizeText = new TextBlock
                {
                    FontSize = 12,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };

                Grid.SetColumn(sectionSelectAll, 0);
                Grid.SetColumn(sectionSizeText, 1);
                header.Children.Add(sectionSelectAll);
                header.Children.Add(sectionSizeText);
                panel.Children.Add(header);
            }

            if (sectionItems.Any(item => item.Migrate))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = text.Get("modsTransferNote"), TextWrapping = TextWrapping.Wrap,
                    FontSize = 12, Foreground = mutedBrush, Margin = new Thickness(2, 0, 2, 4),
                });
            }
            if (transferNotes.Count > 0 && sectionItems[0].Extra.IsMod == (mods.Count > 0))
            {
                string heading = LauncherWorkshopStore.Loc(text.Language, "无法直接迁移", "無法直接移轉",
                    "Cannot transfer directly", "直接移行できない Mod");
                panel.Children.Add(new TextBlock
                {
                    Text = heading + "\n" + string.Join("\n", transferNotes), TextWrapping = TextWrapping.Wrap,
                    FontSize = 12, Foreground = mutedBrush, Margin = new Thickness(2, 0, 2, 4),
                });
            }
            var itemsPanel = new StackPanel { Spacing = 6 };
            foreach (PendingRepositoryExtra item in sectionItems)
            {
                bool hasDescription = !string.IsNullOrWhiteSpace(item.Description);
                var titleRow = new Grid { ColumnSpacing = 10 };
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var itemTitle = new TextBlock
                {
                    Text = item.Title,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = titleBrush,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(itemTitle, 0);
                titleRow.Children.Add(itemTitle);

                if (item.SizeBytes > 0)
                {
                    var sizeBlock = new TextBlock
                    {
                        Text = LauncherPaths.FormatBytes(item.SizeBytes),
                        FontSize = 12,
                        Foreground = mutedBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(sizeBlock, 1);
                    titleRow.Children.Add(sizeBlock);
                }

                var itemContent = new StackPanel { Spacing = 3 };
                itemContent.Children.Add(titleRow);
                if (hasDescription)
                {
                    itemContent.Children.Add(new TextBlock
                    {
                        Text = item.Description,
                        FontSize = 12,
                        Foreground = mutedBrush,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 17,
                    });
                }

                var box = new CheckBox
                {
                    Content = itemContent,
                    IsChecked = defaultChecked || item.DefaultMigration,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = hasDescription ? new Thickness(8, 5, 0, 2) : new Thickness(8, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = hasDescription ? VerticalAlignment.Top : VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(box, "ExtraItem_" + item.Extra.Id);
                AutomationProperties.SetName(box, item.Title);
                if (item.Migrate) AutomationProperties.SetHelpText(box, item.Description);

                itemsPanel.Children.Add(new Border
                {
                    Background = itemBackground,
                    BorderBrush = itemBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = corner,
                    Padding = new Thickness(10, 8, 10, 8),
                    Child = box,
                });
                boxes.Add((item, box));
            }
            panel.Children.Add(itemsPanel);
            return new Section
            {
                Panel = panel,
                Boxes = boxes,
                SelectAll = sectionSelectAll,
                SelectAllLabel = sectionSelectAllLabel,
                SizeText = sectionSizeText,
            };
        }

        if (components.Count > 0)
            sections.Add(BuildSection(components, defaultChecked: true, "ExtrasSelectAllComponents"));
        if (mods.Count > 0)
            sections.Add(BuildSection(mods, defaultChecked: false, "ExtrasSelectAllMods"));

        int currentPage = 0;
        var pageHost = new Grid();
        var pageScrolls = new List<ScrollViewer>(sections.Count);

        // Both pages get the same height: the taller page decides it (capped at the viewport
        // limit), so a one-card page never sits inside a fixed 300px void. The spare height of
        // the shorter page is then split above and below its cards by BalancePage.
        const double MeasureWidth = 540;
        double tallestContent = 0;
        foreach (Section section in sections)
        {
            section.Panel.Measure(new Size(MeasureWidth, double.PositiveInfinity));
            tallestContent = Math.Max(tallestContent, section.Panel.DesiredSize.Height);
        }
        double pageHeight = Math.Clamp(tallestContent + 24, 120, PageViewportHeight);

        for (int index = 0; index < sections.Count; index++)
        {
            Section section = sections[index];
            // Both pages share one fixed viewport height, so flipping between them never
            // resizes the dialog. A page with only one or two cards gets its spare height
            // split above and below the cards instead of leaving one blank strip at the bottom.
            var sectionScroll = new ScrollViewer
            {
                Content = section.Panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(0, 0, 12, 0),
            };
            AutomationProperties.SetAutomationId(sectionScroll,
                section.Boxes.Any(entry => entry.Item.Extra.IsMod) ? "ExtrasListMods" : "ExtrasListComponents");
            int pageIndex = index;
            sectionScroll.SizeChanged += (_, _) => BalancePage(pageIndex);
            pageScrolls.Add(sectionScroll);
            pageHost.Children.Add(sectionScroll);
        }

        // Give a sparse page even padding above and below: measure what the cards actually
        // take, then hand the leftover to both edges. Overflowing pages keep margin 0 and scroll.
        void BalancePage(int index)
        {
            if (index < 0 || index >= sections.Count)
                return;
            Section section = sections[index];
            ScrollViewer scroll = pageScrolls[index];
            if (scroll.Visibility != Visibility.Visible)
                return;
            double viewport = scroll.ActualHeight > 0 ? scroll.ActualHeight : PageViewportHeight;
            double content = 0;
            foreach (UIElement child in section.Panel.Children)
            {
                if (child is FrameworkElement element)
                    content += element.ActualHeight;
            }
            int childCount = section.Panel.Children.Count;
            if (childCount > 1)
                content += section.Panel.Spacing * (childCount - 1);
            double spare = viewport - scroll.Padding.Top - scroll.Padding.Bottom - content;
            double pad = spare > 2 ? spare / 2 : 0;
            var margin = new Thickness(0, pad, 0, pad);
            if (section.Panel.Margin != margin)
                section.Panel.Margin = margin;
        }

        // One framed list area holds every page: the frame height comes from the tallest page
        // (capped), so switching steps never resizes the dialog. Only cards live inside it.
        var frame = new Border
        {
            Height = pageHeight,
            Background = new SolidColorBrush(theme.IsDark
                ? Color.FromArgb(10, 255, 255, 255)
                : Color.FromArgb(6, 0, 0, 0)),
            BorderBrush = itemBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = corner,
            Padding = new Thickness(12, 10, 0, 10),
            Child = pageHost,
        };
        rootPanel.Children.Add(frame);

        // "Remember" only shows on the last step: tick it and the launcher stops asking for
        // this repo. The hint points at where the choice can be undone.
        var rememberBox = new CheckBox
        {
            Content = new TextBlock
            {
                Text = text.Get("extraRememberLabel"),
                FontSize = 13,
                Foreground = titleBrush,
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = false,
            MinWidth = 0,
            MinHeight = 0,
            Margin = new Thickness(2, 2, 0, 0),
        };
        AutomationProperties.SetAutomationId(rememberBox, "ExtrasRememberChoice");
        var rememberHint = new TextBlock
        {
            Text = text.Get("extraRememberHint"),
            FontSize = 11.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16,
            Margin = new Thickness(30, 0, 0, 0),
        };
        AutomationProperties.SetAutomationId(rememberHint, "ExtrasRememberHint");
        rootPanel.Children.Add(rememberBox);
        rootPanel.Children.Add(rememberHint);

        // Custom footer: this dialog wants the step nav on the left and the action on the right,
        // which ContentDialog's fixed Primary→Secondary layout cannot express.
        var navButton = new Button
        {
            Content = text.Get("extraDownloadSkip"),
            MinWidth = 0,
            MinHeight = 32,
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = titleBrush,
            Background = new SolidColorBrush(theme.IsDark
                ? Color.FromArgb(16, 255, 255, 255)
                : Color.FromArgb(8, 0, 0, 0)),
            BorderBrush = itemBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = corner,
            FontSize = 13.5,
        };
        AutomationProperties.SetAutomationId(navButton, "ExtrasNavButton");
        var actionButton = new Button
        {
            Content = text.Get("extraPageNext"),
            MinWidth = 0,
            MinHeight = 32,
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = onAccentBrush,
            Background = accentBrush,
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = corner,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
        };
        AutomationProperties.SetAutomationId(actionButton, "ExtrasActionButton");

        var footer = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 2, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(navButton, 0);
        Grid.SetColumn(actionButton, 1);
        footer.Children.Add(navButton);
        footer.Children.Add(actionButton);
        rootPanel.Children.Add(footer);

        // Step name and step counter share the dialog title row; Back/Next live in the button bar.
        var titleText = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = titleBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pageIndicator = new TextBlock
        {
            FontSize = 12,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetAutomationId(pageIndicator, "ExtrasPageIndicator");
        var titleRow = new Grid { ColumnSpacing = 12 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(pageIndicator, 1);
        titleRow.Children.Add(titleText);
        titleRow.Children.Add(pageIndicator);

        LauncherCornerStyle.Sweep(rootPanel, theme.Rounded);

        var dialog = LauncherDialog.Create(
            root,
            theme,
            titleText.Text,
            rootPanel);
        dialog.Title = titleRow;
        dialog.Resources["ContentDialogMaxWidth"] = 620d;
        AutomationProperties.SetAutomationId(dialog, "RepositoryExtrasDialog");
        dialog.Opened += (_, _) => actionButton.Focus(FocusState.Programmatic);

        var outcome = RepositoryExtrasDialogAction.Interrupted;
        bool syncing = false;
        void UpdatePage()
        {
            for (int i = 0; i < pageScrolls.Count; i++)
                pageScrolls[i].Visibility = i == currentPage ? Visibility.Visible : Visibility.Collapsed;
            int shownPage = currentPage;
            dispatcher.TryEnqueue(() => BalancePage(shownPage));

            bool isModPage = sections[currentPage].Boxes[0].Item.Extra.IsMod;
            titleText.Text = isModPage ? text.Get("extraSectionModsTitle") : text.Get("extraSectionComponentsTitle");

            if (splitPages)
            {
                pageIndicator.Text = string.Format(CultureInfo.CurrentCulture,
                    text.Get("extraPageNumberFormat"), currentPage + 1, sections.Count);
                pageIndicator.Visibility = Visibility.Visible;
                navButton.Content = currentPage > 0 ? text.Get("extraPageBack") : text.Get("extraDownloadSkip");
                actionButton.Content = currentPage == 0 ? text.Get("extraPageNext") : text.Get("extraPageDone");
            }
            else
            {
                pageIndicator.Visibility = Visibility.Collapsed;
                navButton.Content = text.Get("extraDownloadSkip");
                actionButton.Content = FormatDownloadButton(text, CountSelected());
            }

            bool onLastPage = currentPage == sections.Count - 1;
            rememberBox.Visibility = onLastPage ? Visibility.Visible : Visibility.Collapsed;
            rememberHint.Visibility = onLastPage ? Visibility.Visible : Visibility.Collapsed;
        }

        int CountSelected() => sections.Sum(section => section.Boxes.Count(entry => entry.Box.IsChecked == true));

        void UpdateSummary()
        {
            foreach (Section section in sections)
            {
                int sectionSelected = 0;
                long sectionBytes = 0;
                foreach (var (item, box) in section.Boxes)
                {
                    if (box.IsChecked == true)
                    {
                        sectionSelected++;
                        if (item.SizeBytes > 0)
                            sectionBytes += item.SizeBytes;
                    }
                }

                if (section.SelectAll is not null && section.SelectAllLabel is not null)
                {
                    syncing = true;
                    try
                    {
                        section.SelectAll.IsChecked = sectionSelected == 0
                            ? false
                            : sectionSelected == section.Boxes.Count
                                ? true
                                : null;
                        section.SelectAllLabel.Text = string.Format(CultureInfo.CurrentCulture,
                            text.Get("extraBatchSelectAllFormat"), sectionSelected, section.Boxes.Count);
                    }
                    finally { syncing = false; }
                }

                if (section.SizeText is not null)
                {
                    if (sectionBytes > 0)
                    {
                        section.SizeText.Text = string.Format(CultureInfo.CurrentCulture,
                            text.Get("extraBatchTotalSizeFormat"), LauncherPaths.FormatBytes(sectionBytes));
                        section.SizeText.Visibility = Visibility.Visible;
                    }
                    else
                        section.SizeText.Visibility = Visibility.Collapsed;
                }
            }
            UpdatePage();
        }

        // Only the explicit skip button opts out of the whole batch.
        navButton.Click += (_, _) =>
        {
            if (splitPages && currentPage > 0)
            {
                currentPage--;
                UpdatePage();
                return;
            }
            outcome = RepositoryExtrasDialogAction.SkipAllTemporary;
            dialog.Hide();
        };
        // Right button: advances one step; on the last step it accepts the current selection.
        actionButton.Click += (_, _) =>
        {
            if (splitPages && currentPage < sections.Count - 1)
            {
                currentPage++;
                UpdatePage();
                return;
            }
            outcome = RepositoryExtrasDialogAction.DownloadSelected;
            dialog.Hide();
        };
        rootPanel.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape)
                return;
            args.Handled = true;
            dialog.Hide();
        };

        foreach (Section section in sections)
        {
            if (section.SelectAll is { } sectionSelectAll)
            {
                sectionSelectAll.Click += (_, _) =>
                {
                    if (syncing)
                        return;
                    bool nextState = !section.Boxes.All(entry => entry.Box.IsChecked == true);
                    syncing = true;
                    try
                    {
                        foreach (var (_, box) in section.Boxes)
                            box.IsChecked = nextState;
                    }
                    finally { syncing = false; }
                    UpdateSummary();
                };
            }
            void Propagate(PendingRepositoryExtra item, bool check)
            {
                if (syncing) return;
                syncing = true;
                try
                {
                    var pending = new Queue<PendingRepositoryExtra>();
                    pending.Enqueue(item);
                    while (pending.TryDequeue(out var current))
                    {
                        if (current.ModId == null) continue;
                        foreach (var (other, box) in section.Boxes)
                        {
                            if (other.ModId == null || box.IsChecked == check) continue;
                            bool linked = check
                                ? current.Requires?.Contains(other.ModId, StringComparer.OrdinalIgnoreCase) == true
                                : other.Requires?.Contains(current.ModId, StringComparer.OrdinalIgnoreCase) == true;
                            if (!linked) continue;
                            box.IsChecked = check;
                            pending.Enqueue(other);
                        }
                    }
                }
                finally { syncing = false; }
                UpdateSummary();
            }
            foreach (var (item, box) in section.Boxes)
            {
                box.Checked += (_, _) => Propagate(item, true);
                box.Unchecked += (_, _) => Propagate(item, false);
            }
            foreach (var (item, box) in section.Boxes)
                if (box.IsChecked == true && item.ModId != null) Propagate(item, true);
        }

        UpdateSummary();

        token.ThrowIfCancellationRequested();

        bool dialogOpen = true;
        void HideIfOpen()
        {
            if (!dialogOpen)
                return;
            try
            {
                dialog.Hide();
            }
            catch (Exception error) when (error is COMException or InvalidOperationException)
            {
                // Window or dialog may already be tearing down.
            }
        }

        using var dismiss = token.Register(() =>
        {
            if (dispatcher.HasThreadAccess)
                HideIfOpen();
            else
                dispatcher.TryEnqueue(HideIfOpen);
        });
        try
        {
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "launch",
                () => !token.IsCancellationRequested && root.Content != null) == null)
                outcome = RepositoryExtrasDialogAction.Interrupted;
        }
        finally
        {
            dialogOpen = false;
        }
        token.ThrowIfCancellationRequested();

        if (outcome != RepositoryExtrasDialogAction.DownloadSelected)
            return new(outcome, [], items);

        var selected = new List<PendingRepositoryExtra>(items.Count);
        var unselected = new List<PendingRepositoryExtra>();
        foreach (Section section in sections)
        {
            foreach (var (item, box) in section.Boxes)
            {
                if (box.IsChecked == true)
                    selected.Add(item);
                else
                    unselected.Add(item);
            }
        }

        return new(RepositoryExtrasDialogAction.DownloadSelected, selected, unselected,
            rememberBox.Visibility == Visibility.Visible && rememberBox.IsChecked == true);
    }

    private static void ApplyCheckBoxThemeResources(ResourceDictionary resources, SolidColorBrush accent,
        SolidColorBrush onAccent)
    {
        resources["CheckBoxCheckBackgroundStrokeChecked"] = accent;
        resources["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = accent;
        resources["CheckBoxCheckBackgroundStrokeCheckedPressed"] = accent;
        resources["CheckBoxCheckBackgroundFillChecked"] = accent;
        resources["CheckBoxCheckBackgroundFillCheckedPointerOver"] = accent;
        resources["CheckBoxCheckBackgroundFillCheckedPressed"] = accent;
        resources["CheckBoxCheckBackgroundStrokeIndeterminate"] = accent;
        resources["CheckBoxCheckBackgroundStrokeIndeterminatePointerOver"] = accent;
        resources["CheckBoxCheckBackgroundStrokeIndeterminatePressed"] = accent;
        resources["CheckBoxCheckBackgroundFillIndeterminate"] = accent;
        resources["CheckBoxCheckBackgroundFillIndeterminatePointerOver"] = accent;
        resources["CheckBoxCheckBackgroundFillIndeterminatePressed"] = accent;
        resources["CheckBoxCheckGlyphForegroundChecked"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundCheckedPressed"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundIndeterminate"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundIndeterminatePointerOver"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundIndeterminatePressed"] = onAccent;
    }

    private static string FormatDownloadButton(LauncherText text, int selectedCount) =>
        selectedCount > 0
            ? string.Format(CultureInfo.CurrentCulture, text.Get("extraBatchDownloadCountFormat"), selectedCount)
            : text.Get("extraBatchDownloadNone");
}
