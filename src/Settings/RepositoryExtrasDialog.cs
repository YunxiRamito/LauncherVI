using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

internal sealed record PendingRepositoryExtra(
    RepositoryExtra Extra,
    string Target,
    bool IsSeedExtra,
    string Title,
    string Description,
    long SizeBytes);

internal enum RepositoryExtrasDialogAction
{
    DownloadSelected,
    SkipAllTemporary,
}

internal sealed record RepositoryExtrasSelection(
    RepositoryExtrasDialogAction Action,
    IReadOnlyList<PendingRepositoryExtra> Selected,
    IReadOnlyList<PendingRepositoryExtra> Unselected);

/// <summary>
/// 部署 / 启动前的附带组件批量勾选弹窗：把同一仓库缺失的所有 extras 汇总到一张清单里。
/// <para>
/// 清单按 <see cref="RepositoryExtra.IsMod"/> 分成「可选组件」与「Mod」两组：运行库 / 图形组件默认勾选
/// （缺了端口可能直接起不来），Mod（修改器、内容解锁之类）默认<em>不</em>勾选，只有玩家自己勾了才会装 ——
/// 免得"只想正常玩"的玩家被顺手装上修改器，进游戏靠近车就弹菜单（Issue #118）。
/// 「全选」按组算，只作用于它所在的那一栏；弹窗底部的「下载选中组件 (N)」仍是全清单合计。
/// </para>
/// </summary>
internal static class RepositoryExtrasDialog
{
    /// <summary>清单里的一个分组：标题 / 提示 + 这一组的勾选项；全选状态与合计大小都按组各算一份。</summary>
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

        rootPanel.Children.Add(new TextBlock
        {
            Text = text.Get("extraBatchIntro"),
            FontSize = 12.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        });

        // Mod 默认不勾；组件默认勾上（缺了可能起不来）。两种都有才画分组标题，
        // 只有组件时（绝大多数仓库）保持原来那张单清单的外观。
        var mods = items.Where(item => item.Extra.IsMod).ToList();
        var components = items.Where(item => !item.Extra.IsMod).ToList();
        bool grouped = mods.Count > 0 && components.Count > 0;

        var sections = new List<Section>();

        // 注意：listPanel 不能先挂到 rootPanel 上 —— 下面还要整个塞进 LauncherDialog.Scroll() 的
        // ScrollViewer.Content 里，已经有一个父级再设 Content 会抛 E_INVALIDARG（Value does not
        // fall within the expected range），弹窗直接打不开。
        var listPanel = new StackPanel { Spacing = grouped ? 14 : 0 };
        AutomationProperties.SetAutomationId(listPanel, "ExtrasList");

