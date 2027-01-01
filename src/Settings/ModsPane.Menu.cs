using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Globalization.NumberFormatting;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<WorkshopInstalledRecord, Task>? CheckUpdateAsync { get; set; }
    private bool _modActionBusy;

    private async Task RunModActionAsync(string action, Func<Task> handler)
    {
        if (_modActionBusy) return;
        _modActionBusy = true;
        try
        {
            if (action != "toggle") SoundRequested?.Invoke(this, "selected");
            await handler();
        }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Mod action {action} failed: {error.Message}");
            StatusText.Text = T("modsActionFailed", "无法完成操作，请检查模组文件后重试。");
        }
        finally { _modActionBusy = false; }
    }

    private StackPanel BuildModActions(string key, WorkshopInstalledRecord mod, ModHealth health,
        out Button update, out Button more)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right };
        const double height = 32;
        double width = _language switch { "en" => 84, "ja" => 70, _ => 56 };
        Button RowButton(string label, string id, bool accent = false)
        {
            var button = CreateActionButton(label, id + key, padding: new Thickness(4, 0, 4, 0), accent: accent);
            button.Height = height;
            button.Width = width;
            actions.Children.Add(button);
            return button;
        }

        bool isPack = IsPack(mod);
        if (isPack)
        {
            update = CreateActionButton("", "ModPackManage_" + key, padding: new Thickness(10, 3, 10, 3));
            update.MinHeight = height;
            update.MinWidth = 80;
            update.Click += async (_, _) => await RunModActionAsync("ManagePack", () =>
                OpenPackAsync(mod, HasUpdate(mod) ? PackManageAction.Update : PackManageAction.Manage));
            actions.Children.Add(update);
        }
        else
        {
            update = RowButton(T("workshopUpdate", "更新"), "ModUpdate_", accent: true);
            update.Click += async (_, _) =>
            {
                if (HasUpdate(mod) && CheckUpdateAsync is { } apply)
                    await RunModActionAsync("Update", () => apply(mod));
            };
        }
        if (!isPack && health != ModHealth.Ready)
        {
            var repair = RowButton(T("modsBulkRepair", "修复"), "ModRepair_");
            repair.Click += async (_, _) =>
            {
                if (mod.SourceType == "workshop")
                    await RunModActionAsync("Redeploy", () => RedeployModAsync(mod));
                else
                    await ApplySelectionAsync([mod], "repair");
            };
        }
        else if (!isPack && _configurableRows.Contains(mod))
        {
            var open = RowButton(T("modsMenu", "菜单"), "ModMenu_");
            open.Click += async (_, _) => await RunModActionAsync("Menu", () => ShowManagedMenuAsync(mod));
        }

        var flyout = new MenuFlyout { AreOpenCloseAnimationsEnabled = ModMotionEnabled };
        MenuFlyoutItem Add(string label, string action, Func<Task> apply)
        {
            var item = new MenuFlyoutItem { Text = label };
            AutomationProperties.SetAutomationId(item, $"Mod{action}_{key}");
            item.Click += async (_, _) => await apply();
            flyout.Items.Add(item);
            return item;
        }
        if (isPack)
        {
            MenuFlyoutItem PackCommand(string label, PackManageAction action) => Add(label, "Pack" + action,
                () => RunModActionAsync("Pack" + action, () => OpenPackAsync(mod, action)));
            // Keep the component manager on the row even when the pack supplies a settings menu.
            var menu = _configurableRows.Contains(mod)
                ? Add(T("modsMenu", "菜单"), "Menu", () => RunModActionAsync("Menu", () => ShowManagedMenuAsync(mod)))
                : null;
            // With an update pending the row button becomes "Review updates".
            // Keep a direct path to the full selection in its usual catalog order.
            var managePack = Add(PackText("管理组件", "管理元件", "Manage components", "構成を管理"),
                "ManageComponents", () => RunModActionAsync("PackManage", () => OpenPackAsync(mod, PackManageAction.Manage)));
            var checkPack = PackCommand(T("aiCheckUpdate", "检查更新"), PackManageAction.Update);
            var repairPack = PackCommand(PackText("修复组件", "修復元件", "Repair components", "構成を修復"), PackManageAction.Repair);
            var activate = PackCommand(PackText("检查并激活", "檢查並啟用授權", "Check and activate", "確認して認証"), PackManageAction.Activate);
            var folder = Add(PackText("打开安装目录", "開啟安裝目錄", "Open installation folder", "インストール先を開く"),
                "PackFolder", () => RunModActionAsync("PackFolder", () =>
                {
                    if (PackFolder(mod) is { } path && Directory.Exists(path)) LauncherPaths.RevealInExplorer(path);
                    else StatusText.Text = T("modsCheckFailed", "无法核对模组状态，请稍后重试。");
                    return Task.CompletedTask;
                }));
            flyout.Opening += (_, _) =>
            {
                var currentHealth = HealthOf(mod);
                bool editable = PackBlock(mod, currentHealth) is null;
                if (menu is not null) menu.IsEnabled = editable && currentHealth == ModHealth.Ready;
                bool pending = HasUpdate(mod);
                managePack.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
                checkPack.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
                managePack.IsEnabled = checkPack.IsEnabled = repairPack.IsEnabled = editable;
                activate.Visibility = UrsaLicenseSession.IsUrsaInstallation(mod)
                    ? Visibility.Visible : Visibility.Collapsed;
                activate.IsEnabled = editable && currentHealth == ModHealth.Ready;
                folder.IsEnabled = PackFolder(mod) is not null;
            };
        }
        else if (mod.SourceType == "workshop" && CheckUpdateAsync is { } check)
            Add(T("aiCheckUpdate", "检查更新"), "Check", () => RunModActionAsync("Check", () => check(mod)));
        Add(T("modsVerify", "校验文件"), "Verify", () => ApplySelectionAsync([mod], "verify"));
        if (!isPack)
            Add(T("modsRedeployRepair", "重新部署 / 一键修复"), "Redeploy", () => RunModActionAsync("Redeploy", () => RedeployModAsync(mod)));
        if (!isPack && LauncherModRollback.FindSnapshot(mod) is { } rollbackSnapshot)
            Add(string.Format(T("modsRollbackAction", "回滚到 {0}"), rollbackSnapshot.PreviousVersion),
                "Rollback", () => RunModActionAsync("Rollback", () => RollbackModAsync(mod, rollbackSnapshot)));
        flyout.Items.Add(new MenuFlyoutSeparator());
        Add(isPack ? PackText("卸载整个模组包", "解除安裝整個模組包", "Uninstall entire pack", "パック全体を削除")
            : T("workshopUninstall", "卸载"), "Uninstall", () => RunModActionAsync("Uninstall", () => RemoveTrackedModAsync(mod)));
        flyout.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(flyout, DialogTheme);
        flyout.Opened += (_, _) =>
        {
            if (XamlRoot is { } root)
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
                    LauncherCornerStyle.Sweep(popup.Child, _rounded);
        };
        more = CreateActionButton(T("more", "更多"), "ModMore_" + key, padding: new Thickness(0));
        more.Style = (Style)Resources["ModsIconButtonStyle"];
        more.Content = new Viewbox
        {
            Width = 16, Height = 16, Child = new SymbolIcon(Symbol.More),
        };
        more.Width = more.Height = height;
        actions.Children.Add(more);
        ToolTipService.SetToolTip(more, T("more", "更多"));
        more.Flyout = flyout;
        return actions;
    }

    private async Task RollbackModAsync(WorkshopInstalledRecord mod, ModRollbackSnapshot snapshot)
    {
        if (XamlRoot is not { } root)
            return;
        int page = _configLifetime, scope = ScopeGeneration;
        bool Current() => page == _configLifetime && scope == ScopeGeneration && IsLoaded && XamlRoot == root;
        string title = ModTitle(mod);
        string skipped = string.IsNullOrWhiteSpace(snapshot.UpdatedToVersion) ? mod.Version : snapshot.UpdatedToVersion;
        string body = string.Format(
            T("modsRollbackConfirm", "确定将此 Mod 回滚到 {0}，并跳过问题版本 {1} 吗？用户配置会保留。"),
            snapshot.PreviousVersion, skipped);
        var dialog = LauncherDialog.Create(root, DialogTheme, title,
            LauncherDialog.Scroll(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap }),
            primaryButtonText: string.Format(T("modsRollbackAction", "回滚到 {0}"), snapshot.PreviousVersion),
            closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close,
            useNativeTitle: true);
        if (await LauncherDialog.ShowSerializedAsync(dialog, "mods") != ContentDialogResult.Primary)
            return;

        if (!Current()) return;
        using var operation = _deployment.TryEnter();
        if (operation is null)
        {
            StatusText.Text = T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
            return;
        }
        using var stop = _rollback = new CancellationTokenSource();
        ModRollbackResult result;
        try
        {
            result = await LauncherModRollback.RollbackAsync(mod, _updateTracker.AcquireRepoWriteLockAsync,
                _access.SkipModVersion, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        finally { _rollback = null; }
        if (!Current()) return;
        ShowRollbackResult(result, snapshot.PreviousVersion);
        if (!result.Ok) return;
        Refresh();
        ModsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowRollbackResult(ModRollbackResult result, string previousVersion)
    {
        string version = result.RestoredVersion ?? previousVersion;
        StatusText.Text = result switch
        {
            { Ok: false } => string.Format(T("modsRollbackFailed", "回滚失败：{0}"), result.Message),
            { SkippedVersion: null } => string.Format(T("modsRollbackSkipFailed", "已回滚到 {0}，但未能保存跳过更新的设置。"), version),
            _ => string.Format(T("modsRollbackSuccess", "已回滚到 {0}，并跳过版本 {1}。"), version, result.SkippedVersion)
        };
    }

    private async Task RedeployModAsync(WorkshopInstalledRecord mod)
    {
        using var op = _deployment.TryEnter();
        if (op is null)
        {
            StatusText.Text = T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
            return;
        }

        string title = ModTitle(mod);
        StatusText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
            T("modsRedeploying", "正在重新校验并部署「{0}」…"), title);

        IReadOnlyList<WorkshopItem> catalog = _catalog.Values.ToList();
        if (catalog.Count == 0 && string.Equals(mod.SourceType, "workshop", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(CancellationToken.None).ConfigureAwait(true)).Items;
            }
            catch (Exception error)
            {
                LauncherLog.Write("mods", $"Redeploy catalog fetch skipped: {error.Message}");
            }
        }

        string language = _language;
        var result = await Task.Run(() => LauncherWorkshopStore.RepairModRecordAsync(
            mod, catalog, language: language));

        StatusText.Text = result.Message;
        if (result.Ok)
        {
            ModsChanged?.Invoke(this, EventArgs.Empty);
            Refresh();
        }
        else if (XamlRoot is { } root)
        {
            SoundRequested?.Invoke(this, "back");
            var notice = LauncherDialog.Create(
                root,
                DialogTheme,
                T("modsRedeployRepair", "重新部署 / 一键修复"),
                LauncherDialog.Scroll(LauncherDialog.Text(result.Message, DialogTheme)),
                closeButtonText: T("close", "关闭"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(notice, "ModsRedeployNoticeDialog");
            await LauncherDialog.ShowSerializedAsync(notice, "mods").ConfigureAwait(true);
        }
    }

    private async Task<bool> ConfirmRemovalAsync(WorkshopInstalledRecord mod)
    {
        if (XamlRoot is not { } root) return false;
        var theme = DialogTheme;
        string title = IsPack(mod)
            ? PackText("卸载整个模组包？", "解除安裝整個模組包？", "Uninstall the entire pack?", "パック全体を削除しますか？")
            : T("modsLocalConfirmUninstall", "确认卸载此 Mod 吗？");
        string body = $"{ModTitle(mod)}\n{mod.TargetRepo} · {mod.TargetVersion}\n{mod.InstalledPath}";
        if (IsPack(mod)) body += "\n\n" + PackRemovalSummary(mod);
        var dialog = LauncherDialog.Create(root, theme, title,
            LauncherDialog.Text(body, theme),
            primaryButtonText: T("workshopUninstall", "卸载"), closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        return await LauncherDialog.ShowSerializedAsync(dialog, "mods") == ContentDialogResult.Primary;
    }

    private static Grid MenuGrid(ModMenu.Field[] fields, bool animate, Func<ModMenu.Field, FrameworkElement> build)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        for (int i = 0; i < 2; ++i)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (animate)
            grid.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 6 }, new RepositionThemeTransition(),
            };

        // Keep controls attached when resizing. Only the cell assignments change.
        bool? wide = null;
        void Arrange(double width)
        {
            bool next = width >= 416;
            if (wide == next) return;
            wide = next;
            int row = -1, previous = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                var layout = fields[i].Layout;
                if (!next || layout.Row != previous) row++;
                previous = layout.Row;
                var child = (FrameworkElement)grid.Children[i];
                Grid.SetRow(child, row);
                Grid.SetColumn(child, next ? layout.Column - 1 : 0);
                Grid.SetColumnSpan(child, next ? layout.Span : 2);
            }
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            while (grid.RowDefinitions.Count > row + 1)
                grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        }
        // Margins collapse with hidden cells. RowSpacing would leave empty gaps.
        foreach (var field in fields)
        {
            var cell = build(field);
            cell.Margin = new Thickness(0, 0, 0, field.Type == "hotkey" ? 5 : 12);
            grid.Children.Add(cell);
        }
        Arrange(0);
        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return grid;
    }

    private Button MenuNavigationButton(string label, bool back, bool script = false)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = back ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = back ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var icon = new FontIcon { Glyph = script ? "\uE768" : back ? "\uE72B" : "\uE72A", FontSize = 14 };
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(icon, back ? 0 : 1);
        Grid.SetColumn(text, back ? 1 : 0);
        row.Children.Add(icon);
        row.Children.Add(text);
        var button = new Button
        {
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        AutomationProperties.SetName(button, label);
        return button;
    }

    private async Task ShowMenuAsync(ConfigView view, ModConfigSession session, string title)
    {
        if (session.Menu is not { } menu || !view.Owner.Current()) return;
        var root = view.Root;
        var theme = DialogTheme;
        Dictionary<string, JsonElement> values;
        try { values = menu.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            view.Report(T("modsConfigConflict", "无法安全读写配置。请退出游戏，检查配置后重新打开菜单。"));
            return;
        }
        bool animate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        StackPanel Section()
        {
            var section = new StackPanel { Spacing = 12 };
            if (animate)
                section.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
            return section;
        }
        var pages = new Grid();
        var panel = Section();
        pages.Children.Add(panel);
        var activePage = panel;
        // Animate the page opacity explicitly. An implicit hide animation would also
        // hold the dialog's visual tree alive while WinUI detaches the popup.
        void SetPageVisible(StackPanel page, bool show)
        {
            page.IsHitTestVisible = show;
            if (!animate)
            {
                page.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            page.Visibility = Visibility.Visible;
            var fade = new DoubleAnimation
            {
                From = show ? 0 : 1, To = show ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(show ? 175 : 110),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            Storyboard.SetTarget(fade, page);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var transition = new Storyboard { Children = { fade } };
            if (!show) transition.Completed += (_, _) =>
            {
                if (page != activePage) page.Visibility = Visibility.Collapsed;
            };
            transition.Begin();
        }
        var warning = LauncherDialog.Text("", theme);
        warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(warning, "ModMenuWarning");
        Action? clearConfirmStates = null;
        void Navigate(StackPanel destination, Control? focus = null)
        {
            if (_menuPickingPath || destination == activePage) return;
            _cancelMenuRecording?.Invoke();
            clearConfirmStates?.Invoke();
            warning.Visibility = Visibility.Collapsed;
            var previous = activePage;
            activePage = destination;
            SetPageVisible(previous, false);
            SetPageVisible(destination, true);
            if (focus != null)
            {
                SoundRequested?.Invoke(this, "selected");
                focus.Focus(FocusState.Programmatic);
                focus.StartBringIntoView();
            }
        }
        panel.Children.Add(LauncherDialog.Text(T("modsMenuShared", "此 Mod 的所有仓库和版本共用以下设置。"), theme));
        if (menu.HasBindings)
        {
            string bindingNote = !menu.HasWritableTargets
                ? T("modsConfigMissing", "部分配置尚未生成。请在相关仓库启动一次游戏，退出后重新打开菜单。")
                : menu.MissingConfig && menu.MissingConfigBuilds.Count > 0
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        T("modsConfigPartialMissing", "以下仓库尚未生成配置，本次保存将跳过它们（请先启动一次游戏生成配置）：{0}"),
                        string.Join(" / ", menu.MissingConfigBuilds))
                    : T("modsConfigApply", "保存时将同步修改各安装目录中的对应配置。请先退出游戏。");
            panel.Children.Add(LauncherDialog.Text(bindingNote, theme));
        }
        var readers = new Dictionary<string, Func<JsonElement>>();
        var inputs = new Dictionary<string, (Control Control, StackPanel Page, Expander? Group, string Label)>();
        var resets = new Dictionary<string, Action>();
        var writers = new Dictionary<string, Action<JsonElement>>();
        Action<ModMenu.Field, Button>? requestScript = null;
        var cells = new Dictionary<string, FrameworkElement>();
        var submenus = new Dictionary<string, StackPanel>();
        var hidden = new HashSet<string>();
        var filters = new List<Action>();
        bool ready = false;
        void RefreshConditions()
        {
            if (!ready) return;
            clearConfirmStates?.Invoke();
            warning.Visibility = Visibility.Collapsed;
            hidden.Clear();
            void Apply(ModMenu.Field field, bool parentVisible)
            {
                bool visible = parentVisible;
                if (visible && field.VisibleWhen is { } condition)
                {
                    var actual = readers[condition.Key]();
                    var expected = condition.EqualsValue;
                    visible = actual.ValueKind == expected.ValueKind &&
                        (actual.ValueKind != JsonValueKind.String || actual.GetString() == expected.GetString());
                }
                if (!visible)
                {
                    hidden.Add(field.Key);
                    if (submenus.TryGetValue(field.Key, out var subpage) && activePage == subpage) Navigate(panel);
                }
                cells[field.Key].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (field.Fields is { } children)
                    foreach (var child in children) Apply(child, visible);
            }
            foreach (var field in menu.Fields) Apply(field, true);
            foreach (var filter in filters) filter();
        }
        static bool KeyGroup(ModMenu.Field field) =>
            field.Type == "group" && field.Fields!.All(child => child.Type == "hotkey");
        Grid BindingHeader(string label)
        {
            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var line = new Border { Height = 1, Background = _lineBrush, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(line, 1);
            header.Children.Add(new TextBlock { Text = label, MaxWidth = 180, TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12, Foreground = _accentBrush });
            header.Children.Add(line);
            return header;
        }
        var keyGroups = new Dictionary<string, Action<bool>>();
        FrameworkElement BuildFields(ModMenu.Field[] fields, StackPanel page, Expander? group = null)
        {
            var grid = MenuGrid(fields, animate, field => cells[field.Key] = BuildControl(field, page, group));
            var groups = fields.Where(KeyGroup).ToArray();
            var bindings = fields.Where(field => field.Type == "hotkey")
                .Concat(groups.SelectMany(g => g.Fields!)).ToArray();
            if (bindings.Length < 4) return grid;
            var search = new TextBox { PlaceholderText = T("keybindsFilterPlaceholder", "筛选动作名称或按键…") };
            AutomationProperties.SetAutomationId(search, "ModKeyFilter_" + bindings[0].Key);
            AutomationProperties.SetName(search, search.PlaceholderText);
            var empty = LauncherDialog.Text(T("keybindsFilterEmpty", "没有匹配的按键绑定。"), theme);
            void Filter()
            {
                string query = search.Text.Trim();
                int shown = 0;
                foreach (var binding in bindings)
                {
                    var key = binding.Key;
                    string value = readers[key]().GetString()!;
                    if (value.Length == 0) value = T("keybindsUnbound", "未绑定");
                    bool match = !hidden.Contains(key) &&
                        $"{inputs[key].Label} {value}".Contains(query, StringComparison.CurrentCultureIgnoreCase);
                    cells[key].Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match) shown++;
                }
                foreach (var item in groups)
                {
                    bool any = item.Fields!.Any(f => cells[f.Key].Visibility == Visibility.Visible);
                    cells[item.Key].Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                    keyGroups[item.Key](query.Length > 0);
                }
                empty.Visibility = shown == 0 && query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            search.TextChanged += (_, _) => Filter();
            filters.Add(Filter);
            var section = Section();
            section.Children.Add(search);
            if (groups.Length == 0) section.Children.Add(BindingHeader(T("keybindsBindingsTitle", "按键绑定")));
            section.Children.Add(empty);
            section.Children.Add(grid);
            return section;
        }
        FrameworkElement BuildControl(ModMenu.Field field, StackPanel page, Expander? group)
        {
            string label = WorkshopItem.PickLocalized(field.Label, _language, field.Key);
            // Keyboard-only groups share the launch settings list layout and a page-wide filter.
            if (KeyGroup(field))
            {
                var groupRows = MenuGrid(field.Fields!, animate,
                    child => cells[child.Key] = BuildControl(child, page, null));
                var headingRow = BindingHeader(label);
                headingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var chevron = new FontIcon { FontSize = 10, Foreground = _mutedBrush };
                Grid.SetColumn(chevron, 2);
                headingRow.Children.Add(chevron);
                var toggleGroup = new Button
                {
                    Style = Resources["ModsSecondaryButtonStyle"] as Style, Content = headingRow,
                    Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                    MinHeight = 23, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                AutomationProperties.SetName(toggleGroup, label);
                AutomationProperties.SetAutomationId(toggleGroup, "ModSetting_" + field.Key);
                bool expanded = field.Expanded;
                void Expand(bool filtering)
                {
                    groupRows.Visibility = filtering || expanded ? Visibility.Visible : Visibility.Collapsed;
                    chevron.Glyph = filtering || expanded ? "\uE70D" : "\uE76C";
                }
                toggleGroup.Click += (_, _) =>
                {
                    expanded = groupRows.Visibility != Visibility.Visible;
                    Expand(false);
                    SoundRequested?.Invoke(this, "toggle");
                };
                keyGroups[field.Key] = Expand;
                Expand(false);
                return new StackPanel { Spacing = 3, MinHeight = field.Layout.MinHeight, Children = { toggleGroup, groupRows } };
            }
            if (field.Type is "image" or "label")
            {
                var display = CreateMenuDisplay(menu, field, label);
                AutomationProperties.SetAutomationId(display, "ModSetting_" + field.Key);
                display.MinHeight = field.Layout.MinHeight;
                return display;
            }
            var current = values.TryGetValue(field.Key, out var value) && field.Accepts(value) ? value : field.Default;
            TextBlock Header(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
            Control control;
            switch (field.Type)
            {
                case "button":
                    var button = MenuNavigationButton(label, false, script: true);
                    button.Click += (_, _) => requestScript?.Invoke(field, button);
                    control = button;
                    break;
                case "submenu":
                    var childPage = Section();
                    submenus.Add(field.Key, childPage);
                    childPage.Visibility = Visibility.Collapsed;
                    var enter = MenuNavigationButton(label, false);
                    var back = MenuNavigationButton($"{T("back", "返回")} · {label}", true);
                    AutomationProperties.SetAutomationId(back, "ModMenuBack_" + field.Key);
                    enter.Click += (_, _) => Navigate(childPage, back);
                    back.Click += (_, _) => Navigate(panel, enter);
                    childPage.Children.Add(back);
                    childPage.Children.Add(BuildFields(field.Fields!, childPage));
                    pages.Children.Add(childPage);
                    control = enter;
                    break;
                case "group":
                    var expander = new Expander
                    {
                        Header = Header(label), IsExpanded = field.Expanded,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    expander.Content = BuildFields(field.Fields!, page, expander);
                    expander.Expanding += (_, _) => SoundRequested?.Invoke(this, "toggle");
                    expander.Collapsed += (_, _) => SoundRequested?.Invoke(this, "toggle");
                    control = expander;
                    break;
                case "number":
                    int fractionDigits = StepFractionDigits(field.Step);
                    var format = new DecimalFormatter { IntegerDigits = 1, FractionDigits = fractionDigits, IsGrouped = false };
                    if (fractionDigits > 0)
                    {
                        format.NumberRounder = new IncrementNumberRounder
                        {
                            Increment = Math.Pow(10, -fractionDigits),
                            RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp,
                        };
                    }
                    var number = new NumberBox
                    {
                        Header = Header(label), NumberFormatter = format, Minimum = field.Min, Maximum = field.Max,
                        SmallChange = field.Step, LargeChange = field.Step * 10,
                        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                        ValidationMode = NumberBoxValidationMode.Disabled, Value = current.GetDouble(),
                    };
                    readers[field.Key] = () => format.ParseDouble(number.Text) is double parsed && double.IsFinite(parsed)
                        ? JsonSerializer.SerializeToElement(parsed) : default;
                    writers[field.Key] = next =>
                    {
                        number.Value = next.GetDouble();
                        number.Text = format.FormatDouble(number.Value);
                    };
                    control = number;
                    break;
                case "text":
                    var text = new TextBox
                    {
                        Header = Header(label), MaxLength = field.MaxLength, Text = current.GetString()!,
                        AcceptsReturn = false, IsSpellCheckEnabled = false,
                    };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(text.Text);
                    writers[field.Key] = next => text.Text = next.GetString()!;
                    control = text;
                    break;
                case "font":
                    control = CreateMenuFont(field, label, current.GetString()!, out var font, out var writeFont);
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(font());
                    writers[field.Key] = next => writeFont(next.GetString()!);
                    break;
                case "color":
                case "hotkey":
                case "file":
                case "folder":
                    control = CreateMenuPicker(field, label, current.GetString()!, out var read, out var write);
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(read());
                    writers[field.Key] = next => write(next.GetString()!);
                    break;
                case "toggle":
                    var toggle = new ToggleSwitch { Header = Header(label), IsOn = current.GetBoolean() };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(toggle.IsOn);
                    writers[field.Key] = next => toggle.IsOn = next.GetBoolean();
                    toggle.Toggled += (_, _) => RefreshConditions();
                    control = toggle;
                    break;
                case "slider":
                    var caption = Header($"{label} · {current.GetInt32()}");
                    var slider = new Slider { Minimum = field.Min, Maximum = field.Max, StepFrequency = 1,
                        Value = current.GetInt32(), Header = caption };
                    slider.ValueChanged += (_, e) => caption.Text = $"{label} · {e.NewValue:0}";
                    readers[field.Key] = () => JsonSerializer.SerializeToElement((int)Math.Round(slider.Value));
                    writers[field.Key] = next => slider.Value = next.GetInt32();
                    control = slider;
                    break;
                case "choice":
                    var combo = new LauncherComboBox { Header = Header(label), ItemsSource = field.Choices,
                        SelectedItem = current.GetString(), HorizontalAlignment = HorizontalAlignment.Stretch };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(combo.SelectedItem as string);
                    writers[field.Key] = next => combo.SelectedItem = next.GetString();
                    combo.SelectionChanged += (_, _) => RefreshConditions();
                    control = combo;
                    break;
                default: throw new InvalidDataException();
            }
            AutomationProperties.SetName(control, label);
            AutomationProperties.SetAutomationId(control, "ModSetting_" + field.Key);
            if (field.Layout.MinHeight > 0) control.MinHeight = Math.Max(control.MinHeight, field.Layout.MinHeight);
            if (!field.IsInput) return control;
            resets[field.Key] = () => writers[field.Key](field.Default);
            inputs[field.Key] = (control, page, group, label);
            if (field.Type == "hotkey") return control; // The key row has its own compact reset button.
            var restore = new Button
            {
                Style = Resources["ModsIconButtonStyle"] as Style,
                Width = 30, Height = 30, MinHeight = 0, Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = new FontIcon { Glyph = "\uE777", FontSize = 14 },
            };
            var hint = $"{T("modsMenuResetOne", "恢复此项默认值")} · {label}";
            AutomationProperties.SetName(restore, hint);
            AutomationProperties.SetAutomationId(restore, "ModReset_" + field.Key);
            ToolTipService.SetToolTip(restore, hint);
            LauncherCornerStyle.Apply(restore, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
            restore.Click += (_, _) =>
            {
                if (_menuPickingPath) return;
                _cancelMenuRecording?.Invoke();
                clearConfirmStates?.Invoke();
                resets[field.Key]();
                warning.Visibility = Visibility.Collapsed;
                SoundRequested?.Invoke(this, "selected");
            };
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(restore, 1);
            row.Children.Add(control);
            row.Children.Add(restore);
            return row;
        }
        panel.Children.Add(BuildFields(menu.Fields, panel));
        ready = true;
        RefreshConditions();
        var initialValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in menu.Inputs)
        {
            var initial = readers[field.Key]();
            initialValues[field.Key] = initial.ValueKind == JsonValueKind.Undefined ? "" : initial.GetRawText();
        }
        bool HasUnsavedChanges()
        {
            foreach (var field in menu.Inputs)
            {
                var current = readers[field.Key]();
                string raw = current.ValueKind == JsonValueKind.Undefined ? "" : current.GetRawText();
                if (hidden.Contains(field.Key) && !field.Accepts(current))
                    continue;
                if (raw != initialValues[field.Key])
                    return true;
            }
            return false;
        }
        LauncherCornerStyle.Sweep(pages, _rounded);
        var scroll = LauncherDialog.Scroll(pages, 380);
        scroll.Padding = new Thickness(0, 0, 12, 0);
        var body = new StackPanel { Spacing = 8, Children = { scroll, warning } };
        var dialog = LauncherDialog.Create(root, theme, title, body,
            primaryButtonText: T("modsMenuSave", "保存"), secondaryButtonText: T("modsMenuDefaults", "恢复默认"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModSettingsDialog");
        dialog.IsPrimaryButtonEnabled = menu.HasWritableTargets;
        dialog.Resources["ContentDialogMaxWidth"] = 600d;
        // The intrinsic width of a short label can otherwise keep a two-column page
        // below the breakpoint even when the launcher window is maximized.
        void ResizeMenu()
        {
            body.Width = Math.Clamp(root.Size.Width - 96, 1, 520);
            scroll.MaxHeight = Math.Clamp(root.Size.Height - 240, 130, 560);
        }
        ResizeMenu();
        dialog.SizeChanged += (_, _) => ResizeMenu();
        // One XamlRoot supports a single ContentDialog. Keep the editor alive behind
        // the confirmation and consume its first close/Esc without losing edits.
        var review = Section();
        var reviewScroll = LauncherDialog.Scroll(review, 380);
        reviewScroll.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(reviewScroll, "ModScriptConfirmation");
        body.Children.Add(reviewScroll);
        ModMenu.Field? pending = null;
        Button? origin = null;
        bool confirmReset = false;
        bool confirmDiscard = false;
        var heading = (TextBlock)dialog.Title;
        void ClearConfirmStates()
        {
            confirmReset = false;
            confirmDiscard = false;
            if (pending == null)
                dialog.SecondaryButtonText = T("modsMenuDefaults", "恢复默认");
            warning.Visibility = Visibility.Collapsed;
        }
        clearConfirmStates = ClearConfirmStates;
        void EndReview()
        {
            pending = null;
            confirmReset = false;
            confirmDiscard = false;
            reviewScroll.Visibility = Visibility.Collapsed;
            scroll.Visibility = Visibility.Visible;
            heading.Text = title;
            dialog.PrimaryButtonText = T("modsMenuSave", "保存");
            dialog.SecondaryButtonText = T("modsMenuDefaults", "恢复默认");
            origin?.Focus(FocusState.Programmatic);
        }
        requestScript = (field, button) =>
        {
            if (pending != null || _menuPickingPath) return;
            _cancelMenuRecording?.Invoke();
            warning.Visibility = Visibility.Collapsed;
            pending = field;
            origin = button;
            heading.Text = T("modsScriptConfirm", "运行此脚本？");
            review.Children.Clear();
            review.Children.Add(LauncherDialog.Text($"{title} · {menu.Id}\n{AutomationProperties.GetName(button)}", theme));
            review.Children.Add(LauncherDialog.Text(T("modsScriptHint", "请核对以下操作。设置改动将在保存后生效，外部链接会立即在浏览器中打开。"), theme));
            foreach (var action in field.Script!)
            {
                var target = action.Key is { } key && inputs.TryGetValue(key, out var input)
                    ? $"{input.Label} ({key})" : action.Key;
                string line = action.Op switch
                {
                    "set" => $"{target} → {action.Value}",
                    "reset" => $"{T("modsMenuResetOne", "恢复此项默认值")} · {target}",
                    "page" => $"{T("modsScriptPage", "转到页面")} · {target}",
                    "openUrl" => $"{T("modsScriptUrl", "在浏览器中打开")} · {new Uri(action.Url!).IdnHost}\n{action.Url}",
                    _ => throw new InvalidDataException(),
                };
                review.Children.Add(LauncherDialog.Text(line, theme));
            }
            scroll.Visibility = Visibility.Collapsed;
            reviewScroll.Visibility = Visibility.Visible;
            reviewScroll.ChangeView(null, 0, null, true);
            dialog.PrimaryButtonText = T("modsScriptRun", "确认运行");
            dialog.SecondaryButtonText = "";
            dialog.Focus(FocusState.Programmatic);
        };
        async Task RunScriptAsync(ModMenu.Field field)
        {
            foreach (var action in field.Script!)
            {
                switch (action.Op)
                {
                    case "set": writers[action.Key!](action.Value); break;
                    case "reset": resets[action.Key!](); break;
                    case "page":
                        if (hidden.Contains(action.Key!))
                        {
                            warning.Text = T("modsScriptHidden", "目标页面已隐藏，请检查显示条件。");
                            warning.Visibility = Visibility.Visible;
                            return;
                        }
                        var page = submenus[action.Key!];
                        Navigate(page, (Button)page.Children[0]);
                        break;
                    case "openUrl":
                        bool opened;
                        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri(action.Url!)); }
                        catch (Exception) { opened = false; }
                        if (!opened)
                        {
                            warning.Text = T("modsScriptUrlFailed", "无法打开浏览器。");
                            warning.Visibility = Visibility.Visible;
                        }
                        break;
                }
            }
        }
        dialog.Closing += (_, e) =>
        {
            if (_menuPickingPath) e.Cancel = true;
            else if (pending != null) { e.Cancel = true; EndReview(); }
            else if (e.Result == ContentDialogResult.None && _cancelMenuRecording is { } cancel)
            {
                e.Cancel = true;
                cancel();
            }
            else if (e.Result == ContentDialogResult.None && confirmReset)
            {
                e.Cancel = true;
                ClearConfirmStates();
            }
            else if (e.Result == ContentDialogResult.None && HasUnsavedChanges() && !confirmDiscard)
            {
                e.Cancel = true;
                confirmDiscard = true;
                warning.Text = T("modsMenuDiscardConfirm", "有未保存的更改，再次点击取消或按 Esc 将放弃修改。");
                warning.Visibility = Visibility.Visible;
            }
        };
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            if (_menuPickingPath || pending != null) return;
            if (!confirmReset)
            {
                confirmReset = true;
                confirmDiscard = false;
                dialog.SecondaryButtonText = T("modsMenuResetConfirmAction", "确认重置");
                warning.Text = T("modsMenuResetConfirmHint", "将重置全部分页（含子菜单与隐藏项）为默认值，再次点击「确认重置」执行，或按取消放弃重置。");
                warning.Visibility = Visibility.Visible;
                return;
            }
            ClearConfirmStates();
            foreach (var reset in resets.Values) reset();
            RefreshConditions();
            SoundRequested?.Invoke(this, "selected");
        };
        dialog.PrimaryButtonClick += (sender, e) =>
        {
            e.Cancel = true;
            if (_menuPickingPath) return;
            if (pending is { } script)
            {
                if (ConfigError(session.Check()) is { } blocked)
                {
                    warning.Text = blocked;
                    warning.Visibility = Visibility.Visible;
                    return;
                }
                EndReview();
                _ = RunScriptAsync(script);
                return;
            }
            ClearConfirmStates();
            _cancelMenuRecording?.Invoke();
            var edited = new Dictionary<string, JsonElement>();
            foreach (var field in menu.Inputs)
            {
                var value = readers[field.Key]();
                // A half-typed hidden number must never block saving or erase the previous value.
                if (hidden.Contains(field.Key) && !field.Accepts(value))
                    value = values.TryGetValue(field.Key, out var saved) && field.Accepts(saved) ? saved : field.Default;
                if (!field.Accepts(value))
                {
                    var input = inputs[field.Key];
                    Navigate(input.Page);
                    if (input.Group is not null) input.Group.IsExpanded = true;
                    warning.Text = string.Format(T("modsMenuInvalid", "请检查「{0}」的值。"), input.Label);
                    if (field.Type == "number")
                        warning.Text += " " + string.Format(T("modsMenuNumberRange", "请输入 {0} 至 {1} 之间的数字。"),
                            field.Min, field.Max);
                    warning.Visibility = Visibility.Visible;
                    input.Control.Focus(FocusState.Programmatic);
                    input.Control.StartBringIntoView();
                    return;
                }
                edited.Add(field.Key, value);
            }
            if (ConfigError(session.Save(edited)) is { } failure)
            {
                warning.Text = failure;
                warning.Visibility = Visibility.Visible;
                return;
            }
            e.Cancel = false;
        };
        try
        {
            string? reason = null;
            bool CanShow() => (reason = ConfigError(session.Check())) is null;
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "mods", CanShow);
            if (result is null)
                view.Report(reason ?? T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
            if (result == ContentDialogResult.Primary)
                view.Report(menu.MissingConfig && menu.MissingConfigBuilds.Count > 0
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        T("modsMenuSavedPartial", "已保存就绪仓库的设置；以下仓库需先启动一次游戏生成配置：{0}"),
                        string.Join(" / ", menu.MissingConfigBuilds))
                    : T("modsMenuSaved", "已保存此 Mod 的共享设置。"));
        }
        finally
        {
            _cancelMenuRecording?.Invoke();
            _menuImages.Remove(menu);
        }
    }

    private static int StepFractionDigits(double step)
    {
        if (!double.IsFinite(step) || step <= 0) return 0;
        string text = Math.Round(step, 6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        int dot = text.IndexOf('.');
        return dot < 0 ? 0 : text.Length - dot - 1;
    }
}
