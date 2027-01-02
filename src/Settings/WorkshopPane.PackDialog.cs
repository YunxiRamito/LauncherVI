using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private sealed record PackRow(PackComponent Component, CheckBox Pick, LauncherComboBox? Policy, Button? Repair,
        Border Thumbnail, TextBlock State, Grid Panel, StackPanel Preferences);

    private static WorkshopPack InstalledPackView(WorkshopPack catalog, WorkshopInstalledRecord installation)
    {
        // The new catalogue supplies display names only. Unknown required flags
        // from earlier ledgers are never interpreted as permission to remove files.
        var names = catalog.Components.ToDictionary(c => c.Id, c => c.Titles, StringComparer.OrdinalIgnoreCase);
        if (WorkshopPackPlanner.RetiresUrsaX2(catalog, installation))
            names["ursa_x2"] = new Dictionary<string, string>
            {
                ["zh-CN"] = "小鹏汇天 X2", ["zh-TW"] = "小鵬匯天 X2", ["en"] = "XPeng X2", ["ja"] = "XPeng X2"
            };
        var rows = installation.PackComponents!.Select((part, index) => new PackComponent(
            part.Id, part.Version, names.GetValueOrDefault(part.Id) ?? new Dictionary<string, string>(),
            index == 0 || part.Required != false, "", "", 0, part.Sha256, part.Requires, "", part.MinCoreVersion)).ToArray();
        return new WorkshopPack(installation.PackLayout!, rows, "");
    }

    private async Task<PackChoice?> ChoosePackComponentsAsync(WorkshopItem item, ModTargetBuild target,
        WorkshopInstalledRecord? previous, string? block, Func<bool> current, PackManageAction action,
        bool localOnly, bool keepInstalled, Func<CancellationToken, Task<UrsaActivation.Result>>? checkLicense = null)
    {
        var pack = localOnly ? InstalledPackView(item.Pack!, previous!) : item.Pack!;
        bool editable = block is null || localOnly;
        var installed = (previous?.PackComponents ?? []).ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var selected = pack.Components.Where(c => (c.Required && block is null) || installed.ContainsKey(c.Id))
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pinned = installed.Values.Where(c => c.Pinned)
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = pack.Components.Where(c => !localOnly && installed.TryGetValue(c.Id, out var prior) && !prior.Pinned &&
                string.Equals(prior.SkippedSha256, c.Sha256, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = new PackChoice([.. selected], [.. pinned], [.. skipped], false);
        // Missing files are checked once off the dispatcher. Repair opens its own confirmation
        // and never commits a selection change or follows pending updates.
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!localOnly && block is null && previous is not null)
        {
            missing = await Task.Run(() => installed.Values
                .Where(c => LauncherWorkshopStore.NeedsPackRepair(previous, c))
                .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase), _lifetime);
            if (!current()) return null;
        }
        string? repairId = null;
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        bool animate = CardMotionEnabled && !highContrast;
        var body = new StackPanel { Spacing = 7 };
        using var dialogLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var rows = new List<PackRow>();
        var list = new StackPanel { Spacing = 4 };
        // An ItemsWrapGrid needs an items owner and a fixed item height. Installed
        // rows can include a policy selector and repair action, so measure each row.
        var gallery = new Grid
        {
            ColumnSpacing = 12,
            RowSpacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(gallery, "WorkshopPackGallery");
        if (animate)
        {
            list.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition(), new AddDeleteThemeTransition() };
            gallery.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition(), new AddDeleteThemeTransition() };
            body.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition() };
        }

        TextBlock Note(string text) => new()
        {
            Text = text, FontSize = 12, Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap
        };
        CheckBox Option(string id, string name, bool check)
        {
            var box = new CheckBox
            {
                Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontSize = 14 },
                IsChecked = check, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
            };
            AutomationProperties.SetAutomationId(box, "WorkshopPack" + id);
            AutomationProperties.SetName(box, name);
            return box;
        }

        string targetName = string.Join(" · ", new[] { target.Repo, target.Version, target.BuildId }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        string folder = target.Directory;
        if (folder.Length > 46 && System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } leaf)
            folder = System.IO.Path.Combine(System.IO.Path.GetPathRoot(folder) ?? "", "…", leaf);
        var location = Note("");
        void UpdateLocation(bool checking = false)
        {
            string caption = targetName;
            if (!checking && previous is not null && PackLicenses.PackLicenseLabel(previous, _language) is { Length: > 0 } license)
                caption += "   ·   " + PackText("本机授权", "本機授權", "Device license", "この端末の認証") + " " + license;
            location.Text = caption + "   ·   " + folder;
            AutomationProperties.SetName(location, caption + " · " + target.Directory);
        }
        UpdateLocation();
        location.MaxLines = 1;
        location.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(location, target.Directory);
        body.Children.Add(location);
        if (block is not null) body.Children.Add(LauncherDialog.Text(block, DialogTheme));
        if (pack.Layout == "ursa-v2" && block is null && !localOnly)
            body.Children.Add(LauncherDialog.Text(PackText(
                "安装时不会运行插件或激活工具。游戏启动时可能加载插件。散装旧内核会移至 ursa_data/backup_legacy 备份。公版测试服无需卡密，单机授权可在管理组件中激活。",
                "安裝時不會執行外掛程式或啟用工具。遊戲啟動時可能載入外掛程式。散裝舊核心會移至 ursa_data/backup_legacy 備份。公版測試服無需卡密，單機授權可在管理元件中啟用。",
                "Installation does not run plugins or the activator. The game may load plugins at launch. Unmanaged legacy cores move to ursa_data/backup_legacy. The public test server needs no key. Activate single-player in Manage components.",
                "インストール中にプラグインや認証ツールは実行されません。ゲーム起動時にプラグインが読み込まれる場合があります。未登録の旧コアは ursa_data/backup_legacy に移動します。公開テストサーバーにキーは不要です。シングルプレイの認証は構成の管理から行えます。"),
                DialogTheme));
        bool migrating = block is null && WorkshopPackPlanner.ChangesUrsaLayout(item.Pack!, previous) &&
            LauncherWorkshopStore.IsolatedUrsaCore(item.Pack!.Components[0].Version);
        bool retireX2 = migrating && !localOnly && WorkshopPackPlanner.RetiresUrsaX2(pack, previous);
        if (migrating && localOnly)
            body.Children.Add(Note(PackText(
                "新版车型需要新核心。要升级，请解除组件锁定，再选择「更新」。",
                "新版車款需要新核心。若要升級，請解除元件鎖定，再選擇「更新」。",
                "New vehicles require the new core. Unpin components here, then choose Update.",
                "新しい車両には新しいコアが必要です。構成の固定を解除してから「更新」を選んでください。")));
        if (pack.Layout == "ursa-v1" && block is null && previous is null)
            body.Children.Add(LauncherDialog.Text(PackText(
                "核心包含原生插件，游戏启动时可能加载这些插件。",
                "核心包含原生外掛程式，遊戲啟動時可能載入這些外掛程式。",
                "The core includes native plugins that the game may load at launch.",
                "コアにはゲーム起動時に読み込まれる可能性があるネイティブプラグインが含まれています。"),
                DialogTheme));
        if (!localOnly && item.BackupNotice)
            body.Children.Add(LauncherDialog.Text(item.LocalizedBackupNotice(_language,
                T("workshopBackupNoticeDefault", "建议先备份存档。")), DialogTheme));
        var retired = installed.Values.Where(record => !selected.Contains(record.Id) &&
            !(retireX2 && record.Id.Equals("ursa_x2", StringComparison.OrdinalIgnoreCase))).Select(record => record.Id).ToArray();
        if (retired.Length > 0)
            body.Children.Add(Note(PackText("继续保留已下架组件 ", "繼續保留已下架元件 ",
                "Keeping delisted components ", "配布終了のため維持 ") + string.Join(" / ", retired)));
        if (pack.Layout == "ursa-v1" && CanShowPackActivation(item) && block is null && !localOnly)
            body.Children.Add(Note(WorkshopPackActivation.Notice(pack, _language)));
        var summary = LauncherDialog.Text("", DialogTheme);
        AutomationProperties.SetAutomationId(summary, "WorkshopPackSummary");
        body.Children.Add(summary);
        var pending = Note("");
        AutomationProperties.SetAutomationId(pending, "WorkshopPackPending");
        body.Children.Add(pending);
        var controls = new StackPanel { Spacing = 4 };
        var query = new TextBox
        {
            PlaceholderText = PackText("搜索组件或分组", "搜尋元件或群組", "Search components or groups", "コンポーネントやグループを検索"),
            MaxLength = 120
        };
        AutomationProperties.SetAutomationId(query, "WorkshopPackSearch");
        AutomationProperties.SetName(query, query.PlaceholderText);
        var all = Option("SelectVisible", PackText("选择所有可见的可选组件", "選取所有可見的選用元件",
            "Select all visible optional components", "表示中の任意項目をすべて選択"), false);
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (pack.Components.Count > 4) toolbar.Children.Add(query);
        controls.Children.Add(toolbar);
        if (pack.Components.Count(c => !c.Required) > 1 && editable) controls.Children.Add(all);
        var viewport = LauncherDialog.Scroll(new StackPanel { Spacing = 8, Children = { list, gallery } });
        viewport.Padding = new Thickness(0, 0, 10, 0);
        AutomationProperties.SetAutomationId(viewport, "WorkshopPackViewport");
        controls.Children.Add(viewport);
        bool canCheck = checkLicense is not null && action != PackManageAction.Online &&
            block is null && previous is { Enabled: true } && CanShowPackActivation(item);
        var editor = canCheck ? new ContentControl
        {
            Content = controls, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch
        } : null;
        body.Children.Add(editor is null ? controls : editor);

        bool galleryMode = false;
        var viewMode = new ToggleButton
        {
            Content = PackText("图片画廊", "圖片畫廊", "Gallery", "ギャラリー"),
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 0, MinHeight = 32,
        };
        AutomationProperties.SetAutomationId(viewMode, "WorkshopPackGalleryToggle");
        AutomationProperties.SetName(viewMode, (string)viewMode.Content);
        if (animate) LauncherButtonMotion.AttachFade(viewMode);
        Grid.SetColumn(viewMode, 1);
        if (pack.Components.Any(c => c.ImageUrl is not null)) toolbar.Children.Add(viewMode);
        if (toolbar.Children.Count == 0) toolbar.Visibility = Visibility.Collapsed;

        string lockLabel = PackText("锁定当前版本", "鎖定目前版本", "Pin current version", "現在の版に固定");
        var remove = Option("Uninstall", PackText("卸载此构建上的整个模组包", "解除安裝此版本上的整個模組包",
            "Uninstall the entire pack from this build", "このビルドからパック全体を削除"), false);
        if (previous is not null && action != PackManageAction.Online) body.Children.Add(remove);
        var warning = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        AutomationProperties.SetAutomationId(warning, "WorkshopPackWarning");
        body.Children.Add(warning);
        var footer = Note("");
        footer.Visibility = Visibility.Collapsed;
        body.Children.Add(footer);
        var dialog = WorkshopForm("WorkshopPackComponents", item.LocalizedTitle(_language), body,
            T("workshopInstall", "安装"), canCheck ? PackActivationLabel(item) : null);
        bool checkingLicense = false;
        Task? checkTask = null;
        dialog.Resources["ContentDialogMaxWidth"] = 804d;
        if (!highContrast)
        {
            foreach (string state in new[] { "", "PointerOver", "Pressed" })
                foreach (string property in new[] { "Background", "BorderBrush", "Foreground" })
                    viewMode.Resources["ToggleButton" + property + "Checked" + state] =
                        dialog.Resources["AccentButton" + property + state];
        }
        var root = dialog.XamlRoot;
        void FitViewport()
        {
            // Leave room for the native title and actions. The warning and summary
            // may wrap after a selection change, especially with larger text.
            double surrounding = body.ActualHeight > 0 ? body.ActualHeight - viewport.ActualHeight : 186;
            double height = Math.Clamp(root.Size.Height - 203 - surrounding, 112, 526);
            if (Math.Abs(viewport.MaxHeight - height) > 1) viewport.MaxHeight = height;
        }
        body.SizeChanged += (_, _) => FitViewport();
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            body.Width = Math.Clamp(sender.Size.Width - 112, 180, 720);
            FitViewport();
            LayoutRows();
        }

        var updateIds = previous is not null && action is (PackManageAction.Update or PackManageAction.Online) && block is null
            ? WorkshopPackPlanner.ComponentUpdates(pack, previous).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var component in pack.Components.OrderByDescending(c => updateIds?.Contains(c.Id) == true))
        {
            string name = component.LocalizedTitle(_language);
            var pick = Option("Pick_" + component.Id, name, selected.Contains(component.Id));
            var details = Note("");
            details.Margin = new Thickness(32, 0, 0, 4);
            var thumbnail = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, Height = 105,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 6),
                Background = _lineBrush,
                CornerRadius = new CornerRadius(6),
                Child = new SymbolIcon(Symbol.Pictures) { Foreground = _mutedBrush },
            };
            thumbnail.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Width > 0 && args.NewSize.Width != args.PreviousSize.Width)
                    thumbnail.Height = Math.Clamp(args.NewSize.Width * 9 / 16, 84, 144);
            };
            AutomationProperties.SetName(thumbnail, name + " · " + PackText("预览图", "預覽圖", "preview", "プレビュー"));
            var identity = new StackPanel { Children = { thumbnail, pick, details } };
            var preferences = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var panel = new Grid
            {
                ColumnSpacing = 8, MinHeight = 48, BorderBrush = _lineBrush,
                Children = { identity, preferences }
            };
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            LauncherComboBox? policy = null;
            Button? restore = null;
            if (installed.TryGetValue(component.Id, out var installedPart) && editable)
            {
                // Keep the same control and the same first two choices for every installation.
                // A skip is meaningful only for a specific replacement archive.
                bool replacement = !localOnly && !string.Equals(installedPart.Sha256, component.Sha256,
                    StringComparison.OrdinalIgnoreCase);
                var options = new List<string>
                {
                    PackText("跟随模组包更新", "隨模組包更新", "Follow pack updates", "パックに合わせて更新"),
                    lockLabel
                };
                if (replacement || skipped.Contains(component.Id))
                    options.Add(PackText("跳过此版本", "略過此版本", "Skip this version", "この版をスキップ") + $" · v{component.Version}");
                var update = new LauncherComboBox
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
                    ItemsSource = options,
                    SelectedIndex = pinned.Contains(component.Id) ? 1 : skipped.Contains(component.Id) ? 2 : 0
                };
                AutomationProperties.SetAutomationId(update, "WorkshopPackUpdate_" + component.Id);
                AutomationProperties.SetName(update, name + " · " +
                    PackText("更新策略", "更新策略", "Update preference", "更新方法"));
                update.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(update, _rounded);
                update.SelectionChanged += (_, _) =>
                {
                    if (update.SelectedIndex < 0) return;
                    if (update.SelectedIndex == 1) pinned.Add(component.Id); else pinned.Remove(component.Id);
                    if (update.SelectedIndex == 2) skipped.Add(component.Id); else skipped.Remove(component.Id);
                    Refresh();
                };
                policy = update;
                if (!replacement && missing.Contains(component.Id))
                {
                    string repairLabel = PackText("修复缺失文件", "修復遺失檔案", "Repair missing files", "不足ファイルを修復");
                    restore = new Button
                    {
                        Content = repairLabel, Margin = new Thickness(0, 0, 0, 4), MinWidth = 0,
                        Style = Resources["WorkshopSecondaryButtonStyle"] as Style
                    };
                    AutomationProperties.SetAutomationId(restore, "WorkshopPackRepair_" + component.Id);
                    AutomationProperties.SetName(restore, name + " · " + repairLabel);
                    restore.Click += (_, _) => { repairId = component.Id; dialog.Hide(); };
                    preferences.Children.Add(restore);
                }
                preferences.Children.Add(policy);
            }
            pick.Click += (_, _) =>
            {
                if (pick.IsChecked == true) selected.Add(component.Id); else selected.Remove(component.Id);
                Refresh();
            };
            thumbnail.Tapped += (_, e) =>
            {
                if (!pick.IsEnabled) return;
                if (!selected.Add(component.Id)) selected.Remove(component.Id);
                e.Handled = true;
                Refresh();
            };
            if (preferences.Children.Count == 0) preferences.Visibility = Visibility.Collapsed;
            rows.Add(new(component, pick, policy, restore, thumbnail, details, panel, preferences));
            list.Children.Add(panel);
            if (animate) LauncherButtonMotion.AttachFade(panel);
        }
        PackChoice? choice = null;
        // A required component without artwork (for example the core) stays
        // in a compact row above the picture grid, with its own update controls.
        bool IsTile(PackRow row) => galleryMode && !(row.Component.Required && row.Component.ImageUrl is null);
        void LayoutRows()
        {
            foreach (var row in rows)
            {
                bool tile = IsTile(row);
                bool inline = !tile && body.Width >= 500;
                var settings = row.Preferences;
                Grid.SetRow(settings, inline ? 0 : 1);
                Grid.SetColumn(settings, inline ? 1 : 0);
                settings.Width = inline ? 206 : double.NaN;
                settings.Margin = inline ? new Thickness(0) : new Thickness(tile ? 0 : 32, 2, 0, 0);
                row.State.Margin = new Thickness(tile ? 0 : 32, 0, 0, 4);
                row.Panel.Padding = tile ? new Thickness(7) : new Thickness(2, 1, 2, 5);
                row.Panel.BorderThickness = tile ? new Thickness(1) : new Thickness(0, 0, 0, 1);
                row.Panel.CornerRadius = new CornerRadius(tile && _rounded ? 7 : 0);
            }
        }
        void LayoutGallery()
        {
            if (!galleryMode) return;
            int columns = Math.Clamp((int)((gallery.ActualWidth + 12) / 218), 1, 3);
            if (columns != gallery.ColumnDefinitions.Count)
            {
                gallery.ColumnDefinitions.Clear();
                for (int i = 0; i < columns; ++i)
                    gallery.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            int count = 0;
            foreach (var row in rows.Where(r => IsTile(r) && r.Panel.Visibility == Visibility.Visible))
            {
                int line = count / columns;
                if (gallery.RowDefinitions.Count <= line)
                    gallery.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(row.Panel, line);
                Grid.SetColumn(row.Panel, count++ % columns);
            }
            while (gallery.RowDefinitions.Count > (count + columns - 1) / columns)
                gallery.RowDefinitions.RemoveAt(gallery.RowDefinitions.Count - 1);
        }
        gallery.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width) LayoutGallery();
        };
        void SetGalleryMode(bool enabled)
        {
            if (galleryMode == enabled) return;
            galleryMode = enabled;
            list.Children.Clear();
            gallery.Children.Clear();
            foreach (var row in rows)
                (IsTile(row) ? gallery.Children : list.Children).Add(row.Panel);
            LayoutRows();
            viewport.ChangeView(null, 0, null, disableAnimation: !animate);
        }
        viewMode.Checked += (_, _) => { SetGalleryMode(true); Refresh(); };
        viewMode.Unchecked += (_, _) => { SetGalleryMode(false); Refresh(); };

        async void EnsurePackThumbnailAsync(WorkshopItem packItem, PackComponent component, Border frame)
        {
            if (component.ImageUrl is not { } imageUrl || frame.Tag is true) return;
            frame.Tag = true;
            try
            {
                var bitmap = await PreviewBitmapAsync(packItem with { PreviewImage = imageUrl }, dialogLifetime.Token);
                if (bitmap is null || dialogLifetime.IsCancellationRequested || !current()) return;
                frame.Child = null;
                frame.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Uniform };
                if (animate)
                {
                    var fade = new DoubleAnimation { From = 0, To = 1,
                        Duration = TimeSpan.FromMilliseconds(167),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                    Storyboard.SetTarget(fade, frame);
                    Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
                    var storyboard = new Storyboard();
                    storyboard.Children.Add(fade);
                    storyboard.Begin();
                }
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or
                ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
            {
                // Keep the icon fallback. Artwork is optional and never blocks installation.
            }
        }
        void Refresh()
        {
            if (checkingLicense) return;
            bool uninstall = previous is not null && remove.IsChecked == true;
            controls.Visibility = uninstall ? Visibility.Collapsed : Visibility.Visible;
            string search = query.Text.Trim();
            choice = null;
            warning.IsOpen = false;
            footer.Text = summary.Text = "";
            footer.Visibility = Visibility.Collapsed;
            pending.Text = "";
            pending.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = false;
            bool unchanged = !uninstall && selected.SetEquals(original.Selected) &&
                pinned.SetEquals(original.Pinned) && skipped.SetEquals(original.Skipped);
            dialog.IsSecondaryButtonEnabled = unchanged;
            dialog.PrimaryButtonText = uninstall ? T("workshopUninstall", "卸载") :
                previous is null ? T("workshopInstall", "安装") : PackText("应用", "套用", "Apply", "適用");
            if (uninstall)
            {
                summary.Text = string.Format(PackText("将移除 {0} 个组件。", "將移除 {0} 個元件。",
                    "Remove all {0} components.", "全 {0} 項目を削除します。"), installed.Count);
                if (UrsaLicenseSession.IsUrsaInstallation(previous!))
                    summary.Text += " " + PackText("保留本机授权和车库存档。", "保留本機授權和車庫存檔。",
                        "Your license and garage saves will be kept.", "本機の認証とガレージのセーブデータは保持されます。");
                choice = new([], [], [], true);
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }

            WorkshopPackPlan? plan = null;
            if (editable)
            {
                try
                {
                    plan = localOnly
                        ? WorkshopPackPlanner.PlanInstalled(previous!, selected, pinned.Where(selected.Contains), _language)
                        : WorkshopPackPlanner.Plan(pack, previous, selected, pinned, _language, skipped, keepInstalled);
                }
                catch (InvalidOperationException ex)
                {
                    warning.Message = ex.Message;
                    warning.IsOpen = true;
                    summary.Text = ex.Message;
                }
            }
            // The plan includes transitive dependencies. Keep them distinct from explicit choices.
            var effective = plan is null ? selected : plan.Downloads.Select(c => c.Id)
                .Concat(plan.Retained.Select(c => c.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var c = row.Component;
                var prior = installed.GetValueOrDefault(c.Id);
                bool included = effective.Contains(c.Id);
                bool dependency = included && !selected.Contains(c.Id);
                bool locked = included && pinned.Contains(c.Id);
                row.Pick.IsChecked = included;
                row.Panel.BorderBrush = IsTile(row) && included ? _accentBrush : _lineBrush;
                row.Pick.IsEnabled = editable && !c.Required && !dependency;
                if (row.Repair != null) row.Repair.IsEnabled = included && unchanged;
                if (row.Policy is not null) row.Policy.IsEnabled = included;
                var labels = new List<string>();
                if (c.Group.Length != 0) labels.Add(c.Group);
                if (localOnly && prior?.Required == null)
                    labels.Add(PackText("保留", "保留", "Kept", "維持"));
                else if (c.Required) labels.Add(PackText("必选", "必選", "Required", "必須"));
                else if (dependency) labels.Add(PackText("自动依赖", "自動相依", "Dependency", "依存項目"));
                if (prior is not null && !included) labels.Add(PackText("将移除", "將移除", "Remove", "削除予定"));
                else if (prior is not null && !locked && plan?.Downloads.Contains(c) == true)
                    labels.Add($"v{prior.Version} → v{c.Version}");
                else if (prior is not null) labels.Add(T("workshopModRepoInstalled", "已安装") + " v" + prior.Version);
                else labels.Add("v" + c.Version);
                if (included && missing.Contains(c.Id))
                    labels.Add(PackText("文件缺失", "檔案遺失", "Files missing", "ファイル不足"));
                if (!localOnly && (prior is null || plan?.Downloads.Contains(c) == true))
                    labels.Add(LauncherPaths.FormatBytes(c.SizeBytes).Replace(' ', '\u00A0'));
                if (c.Replaces.Length > 0) labels.Add(PackText("替换 ", "取代 ", "Replaces ", "置換対象 ") + c.Replaces);
                row.State.Text = string.Join(" · ", labels);
                AutomationProperties.SetHelpText(row.Pick, row.State.Text);
                row.Panel.Visibility = search.Length == 0 || MatchesPackSearch(c, search) ? Visibility.Visible : Visibility.Collapsed;
                row.Thumbnail.Visibility = IsTile(row) ? Visibility.Visible : Visibility.Collapsed;
                if (IsTile(row) && row.Panel.Visibility == Visibility.Visible)
                    EnsurePackThumbnailAsync(item, c, row.Thumbnail);
            }
            list.Visibility = rows.Any(r => !IsTile(r) && r.Panel.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            gallery.Visibility = rows.Any(r => IsTile(r) && r.Panel.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            LayoutGallery();
            var visible = rows.Where(r => !r.Component.Required && r.Panel.Visibility == Visibility.Visible).ToArray();
            all.IsEnabled = visible.Length > 0;
            all.IsChecked = visible.Length > 0 && visible.All(r => selected.Contains(r.Component.Id));
            if (plan is null) return;
            summary.Text = localOnly
                ? string.Format(PackText("已安装 v{0} · 保留 {1} 项", "已安裝 v{0} · 保留 {1} 項",
                    "Installed v{0} · Keep {1}", "導入済み v{0} · {1} 件維持"), previous!.Version, plan.Retained.Count)
                : string.Format(PackText("已选 {0} 项 · 下载 {1} · 保留 {2} 项", "已選 {0} 項 · 下載 {1} · 保留 {2} 項",
                "{0} selected · Download {1} · Keep {2}", "{0} 件選択 · ダウンロード {1} · 維持 {2} 件"),
                effective.Count, LauncherPaths.FormatBytes(plan.Downloads.Sum(c => c.SizeBytes)), plan.Retained.Count);
            if (previous is not null)
            {
                var changes = plan.Downloads.Where(c => installed.ContainsKey(c.Id) || c.Required).ToArray();
                if (changes.Length > 0)
                {
                    pending.Text = PackText("将更新", "將更新", "Updates", "更新予定") + " · " +
                        string.Join(" / ", changes.Select(c => c.LocalizedTitle(_language)));
                    pending.Visibility = Visibility.Visible;
                }
                else if (action == PackManageAction.Update && updateIds is { Count: 0 } &&
                    plan.Downloads.Count == 0 && plan.Removed.Count == 0 && pinned.SetEquals(original.Pinned) &&
                    skipped.SetEquals(original.Skipped))
                {
                    pending.Text = PackText("当前没有待更新的组件。已锁定或跳过的版本保持不变。",
                        "目前沒有待更新的元件。已鎖定或略過的版本維持不變。",
                        "No pending component updates. Pinned and skipped versions are kept.",
                        "更新対象はありません。固定またはスキップした版は維持されます。");
                    pending.Visibility = Visibility.Visible;
                }
            }
            if (plan.Removed.Count > 0)
            {
                warning.IsOpen = true;
                warning.Message = PackText("将移除 ", "將移除 ", "Remove ", "削除予定 ") + string.Join(" / ",
                    plan.Removed.Select(old => retireX2 && old.Id.Equals("ursa_x2", StringComparison.OrdinalIgnoreCase)
                        ? PackText("小鹏汇天 X2（新版不再提供）", "小鵬匯天 X2（新版不再提供）",
                            "XPeng X2 (no longer included)", "XPeng X2（新版では提供終了）")
                        : pack.Components.FirstOrDefault(c =>
                            c.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase))?.LocalizedTitle(_language) ?? old.Id));
            }
            if (rows.All(row => row.Panel.Visibility != Visibility.Visible))
            {
                footer.Text = T("workshopEmpty", "没有匹配项");
                footer.Visibility = Visibility.Visible;
            }
            choice = new([.. selected], [.. plan.Pinned], [.. skipped.Where(effective.Contains)], false);
            dialog.IsPrimaryButtonEnabled = plan.Downloads.Count != 0 || plan.Removed.Count != 0 ||
                !plan.Pinned.SetEquals(original.Pinned) || !skipped.SetEquals(original.Skipped);
        }
        query.TextChanged += (_, _) =>
        {
            Refresh();
            viewport.ChangeView(null, 0, null, disableAnimation: !animate);
        };
        remove.Click += (_, _) => Refresh();
        all.Click += (_, _) =>
        {
            foreach (var row in rows.Where(r => !r.Component.Required && r.Panel.Visibility == Visibility.Visible))
                if (all.IsChecked == true) selected.Add(row.Component.Id); else selected.Remove(row.Component.Id);
            Refresh();
        };
        if (editor is not null)
        {
            var status = new InfoBar { IsClosable = false };
            AutomationProperties.SetAutomationId(status, "WorkshopPackActivation");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            body.Children.Insert(body.Children.IndexOf(editor), status);
            dialog.Closing += (_, args) =>
            {
                if (!args.Cancel && args.Result == ContentDialogResult.None) dialogLifetime.Cancel();
            };
            dialog.SecondaryButtonClick += (_, args) =>
            {
                // Checking a license does not commit or discard the component selection.
                args.Cancel = true;
                if (checkingLicense || !dialog.IsSecondaryButtonEnabled || dialogLifetime.IsCancellationRequested) return;
                checkTask = CheckInlineAsync();
            };

            async Task CheckInlineAsync()
            {
                checkingLicense = true;
                editor.IsEnabled = remove.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                UpdateLocation(checking: true);
                status.Severity = InfoBarSeverity.Informational;
                status.Message = WorkshopPackActivation.Checking(_language);
                status.IsOpen = true;
                UrsaActivation.Result result;
                try
                {
                    result = await checkLicense!(dialogLifetime.Token);
                }
                catch (OperationCanceledException) { result = new(UrsaActivation.Outcome.Changed); }
                catch (Exception) { result = new(UrsaActivation.Outcome.Failed); }
                if (dialogLifetime.IsCancellationRequested || !dialog.IsLoaded) return;
                checkingLicense = false;
                editor.IsEnabled = remove.IsEnabled = true;
                UpdateLocation();
                status.Severity = result.State == UrsaActivation.Outcome.Activated
                    ? InfoBarSeverity.Success : InfoBarSeverity.Error;
                status.Message = WorkshopPackActivation.Message(result, _language);
                Refresh();
            }
        }
        Resize(root, null);
        Refresh();
        LauncherCornerStyle.Sweep(body, _rounded);
        ContentDialogResult? result;
        root.Changed += Resize;
        try { result = await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current, _lifetime); }
        finally
        {
            root.Changed -= Resize;
            dialogLifetime.Cancel();
            if (checkTask is not null) await checkTask;
        }
        if (repairId is not null && previous is not null && current())
            return await ConfirmPackRepairAsync(item, target, previous, current, repairId);
        if (result != ContentDialogResult.Primary || !dialog.IsPrimaryButtonEnabled || choice is null) return null;
        // Filtering can hide previously cleared rows. Disclose every removal, even off screen.
        if (!choice.Uninstall && !warning.IsOpen) return choice;
        var review = new StackPanel { Spacing = 8 };
        review.Children.Add(LauncherDialog.Text(target.Directory, DialogTheme));
        review.Children.Add(LauncherDialog.Text(summary.Text, DialogTheme));
        if (!choice.Uninstall) review.Children.Add(LauncherDialog.Text(warning.Message, DialogTheme));
        var confirm = WorkshopForm("WorkshopPackReviewRemoval",
            PackText("确认移除组件", "確認移除元件", "Confirm component removal", "削除の確認"),
            review, dialog.PrimaryButtonText);
        return await LauncherDialog.TryShowSerializedAsync(confirm, "workshop", current) == ContentDialogResult.Primary
            ? choice : null;
    }
}
