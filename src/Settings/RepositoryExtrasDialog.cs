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
/// 部署 / 启动前的可选组件批量勾选弹窗：把同一仓库缺失的所有 extras 汇总到一张清单里，
/// 默认全选，避免组件较多时连续弹出多个确认框。
/// </summary>
internal static class RepositoryExtrasDialog
{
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

        CheckBox? selectAllBox = null;
        TextBlock? selectAllLabel = null;
        TextBlock? totalSizeText = null;

        if (items.Count > 1)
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
                IsChecked = true,
                IsThreeState = false,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(selectAllBox, "ExtrasSelectAll");
            AutomationProperties.SetName(selectAllBox, text.Get("extraBatchSelectAllName"));

            totalSizeText = new TextBlock
            {
                FontSize = 12,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var headerGrid = new Grid { ColumnSpacing = 12 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(selectAllBox, 0);
            Grid.SetColumn(totalSizeText, 1);
            headerGrid.Children.Add(selectAllBox);
            headerGrid.Children.Add(totalSizeText);
            rootPanel.Children.Add(headerGrid);
        }

        var listPanel = new StackPanel { Spacing = 6 };
        AutomationProperties.SetAutomationId(listPanel, "ExtrasList");
        var checkBoxes = new List<(PendingRepositoryExtra Item, CheckBox Box)>(items.Count);

        foreach (PendingRepositoryExtra item in items)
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
                IsChecked = true,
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

            listPanel.Children.Add(card);
            checkBoxes.Add((item, box));
        }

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
            long selectedBytes = 0;
            foreach (var (item, box) in checkBoxes)
            {
                if (box.IsChecked == true)
                {
                    selectedCount++;
                    if (item.SizeBytes > 0)
                        selectedBytes += item.SizeBytes;
                }
            }

            int totalCount = checkBoxes.Count;
            dialog.PrimaryButtonText = FormatDownloadButton(text, selectedCount);
            dialog.IsPrimaryButtonEnabled = selectedCount > 0;

            if (selectAllBox is not null && selectAllLabel is not null)
            {
                syncing = true;
                try
                {
                    selectAllBox.IsChecked = selectedCount == 0
                        ? false
                        : selectedCount == totalCount
                            ? true
                            : null;
                    selectAllLabel.Text = string.Format(
                        CultureInfo.CurrentCulture,
                        text.Get("extraBatchSelectAllFormat"),
                        selectedCount,
                        totalCount);
                }
                finally
                {
                    syncing = false;
                }
            }

            if (totalSizeText is not null)
            {
                if (selectedBytes > 0)
                {
                    totalSizeText.Text = string.Format(
                        CultureInfo.CurrentCulture,
                        text.Get("extraBatchTotalSizeFormat"),
                        LauncherPaths.FormatBytes(selectedBytes));
                    totalSizeText.Visibility = Visibility.Visible;
                }
                else
                {
                    totalSizeText.Visibility = Visibility.Collapsed;
                }
            }
        }

        if (selectAllBox is not null)
        {
            selectAllBox.Click += (_, _) =>
            {
                if (syncing)
                    return;
                bool allCurrentlyChecked = checkBoxes.All(entry => entry.Box.IsChecked == true);
                bool nextState = !allCurrentlyChecked;
                syncing = true;
                try
                {
                    foreach (var (_, box) in checkBoxes)
                        box.IsChecked = nextState;
                }
                finally
                {
                    syncing = false;
                }
                UpdateSummary();
            };
        }

        foreach (var (_, box) in checkBoxes)
        {
            box.Checked += (_, _) =>
            {
                if (!syncing)
                    UpdateSummary();
            };
            box.Unchecked += (_, _) =>
            {
                if (!syncing)
                    UpdateSummary();
            };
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
        foreach (var (item, box) in checkBoxes)
        {
            if (box.IsChecked == true)
                selected.Add(item);
            else
                unselected.Add(item);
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
