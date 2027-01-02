using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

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
    bool DefaultMigration = false,
    WorkshopItem? Workshop = null)
{
    internal string[]? PackComponents { get; set; }
    internal bool InitiallyChecked { get; init; } = true;
}

internal sealed record RepositoryExtrasSelection(
    RepositoryExtrasDialogAction Action,
    IReadOnlyList<PendingRepositoryExtra> Selected,
    IReadOnlyList<PendingRepositoryExtra> Unselected,
    bool RememberChoice = false);

/// <summary>Keep both pages alive until the user confirms the complete repository selection.</summary>
internal static class RepositoryExtrasDialog
{
    internal static async Task<RepositoryExtrasSelection> ShowAsync(
        XamlRoot root,
        LaunchExtraPrompt prompt,
        LauncherText text,
        LauncherDialogTheme theme,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (targetLabel, items, transferNotes) = prompt;
        if (items.Count == 0)
            return new(RepositoryExtrasDialogAction.Interrupted, [], []);

        var muted = new SolidColorBrush(theme.Muted);
        var title = new SolidColorBrush(theme.Title);
        var line = new SolidColorBrush(theme.Line);
        var surface = new SolidColorBrush(LauncherControlFill.Rest(theme.IsDark));
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);
        var components = items.Where(i => !i.Extra.IsMod).ToArray();
        var mods = items.Where(i => i.Extra.IsMod).ToArray();
        bool split = components.Length != 0 && mods.Length != 0;
        bool showMods = components.Length == 0;
        var body = new StackPanel { Spacing = 9 };
        TextBlock Label(string value, double size = 12) => new()
        {
            Text = value, Foreground = muted, FontSize = size, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button Command(string id, string caption)
        {
            var button = new Button
            {
                Content = caption, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 13, Padding = new Thickness(10, 5, 10, 5), CornerRadius = corner,
            };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }

        var heading = Label("", 18);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Foreground = title;
        var indicator = Label("");
        AutomationProperties.SetAutomationId(indicator, "ExtrasPageIndicator");
        var close = Command("ExtrasClose", text.Get("close"));
        close.Content = new FontIcon
        {
            Glyph = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13,
        };
        AutomationProperties.SetName(close, text.Get("close"));
        ToolTipService.SetToolTip(close, text.Get("close"));
        var titleRow = new Grid { ColumnSpacing = 12 };
        titleRow.ColumnDefinitions.Add(new());
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(indicator, 1);
        Grid.SetColumn(close, 2);
        titleRow.Children.Add(heading);
        titleRow.Children.Add(indicator);
        titleRow.Children.Add(close);
        if (!string.IsNullOrWhiteSpace(targetLabel))
        {
            var target = Label(targetLabel, 13);
            target.Foreground = title;
            target.FontWeight = FontWeights.SemiBold;
            AutomationProperties.SetAutomationId(target, "ExtrasTargetLabel");
            body.Children.Add(target);
        }
        int transfers = mods.Count(item => item.Migrate);
        string intro = mods.Any(item => item.ModId != null)
            ? LauncherWorkshopStore.Loc(text.Language,
                $"可迁移 {transfers} 个 Mod。请核对勾选项，新装 Mod 默认不选。",
                $"可移轉 {transfers} 個 Mod。請核對勾選項目，新裝 Mod 預設不選。",
                $"{transfers} mods available to transfer. Review the selection. New mods start unchecked.",
                $"移行可能な Mod は {transfers} 件です。選択内容をご確認ください。新規 Mod は初期状態では未選択です。")
            : mods.Length > 0 ? LauncherWorkshopStore.Loc(text.Language,
                "这里只列出端口附带的 Mod。更多适配项请到创意工坊查看。",
                "這裡只列出移植版附帶的 Mod。更多支援項目請到創意工坊查看。",
                "Only bundled mods are listed here. See the Workshop for more compatible mods.",
                "ここには同梱 Mod のみ表示されます。ほかの対応 Mod はワークショップで確認できます。")
            : text.Get("extraBatchIntro");
        body.Children.Add(Label(intro));

        var pages = new Grid();
        ScrollViewer Page(string id, UIElement content)
        {
            var page = new ScrollViewer
            {
                Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(1, 2, 12, 2),
            };
            AutomationProperties.SetAutomationId(page, id);
            pages.Children.Add(page);
            return page;
        }
        var componentList = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var boxes = new List<(PendingRepositoryExtra Item, CheckBox Box)>();
        var all = new CheckBox { IsThreeState = true, MinWidth = 0 };
        AutomationProperties.SetAutomationId(all, "ExtrasSelectAllComponents");
        AutomationProperties.SetName(all, text.Get("extraBatchSelectAllName"));
        if (components.Length > 1) componentList.Children.Add(all);
        foreach (var item in components)
        {
            var name = Label(item.Title, 13);
            name.Foreground = title;
            name.FontWeight = FontWeights.SemiBold;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(name);
            if (item.SizeBytes > 0)
            {
                var size = Label(LauncherPaths.FormatBytes(item.SizeBytes));
                Grid.SetColumn(size, 1);
                row.Children.Add(size);
            }
            var detail = new StackPanel { Spacing = 3 };
            detail.Children.Add(row);
            if (!string.IsNullOrWhiteSpace(item.Description)) detail.Children.Add(Label(item.Description));
            var box = new CheckBox
            {
                Content = detail, IsChecked = item.InitiallyChecked, MinWidth = 0, Padding = new Thickness(8, 3, 0, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(box, "ExtraItem_" + item.Extra.Id);
            AutomationProperties.SetName(box, item.Title);
            boxes.Add((item, box));
            componentList.Children.Add(new Border
            {
                Background = surface, BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = corner,
                Padding = new Thickness(10, 7, 10, 7), Child = box,
            });
        }
        var componentPage = components.Length != 0 ? Page("ExtrasListComponents", componentList) : null;
        var summary = Label("");
        ExtraGallery? gallery = null;
        if (mods.Length != 0)
            gallery = new ExtraGallery(mods, text, theme, mods.Where(m => m.DefaultMigration).Select(m => m.Extra.Id).ToArray(), UpdateSummary);
        var modList = new StackPanel { Spacing = 6 };
        if (transferNotes.Count > 0)
        {
            string transferHeading = LauncherWorkshopStore.Loc(text.Language, "无法直接迁移", "無法直接移轉",
                "Cannot transfer directly", "直接移行できない Mod");
            var notes = Label(transferHeading + "\n" + string.Join("\n", transferNotes));
            (gallery != null ? modList : componentList).Children.Add(notes);
        }
        if (gallery != null) modList.Children.Add(gallery);
        var modPage = gallery != null ? Page("ExtrasListMods", modList) : null;
        body.Children.Add(pages);
        AutomationProperties.SetAutomationId(summary, "ExtrasSummary");
        body.Children.Add(summary);
        var rememberLabel = Label(text.Get("extraRememberLabel"), 13);
        rememberLabel.Foreground = title;
        var remember = new CheckBox { Content = rememberLabel, IsChecked = true, MinWidth = 0 };
        AutomationProperties.SetAutomationId(remember, "ExtrasRememberChoice");
        var hint = Label(text.Get("extraRememberHint"));
        hint.Margin = new Thickness(30, 0, 0, 0);
        AutomationProperties.SetAutomationId(hint, "ExtrasRememberHint");
        body.Children.Add(new StackPanel { Children = { remember, hint } });
        var skip = Command("ExtrasSkipForever", text.Get("extraSkipAllForever"));
        skip.Content = new TextBlock { Text = text.Get("extraSkipAllForever"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var nav = Command("ExtrasNavButton", "");
        var action = Command("ExtrasActionButton", "");
        action.Background = new SolidColorBrush(theme.ControlAccent);
        action.Foreground = new SolidColorBrush(theme.OnAccent);
        action.FontWeight = FontWeights.SemiBold;
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new());
        footer.ColumnDefinitions.Add(new());
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(nav, 1);
        Grid.SetColumn(action, 2);
        footer.Children.Add(skip);
        footer.Children.Add(nav);
        footer.Children.Add(action);
        body.Children.Add(footer);

        PendingRepositoryExtra[] Selected() => boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Item)
            .Concat(gallery?.Selected ?? []).ToArray();
        void UpdateSummary()
        {
            var selected = Selected();
            int count = selected.Count(i => !i.Extra.IsMod);
            all.IsChecked = count == 0 ? false : count == boxes.Count ? true : null;
            all.Content = string.Format(CultureInfo.CurrentCulture, text.Get("extraBatchSelectAllFormat"), count, boxes.Count);
            summary.Text = string.Format(CultureInfo.CurrentCulture, text.Get("extraGallerySummary"), count, selected.Length - count);
            long bytes = selected.Sum(i => Math.Max(i.SizeBytes, 0));
            if (bytes > 0) summary.Text += "   ·   " + string.Format(CultureInfo.CurrentCulture,
                text.Get("extraBatchTotalSizeFormat"), LauncherPaths.FormatBytes(bytes));
        }
        bool bulkChange = false;
        all.Click += (_, _) =>
        {
            bool select = !boxes.All(b => b.Box.IsChecked == true);
            bulkChange = true;
            try { foreach (var (_, box) in boxes) box.IsChecked = select; }
            finally { bulkChange = false; }
            UpdateSummary();
        };
        foreach (var (_, box) in boxes)
        {
            box.Checked += (_, _) => { if (!bulkChange) UpdateSummary(); };
            box.Unchecked += (_, _) => { if (!bulkChange) UpdateSummary(); };
        }
        void UpdatePage()
        {
            if (componentPage != null) componentPage.Visibility = showMods ? Visibility.Collapsed : Visibility.Visible;
            if (modPage != null) modPage.Visibility = showMods ? Visibility.Visible : Visibility.Collapsed;
            heading.Text = text.Get(showMods ? "extraSectionModsTitle" : "extraSectionComponentsTitle");
            if (split) indicator.Text = string.Format(CultureInfo.CurrentCulture, text.Get("extraPageNumberFormat"), showMods ? 2 : 1, 2);
            string caption = text.Get(split && showMods ? "extraPageBack" : "extraDownloadSkip");
            nav.Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
            AutomationProperties.SetName(nav, caption);
            action.Content = text.Get(split && !showMods ? "extraPageNext" : "extraPageDone");
        }
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            body.Width = Math.Clamp(sender.Size.Width - 112, 188, mods.Length == 0 ? 540 : 744);
            bool narrow = body.Width < 480;
            footer.RowSpacing = narrow ? 6 : 0;
            footer.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 2, GridUnitType.Star);
            Grid.SetColumnSpan(skip, narrow ? 3 : 1);
            Grid.SetRow(nav, narrow ? 1 : 0);
            Grid.SetRow(action, narrow ? 1 : 0);
            double maxHeight = Math.Clamp(sender.Size.Height - (narrow ? 390 : 312), 108, 462);
            if (mods.Length == 0) pages.MaxHeight = maxHeight;
            else pages.Height = maxHeight;
        }
        Resize(root, null);
        UpdatePage();
        UpdateSummary();
        LauncherCornerStyle.Sweep(body, theme.Rounded);
        var dialog = LauncherDialog.Create(root, theme, heading.Text, body, defaultButton: ContentDialogButton.None);
        dialog.Title = titleRow;
        dialog.Resources["ContentDialogMaxWidth"] = mods.Length == 0 ? 620d : 824d;
        AutomationProperties.SetAutomationId(dialog, "RepositoryExtrasDialog");
        dialog.Opened += (_, _) => action.Focus(FocusState.Programmatic);
        RepositoryExtrasSelection? result = null;
        close.Click += (_, _) => dialog.Hide();
        body.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape || args.Handled) return;
            args.Handled = true;
            dialog.Hide();
        };
        nav.Click += (_, _) =>
        {
            if (split && showMods) { showMods = false; UpdatePage(); return; }
            result = new(RepositoryExtrasDialogAction.SkipAllTemporary, [], items);
            dialog.Hide();
        };
        skip.Click += (_, _) =>
        {
            result = new(RepositoryExtrasDialogAction.DownloadSelected, [], items, RememberChoice: true);
            dialog.Hide();
        };
        action.Click += (_, _) =>
        {
            if (split && !showMods)
            {
                showMods = true;
                UpdatePage();
                return;
            }
            var selected = Selected();
            var ids = selected.Select(i => i.Extra.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            result = new(RepositoryExtrasDialogAction.DownloadSelected, selected,
                items.Where(i => !ids.Contains(i.Extra.Id)).ToArray(), remember.IsChecked == true);
            dialog.Hide();
        };

        token.ThrowIfCancellationRequested();
        root.Changed += Resize;
        try
        {
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "launch", () => root.Content != null, token) is null)
                result = null;
        }
        finally { root.Changed -= Resize; }
        token.ThrowIfCancellationRequested();
        // Closing, Escape and a lost presenter never submit a choice or opt out.
        return result ?? new(RepositoryExtrasDialogAction.Interrupted, [], items);
    }
}
