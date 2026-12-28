using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private sealed record PackRow(PackComponent Component, CheckBox Pick, Control? Policy, CheckBox? Repair,
        Border Thumbnail, TextBlock State, StackPanel Panel);

    private async Task<PackChoice?> ChoosePackComponentsAsync(WorkshopItem item, ModTargetBuild target,
        WorkshopInstalledRecord? previous, string? block, Func<bool> current)
    {
        var pack = item.Pack!;
        var installed = (previous?.PackComponents ?? []).ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var selected = pack.Components.Where(c => (c.Required && block is null) || installed.ContainsKey(c.Id))
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pinned = installed.Values.Where(c => c.Pinned)
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = pack.Components.Where(c => installed.TryGetValue(c.Id, out var prior) && !prior.Pinned &&
                string.Equals(prior.SkippedSha256, c.Sha256, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = new PackChoice([.. selected], [.. pinned], [.. skipped], false, false);
        var repair = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool animate = _animateDetails && !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var body = new StackPanel { Spacing = 8 };
        var rows = new List<PackRow>();
        var list = new StackPanel { Spacing = 4 };
        var gallery = new ItemsWrapGrid
        {
            ItemWidth = 192,
            ItemHeight = 182,
            Orientation = Orientation.Horizontal,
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

        body.Children.Add(Note($"{target.Repo} · {target.Version}\n{target.Directory}"));
        if (block is not null) body.Children.Add(LauncherDialog.Text(block, DialogTheme));
        if (pack.Layout == "ursa-v1" && block is null)
            body.Children.Add(LauncherDialog.Text(PackText(
                "核心包含 DLL、ASI 插件和激活工具。安装时不会运行它们。启动游戏时可能加载插件。",
                "核心包含 DLL、ASI 外掛程式與啟用工具。安裝時不會執行這些程式。啟動遊戲時可能載入外掛程式。",
                "The core includes DLLs, an ASI plugin and an activator. Installation runs none of them. The game may load plugins at launch.",
                "コアには DLL、ASI プラグイン、認証ツールが含まれます。インストール時に実行されません。ゲーム起動時にプラグインが読み込まれる場合があります。"),
                DialogTheme));
        if (item.BackupNotice)
            body.Children.Add(LauncherDialog.Text(item.LocalizedBackupNotice(_language,
                T("workshopBackupNoticeDefault", "建议先备份存档。")), DialogTheme));
        var retired = installed.Values.Where(record => !selected.Contains(record.Id)).Select(record => record.Id).ToArray();
        if (retired.Length > 0)
            body.Children.Add(Note(PackText("继续保留已下架组件 ", "繼續保留已下架元件 ",
                "Keeping delisted components ", "配布終了のため維持 ") + string.Join(" / ", retired)));
        if (CanShowPackActivation(item))
            body.Children.Add(Note(PackText("首次使用需联网激活。所有组件共用本机授权。", "首次使用需連線啟用。所有元件共用本機授權。",
                "First use requires online activation. All components share this device’s license.",
                "初回はオンライン認証が必要です。全コンポーネントで本機の認証を共有します。")));
        var summary = LauncherDialog.Text("", DialogTheme);
        AutomationProperties.SetAutomationId(summary, "WorkshopPackSummary");
        body.Children.Add(summary);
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
        if (pack.Components.Count > 4) controls.Children.Add(query);
        if (pack.Components.Count(c => !c.Required) > 1 && block is null) controls.Children.Add(all);
        controls.Children.Add(list);
        controls.Children.Add(gallery);
        body.Children.Add(controls);

        bool galleryMode = false;
        var viewMode = new ToggleButton
        {
            Content = PackText("图廊视图", "圖廊檢視", "Gallery view", "ギャラリー表示"),
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 0,
        };
        AutomationProperties.SetAutomationId(viewMode, "WorkshopPackGalleryToggle");
        AutomationProperties.SetName(viewMode, (string)viewMode.Content);
        if (animate) LauncherButtonMotion.AttachFade(viewMode);
        controls.Children.Insert(0, viewMode);

        string lockLabel = PackText("锁定当前版本", "鎖定目前版本", "Pin current version", "現在の版に固定");
        var remove = Option("Uninstall", PackText("卸载此构建上的整个模组包", "解除安裝此版本上的整個模組包",
            "Uninstall the entire pack from this build", "このビルドからパック全体を削除"), false);
        if (previous is not null) body.Children.Add(remove);
        var warning = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        AutomationProperties.SetAutomationId(warning, "WorkshopPackWarning");
        body.Children.Add(warning);
        var footer = Note("");
        body.Children.Add(footer);
        var dialog = WorkshopForm("WorkshopPackComponents", item.LocalizedTitle(_language), body,
            T("workshopInstall", "安装"), previous is { Enabled: true } && CanShowPackActivation(item)
                ? PackActivationLabel(item) : null);

        foreach (var component in pack.Components)
        {
            string name = component.LocalizedTitle(_language);
            var pick = Option("Pick_" + component.Id, name, selected.Contains(component.Id));
            var details = Note("");
            details.Margin = new Thickness(32, 0, 0, 4);
            var thumbnail = new Border
            {
                Width = 180,
                Height = 101,
                Margin = new Thickness(0, 0, 0, 6),
                Background = _lineBrush,
                CornerRadius = new CornerRadius(6),
                Child = new FontIcon
                {
                    Glyph = "\uE7B3",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 26,
                    Foreground = _mutedBrush,
                },
            };
            AutomationProperties.SetName(thumbnail, name + " · " + PackText("预览图", "預覽圖", "preview", "プレビュー"));
            var panel = new StackPanel { MinHeight = 48, Children = { thumbnail, pick, details } };
            Control? policy = null;
            CheckBox? restore = null;
            if (installed.TryGetValue(component.Id, out var installedPart) && block is null)
            {
                if (!string.Equals(installedPart.Sha256, component.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    skipped.Contains(component.Id))
                {
                    // One selector makes skipping this digest and pinning the installed version mutually exclusive.
                    var update = new LauncherComboBox
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
                        ItemsSource = new[]
                        {
                            PackText("跟随模组包更新", "隨模組包更新", "Follow pack updates", "パックに合わせて更新"),
                            PackText("跳过此版本", "略過此版本", "Skip this version", "この版をスキップ") + $" · v{component.Version}",
                            lockLabel
                        },
                        SelectedIndex = pinned.Contains(component.Id) ? 2 : skipped.Contains(component.Id) ? 1 : 0
                    };
                    AutomationProperties.SetAutomationId(update, "WorkshopPackUpdate_" + component.Id);
                    AutomationProperties.SetName(update, name + " · " +
                        PackText("更新策略", "更新策略", "Update preference", "更新方法"));
                    update.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(update, _rounded);
                    update.SelectionChanged += (_, _) =>
                    {
                        if (update.SelectedIndex < 0) return;
                        if (update.SelectedIndex == 2) pinned.Add(component.Id); else pinned.Remove(component.Id);
                        if (update.SelectedIndex == 1) skipped.Add(component.Id); else skipped.Remove(component.Id);
                        Refresh();
                    };
                    policy = update;
                }
                else
                {
                    var pin = Option("Pin_" + component.Id, lockLabel, pinned.Contains(component.Id));
                    AutomationProperties.SetName(pin, name + " · " + lockLabel);
                    pin.Click += (_, _) =>
                    {
                        if (pin.IsChecked == true) pinned.Add(component.Id); else pinned.Remove(component.Id);
                        Refresh();
                    };
                    policy = pin;
                    string repairLabel = PackText("修复缺失文件", "修復遺失檔案", "Repair missing files", "不足ファイルを修復");
                    restore = Option("Repair_" + component.Id, repairLabel, false);
                    restore.Margin = new Thickness(32, 0, 0, 0);
                    AutomationProperties.SetName(restore, name + " · " + repairLabel);
                    restore.Click += (_, _) =>
                    {
                        if (restore.IsChecked == true) repair.Add(component.Id); else repair.Remove(component.Id);
                        Refresh();
                    };
                    panel.Children.Add(restore);
                }
                policy.Margin = new Thickness(32, 0, 0, 4);
                panel.Children.Add(policy);
            }
            pick.Click += (_, _) =>
            {
                if (pick.IsChecked == true) selected.Add(component.Id); else selected.Remove(component.Id);
                Refresh();
            };
            rows.Add(new(component, pick, policy, restore, thumbnail, details, panel));
            list.Children.Add(panel);
            if (animate) LauncherButtonMotion.AttachFade(panel);
        }
        PackChoice? choice = null;
        void SetGalleryMode(bool enabled)
        {
            if (galleryMode == enabled) return;
            galleryMode = enabled;
            foreach (var row in rows)
            {
                if (enabled)
                {
                    list.Children.Remove(row.Panel);
                    if (!gallery.Children.Contains(row.Panel)) gallery.Children.Add(row.Panel);
                    row.Panel.Width = 180;
                    row.Thumbnail.Visibility = Visibility.Visible;
                    EnsurePackThumbnailAsync(item, row.Component, row.Thumbnail);
                }
                else
                {
                    gallery.Children.Remove(row.Panel);
                    if (!list.Children.Contains(row.Panel)) list.Children.Add(row.Panel);
                    row.Panel.Width = double.NaN;
                    row.Thumbnail.Visibility = Visibility.Collapsed;
                }
            }
            list.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            gallery.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }
        viewMode.Checked += (_, _) => { SetGalleryMode(true); Refresh(); };
        viewMode.Unchecked += (_, _) => { SetGalleryMode(false); Refresh(); };

        async void EnsurePackThumbnailAsync(WorkshopItem packItem, PackComponent component, Border frame)
        {
            if (component.ImageUrl is not { } imageUrl || frame.Tag is true) return;
            frame.Tag = true;
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                var bitmap = await PreviewBitmapAsync(packItem with { PreviewImage = imageUrl }, attempt.Token);
                if (bitmap is null || attempt.IsCancellationRequested || !frame.IsLoaded) return;
                var image = new Image { Source = bitmap, Stretch = Stretch.UniformToFill, Opacity = 0 };
                frame.Child = image;
                if (_animateDetails)
                {
                    var fade = new DoubleAnimation { From = 0, To = 1,
                        Duration = TimeSpan.FromMilliseconds(167),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                    Storyboard.SetTarget(fade, image);
                    Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
                    var storyboard = new Storyboard();
                    storyboard.Children.Add(fade);
                    storyboard.Begin();
                }
                else image.Opacity = 1;
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or
                ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
            {
                // Keep the icon fallback. Artwork is optional and never blocks installation.
            }
        }
        void Refresh()
        {
            bool uninstall = previous is not null && remove.IsChecked == true;
            controls.Visibility = uninstall ? Visibility.Collapsed : Visibility.Visible;
            string search = query.Text.Trim();
            choice = null;
            warning.IsOpen = false;
            footer.Text = summary.Text = "";
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = !uninstall && repair.Count == 0 && selected.SetEquals(original.Selected) &&
                pinned.SetEquals(original.Pinned) && skipped.SetEquals(original.Skipped);
            dialog.PrimaryButtonText = uninstall ? T("workshopUninstall", "卸载") :
                previous is null ? T("workshopInstall", "安装") : PackText("应用", "套用", "Apply", "適用");
            if (uninstall)
            {
                summary.Text = string.Format(PackText("将移除 {0} 个组件。保留本机授权文件。", "將移除 {0} 個元件。保留本機授權檔案。",
                    "Remove all {0} components. Keep the local license.", "全 {0} 項目を削除します。本機の認証ファイルは保持されます。"), installed.Count);
                choice = new([], [], [], true, false);
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }

            WorkshopPackPlan? plan = null;
            if (block is null)
            {
                try
                {
                    plan = WorkshopPackPlanner.Plan(pack, previous, selected, pinned, _language, skipped, repair);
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
                row.Pick.IsEnabled = block is null && !c.Required && !dependency;
                if (row.Repair != null) row.Repair.IsEnabled = included;
                if (row.Policy is not null)
                {
                    row.Policy.IsEnabled = included;
                    if (row.Policy is CheckBox pin) pin.IsChecked = locked;
                }
                var labels = new List<string>();
                if (c.Group.Length != 0) labels.Add(c.Group);
                if (c.Required) labels.Add(PackText("必选", "必選", "Required", "必須"));
                else if (dependency) labels.Add(PackText("自动依赖", "自動相依", "Dependency", "依存項目"));
                if (prior is not null && !included) labels.Add(PackText("将移除", "將移除", "Remove", "削除予定"));
                else if (prior is not null && !locked && !repair.Contains(c.Id) && plan?.Downloads.Contains(c) == true)
                    labels.Add($"v{prior.Version} → v{c.Version}");
                else if (prior is not null) labels.Add(T("workshopModRepoInstalled", "已安装") + " v" + prior.Version);
                else labels.Add("v" + c.Version);
                if (prior is null || plan?.Downloads.Contains(c) == true) labels.Add(LauncherPaths.FormatBytes(c.SizeBytes));
                if (c.Replaces.Length > 0) labels.Add(PackText("替换 ", "取代 ", "Replaces ", "置換対象 ") + c.Replaces);
                row.State.Text = string.Join(" · ", labels);
                AutomationProperties.SetHelpText(row.Pick, row.State.Text);
                row.Panel.Visibility = search.Length == 0 || MatchesPackSearch(c, search) ? Visibility.Visible : Visibility.Collapsed;
                row.Thumbnail.Visibility = galleryMode ? Visibility.Visible : Visibility.Collapsed;
                if (galleryMode) EnsurePackThumbnailAsync(item, c, row.Thumbnail);
            }
            var visible = rows.Where(r => !r.Component.Required && r.Panel.Visibility == Visibility.Visible).ToArray();
            all.IsEnabled = visible.Length > 0;
            all.IsChecked = visible.Length > 0 && visible.All(r => selected.Contains(r.Component.Id));
            if (plan is null) return;
            summary.Text = string.Format(PackText("已选 {0} 项 · 下载 {1} · 保留 {2} 项", "已選 {0} 項 · 下載 {1} · 保留 {2} 項",
                "{0} selected · Download {1} · Keep {2}", "{0} 件選択 · ダウンロード {1} · 維持 {2} 件"),
                effective.Count, LauncherPaths.FormatBytes(plan.Downloads.Sum(c => c.SizeBytes)), plan.Retained.Count);
            if (plan.Removed.Count > 0)
            {
                warning.IsOpen = true;
                warning.Message = PackText("将移除 ", "將移除 ", "Remove ", "削除予定 ") + string.Join(" / ",
                    plan.Removed.Select(old => pack.Components.FirstOrDefault(c =>
                        c.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase))?.LocalizedTitle(_language) ?? old.Id));
            }
            if (rows.All(row => row.Panel.Visibility != Visibility.Visible))
                footer.Text = T("workshopEmpty", "没有匹配项");
            else if (rows.Count > 4) footer.Text = summary.Text;
            choice = new([.. selected], [.. plan.Pinned], [.. skipped.Where(effective.Contains)], false, false,
                [.. repair.Where(effective.Contains)]);
            dialog.IsPrimaryButtonEnabled = plan.Downloads.Count != 0 || plan.Removed.Count != 0 ||
                !plan.Pinned.SetEquals(original.Pinned) || !skipped.SetEquals(original.Skipped);
        }
        query.TextChanged += (_, _) => Refresh();
        remove.Click += (_, _) => Refresh();
        all.Click += (_, _) =>
        {
            foreach (var row in rows.Where(r => !r.Component.Required && r.Panel.Visibility == Visibility.Visible))
                if (all.IsChecked == true) selected.Add(row.Component.Id); else selected.Remove(row.Component.Id);
            Refresh();
        };
        Refresh();
        LauncherCornerStyle.Sweep(body, _rounded);
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current);
        if (result == ContentDialogResult.Secondary && dialog.IsSecondaryButtonEnabled)
            return original with { Activate = true };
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