        Section BuildSection(IReadOnlyList<PendingRepositoryExtra> sectionItems, string? title, string? hint,
            bool defaultChecked, string selectAllAutomationId)
        {
            var panel = new StackPanel { Spacing = 6 };
            var boxes = new List<(PendingRepositoryExtra Item, CheckBox Box)>(sectionItems.Count);
            CheckBox? selectAllBox = null;
            TextBlock? selectAllLabel = null;
            TextBlock? sizeText = null;

            bool hasTitle = !string.IsNullOrEmpty(title);
            if (hasTitle || sectionItems.Count > 1)
            {
                sizeText = new TextBlock
                {
                    FontSize = 12,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                if (sectionItems.Count > 1)
                {
                    selectAllLabel = new TextBlock
                    {
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = titleBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    selectAllBox = new CheckBox
                    {
                        Content = selectAllLabel,
                        IsChecked = defaultChecked,
                        IsThreeState = false,
                        MinWidth = 0,
                        MinHeight = 0,
                        Padding = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    AutomationProperties.SetAutomationId(selectAllBox, selectAllAutomationId);
                    AutomationProperties.SetName(selectAllBox, text.Get("extraBatchSelectAllName"));
                }

                var header = new Grid { ColumnSpacing = 12 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                if (hasTitle)
                {
                    var titleBlock = new TextBlock
                    {
                        Text = title!,
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = titleBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(titleBlock, 0);
                    header.Children.Add(titleBlock);

                    var right = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    right.Children.Add(sizeText);
                    if (selectAllBox is not null)
                        right.Children.Add(selectAllBox);
                    Grid.SetColumn(right, 1);
                    header.Children.Add(right);
                }
                else
                {
                    // 没分组标题时保持原来的排布：「全选」在左，合计大小在右。
                    if (selectAllBox is not null)
                    {
                        Grid.SetColumn(selectAllBox, 0);
                        header.Children.Add(selectAllBox);
                    }
                    Grid.SetColumn(sizeText, 1);
                    header.Children.Add(sizeText);
                }

                panel.Children.Add(header);
            }

            if (!string.IsNullOrEmpty(hint))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 12,
                    Foreground = mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17,
                });
            }

            var itemsPanel = new StackPanel { Spacing = 6 };
            foreach (PendingRepositoryExtra item in sectionItems)
            {
                bool hasDescription = !string.IsNullOrWhiteSpace(item.Description);
                var titleRow = new Grid { ColumnSpacing = 10 };
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleBlock = new TextBlock
                {
                    Text = item.Title,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = titleBrush,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(titleBlock, 0);
                titleRow.Children.Add(titleBlock);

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
                    IsChecked = defaultChecked,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = hasDescription ? new Thickness(8, 5, 0, 2) : new Thickness(8, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = hasDescription ? VerticalAlignment.Top : VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(box, "ExtraItem_" + item.Extra.Id);
                AutomationProperties.SetName(box, item.Title);

                var card = new Border
                {
                    Background = itemBackground,
                    BorderBrush = itemBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = corner,
                    Padding = new Thickness(10, 8, 10, 8),
                    Child = box,
                };

                itemsPanel.Children.Add(card);
                boxes.Add((item, box));
            }

            panel.Children.Add(itemsPanel);
            return new Section
            {
                Panel = panel,
                Boxes = boxes,
                SelectAll = selectAllBox,
                SelectAllLabel = selectAllLabel,
                SizeText = sizeText,
            };
        }

        if (components.Count > 0)
        {
            sections.Add(BuildSection(
                components,
                grouped ? text.Get("extraSectionComponentsTitle") : null,
                grouped ? text.Get("extraSectionComponentsHint") : null,
                defaultChecked: true,
                grouped ? "ExtrasSelectAllComponents" : "ExtrasSelectAll"));
        }
        if (mods.Count > 0)
        {
            sections.Add(BuildSection(
                mods,
                text.Get("extraSectionModsTitle"),
                text.Get("extraSectionModsHint"),
                defaultChecked: false,
                "ExtrasSelectAllMods"));
        }

        foreach (Section section in sections)
            listPanel.Children.Add(section.Panel);

        var scroll = LauncherDialog.Scroll(listPanel, maxHeight: 300);
        scroll.Padding = new Thickness(0, 0, 12, 0);
        rootPanel.Children.Add(scroll);

        LauncherCornerStyle.Sweep(rootPanel, theme.Rounded);

        var dialog = LauncherDialog.Create(
            root,
            theme,
            text.Get("extraBatchTitle"),
            rootPanel,
            primaryButtonText: FormatDownloadButton(text, items.Count),
            closeButtonText: text.Get("extraDownloadSkip"),
            defaultButton: ContentDialogButton.Primary);
        dialog.Resources["ContentDialogMaxWidth"] = 620d;
        AutomationProperties.SetAutomationId(dialog, "RepositoryExtrasDialog");

        bool syncing = false;
        void UpdateSummary()
        {
            int selectedCount = 0;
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

                selectedCount += sectionSelected;
                int sectionTotal = section.Boxes.Count;

                if (section.SelectAll is not null && section.SelectAllLabel is not null)
                {
                    syncing = true;
                    try
                    {
                        section.SelectAll.IsChecked = sectionSelected == 0
                            ? false
                            : sectionSelected == sectionTotal
                                ? true
                                : null;
                        section.SelectAllLabel.Text = string.Format(
                            CultureInfo.CurrentCulture,
                            text.Get("extraBatchSelectAllFormat"),
                            sectionSelected,
                            sectionTotal);
                    }
                    finally
                    {
                        syncing = false;
                    }
                }

                if (section.SizeText is not null)
                {
                    if (sectionBytes > 0)
                    {
                        section.SizeText.Text = string.Format(
                            CultureInfo.CurrentCulture,
                            text.Get("extraBatchTotalSizeFormat"),
                            LauncherPaths.FormatBytes(sectionBytes));
                        section.SizeText.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        section.SizeText.Visibility = Visibility.Collapsed;
                    }
                }
            }

            dialog.PrimaryButtonText = FormatDownloadButton(text, selectedCount);
            dialog.IsPrimaryButtonEnabled = selectedCount > 0;
        }

        foreach (Section section in sections)
        {
            if (section.SelectAll is { } selectAllBox)
            {
                selectAllBox.Click += (_, _) =>
                {
                    if (syncing)
                        return;
                    bool allCurrentlyChecked = section.Boxes.All(entry => entry.Box.IsChecked == true);
                    bool nextState = !allCurrentlyChecked;
                    syncing = true;
                    try
                    {
                        foreach (var (_, box) in section.Boxes)
                            box.IsChecked = nextState;
                    }
                    finally
                    {
                        syncing = false;
                    }
                    UpdateSummary();
                };
            }

            foreach (var (_, checkBox) in section.Boxes)
            {
                checkBox.Checked += (_, _) =>
                {
                    if (!syncing)
                        UpdateSummary();
                };
                checkBox.Unchecked += (_, _) =>
                {
                    if (!syncing)
                        UpdateSummary();
                };
            }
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
        ContentDialogResult choice;
        try
        {
            choice = await LauncherDialog.ShowSerializedAsync(dialog, "launch");
        }
        finally
        {
            dialogOpen = false;
        }
        token.ThrowIfCancellationRequested();

        if (choice != ContentDialogResult.Primary)
            return new(RepositoryExtrasDialogAction.SkipAllTemporary, [], items);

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

        return new(RepositoryExtrasDialogAction.DownloadSelected, selected, unselected);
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
