using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private void PresetFilter_Click(object sender, RoutedEventArgs e) => _ = PresetActionAsync(FilterPresetsAsync);
    private void PresetSave_Click(object sender, RoutedEventArgs e) => _ = PresetActionAsync(() => EditPresetAsync(saveOnly: true));
    private void PresetPublish_Click(object sender, RoutedEventArgs e) => _ = OpenPresetPublishAsync();
    internal Task OpenPresetPublishAsync() => PresetActionAsync(() => EditPresetAsync(), true);

    private async Task PresetActionAsync(Func<Task> run, bool accountNeeded = false)
    {
        if (_presetBusy || _kindFilter != "preset" || _lifetime.IsCancellationRequested) return;
        if (accountNeeded && !PresetSignedIn)
        {
            _presetNotice = P("Login");
            await PromptLoginAsync(_presetNotice);
            return;
        }
        _presetBusy = true;
        SoundRequested?.Invoke(this, "selected");
        _presetNotice = null;
        try
        {
            UpdatePresetToolbar();
            // A shortcut from Launch parameters can arrive before the pane enters the visual tree.
            if (XamlRoot is null || !IsLoaded)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void LoadedHandler(object sender, RoutedEventArgs e) => ready.TrySetResult();
                Loaded += LoadedHandler;
                try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), _lifetime); }
                finally { Loaded -= LoadedHandler; }
            }
            if (_kindFilter == "preset" && XamlRoot is not null && (!accountNeeded || PresetSignedIn)) await run();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { _presetNotice = PresetError(error); }
        finally
        {
            _presetBusy = false;
            if (_kindFilter == "preset") RenderList();
        }
    }

    private ContentDialog PresetDialog(string id, string title, StackPanel body, string? primary, string? secondary = null) =>
        WorkshopForm("WorkshopPreset" + id + "Dialog", title, body, primary, secondary);

    private async Task<ContentDialogResult> ShowPresetDialogAsync(ContentDialog dialog)
    {
        var account = _presetAccount;
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "workshop");
        if (result == ContentDialogResult.None) SoundRequested?.Invoke(this, "back");
        if (_lifetime.IsCancellationRequested || _kindFilter != "preset" || account != _presetAccount)
            return ContentDialogResult.None;
        return result;
    }

    private ComboBox PresetCombo(string key, IEnumerable<string> items, int selected = 0)
    {
        var combo = new LauncherComboBox
        {
            Header = P(key), ItemsSource = items.ToArray(), SelectedIndex = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 260,
        };
        AutomationProperties.SetAutomationId(combo, "WorkshopPreset" + key);
        combo.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(combo, _rounded);
        return combo;
    }

    private CheckBox PresetCheck(string id, string label, bool selected = false)
    {
        var check = new CheckBox { Content = label, IsChecked = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTipService.SetToolTip(check, label);
        AutomationProperties.SetAutomationId(check, "WorkshopPreset" + id);
        AutomationProperties.SetName(check, label);
        return check;
    }

    private async Task FilterPresetsAsync()
    {
        var f = CurrentPresetFilter;
        var all = T("workshopFilterAll", "");
        var installed = LauncherWorkshopStore.LoadDeployedBuilds();
        var catalog = LauncherRuntime.RepositoryCatalog?.Repositories ?? [];
        var sources = _presets.Select(row => row.Data).Concat(_localPresets.Select(row => row.Data)).ToList();
        if (_presetTarget != null) sources.Add(_presetTarget);
        ComboBox Options(string key, IEnumerable<string> known, string current)
        {
            var labels = known.Prepend(current).Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).Prepend(all).ToArray();
            return PresetCombo(key, labels, Math.Max(0, Array.IndexOf(labels, current)));
        }
        static string Selected(ComboBox combo) => combo.SelectedIndex > 0 ? combo.SelectedItem as string ?? "" : "";
        var repo = Options("Repository", catalog.Select(r => r.Repo).Concat(installed.Select(b => b.Repo))
            .Concat(sources.Select(d => d.RepositoryId)), f.Repo);
        IEnumerable<string> Versions()
        {
            var chosen = Selected(repo);
            bool Include(string id) => chosen.Length == 0 || string.Equals(chosen, id, StringComparison.OrdinalIgnoreCase);
            return catalog.Where(r => Include(r.Repo)).SelectMany(r => r.Versions.Select(v => v.Name))
                .Concat(installed.Where(b => Include(b.Repo)).Select(b => b.Version))
                .Concat(sources.Where(d => Include(d.RepositoryId)).Select(d => d.GameVersion))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }
        var version = Options("Version", Versions(), f.Version);
        var endpoint = Options("Endpoint", LauncherPortProfiles.BuiltInProfiles.Select(p => p.Id)
            .Concat(sources.Select(d => d.EndpointId)), f.Endpoint);
        var category = PresetCombo("Category", PresetCategories.Select(c => P("Category_" + c)).Prepend(all),
            Array.IndexOf(PresetCategories, f.Category) + 1);
        var compatible = PresetCheck("Compatible", P("CompatibleOnly"), f.Compatible);
        void CheckRepo()
        {
            compatible.IsEnabled = _presetTarget is not null && (Selected(repo).Length == 0 ||
                string.Equals(Selected(repo), _presetTarget.RepositoryId, StringComparison.OrdinalIgnoreCase));
            if (!compatible.IsEnabled) compatible.IsChecked = false;
        }
        CheckRepo();
        repo.SelectionChanged += (_, _) =>
        {
            version.ItemsSource = Versions().Prepend(all).ToArray();
            version.SelectedIndex = endpoint.SelectedIndex = 0;
            CheckRepo();
        };
        var body = new StackPanel { Spacing = 8, Children = { repo, version, endpoint } };
        if (!LocalScope) body.Children.Add(category);
        body.Children.Add(compatible);
        var dialog = PresetDialog("Filter", P("Filter"), body, P("Show"), P("Reset"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        var result = await ShowPresetDialogAsync(dialog);
        if (result == ContentDialogResult.None) return;
        _presetFilter = result == ContentDialogResult.Secondary ? null :
            new(Selected(repo), Selected(version), Selected(endpoint),
                !LocalScope && category.SelectedIndex > 0 ? PresetCategories[category.SelectedIndex - 1] : null,
                compatible.IsChecked == true);
        await LoadPresetsAsync();
    }

    private async Task ConfirmPresetAsync(string action, string name, Func<Task> submit)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text(PF(action + "Prompt", name), DialogTheme));
        var dialog = PresetDialog(action, P(action), body, P(action));
        if (await ShowPresetDialogAsync(dialog) != ContentDialogResult.Primary) return;
        await submit();
        await LoadPresetsAsync(P(action + "Done"));
    }

    // Group and item checkboxes share a single set of selected keys. Only supported, changed
    // fields can be applied. Export can also include unchanged values.
    private (HashSet<string> Selected, Func<int, bool> Move) PickPresetSettings(
        StackPanel body, PresetPreview preview, bool exporting,
        Action<int> changed, PresetData? previous = null, bool pinSupported = false, HashSet<string>? omitted = null)
    {
        int PageSize() => Math.Clamp((int)((XamlRoot.Size.Height - 430) / 40), 3, 8);
        var active = preview.Changes.Where(c => c.Supported && (exporting || c.ChangesWith(pinSupported)));
        var model = new PresetSelection(active,
            c => (previous is null || previous.Settings.ContainsKey(c.Key)) && omitted?.Contains(c.Key) != true, PageSize());
        var groups = model.Groups.Keys.ToList();
        var list = new StackPanel { Spacing = 3 };
        // The dialog owns its entrance and exit. Per-child theme transitions can
        // reparent a CheckBox while the dialog is still attaching its presenter.
        Storyboard? pageFade = null;

        Button PageButton(string key, string shortcut)
        {
            var button = new Button
            {
                Content = P(key), MinWidth = 0, Padding = new Thickness(8, 5, 8, 5),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(button, "WorkshopPreset" + key);
            if (!exporting)
            {
                AutomationProperties.SetAcceleratorKey(button, shortcut);
                ToolTipService.SetToolTip(button, $"{P(key)} ({shortcut})");
            }
            return button;
        }
        var back = PageButton("PreviousPage", "Page Up");
        var next = PageButton("NextPage", "Page Down");
        var number = new LauncherComboBox { MaxDropDownHeight = 260, MinWidth = 0 };
        number.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(number, _rounded);
        bool syncingPage = false;
        AutomationProperties.SetAutomationId(number, "WorkshopPresetPageNumber");
        AutomationProperties.SetLiveSetting(number, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var pager = new Grid { ColumnSpacing = 8 };
        pager.ColumnDefinitions.Add(new ColumnDefinition());
        pager.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pager.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(number, 1);
        Grid.SetColumn(next, 2);
        pager.Children.Add(back);
        pager.Children.Add(number);
        pager.Children.Add(next);
        body.Children.Add(pager);
        body.Children.Add(list);

        void Render()
        {
            pager.Visibility = model.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            syncingPage = true;
            try
            {
                if (number.Items.Count != model.PageCount)
                    number.ItemsSource = Enumerable.Range(1, model.PageCount)
                        .Select(page => PF("PageNumber", page, model.PageCount)).ToArray();
                number.SelectedIndex = model.Page;
                AutomationProperties.SetName(number, PF("PageNumber", model.Page + 1, model.PageCount));
            }
            finally { syncingPage = false; }
            back.IsEnabled = model.Page > 0;
            next.IsEnabled = model.Page + 1 < model.PageCount;
            list.Children.Clear();
            foreach (var group in model.Visible.GroupBy(c => c.Group))
            {
                var heading = PresetCheck($"Group_{groups.IndexOf(group.Key)}",
                    $"{group.Key}  ({model.Groups[group.Key].Length})");
                heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                heading.IsChecked = model.GroupState(group.Key);
                AutomationProperties.SetHelpText(heading, P("AllPages"));
                ToolTipService.SetToolTip(heading, P("AllPages"));
                list.Children.Add(heading);
                var visible = new Dictionary<string, CheckBox>();
                foreach (var c in group)
                {
                    string value = exporting || c.Before == c.After ? c.After : $"{c.Before}  →  {c.After}";
                    if (!exporting && (c.Pinned || c.CanPin))
                        value += "  ·  " + P(c.Pinned ? "Pinned" : "PinEligible");
                    string label = $"{c.Label}  ·  {value}";
                    var check = PresetCheck("Option_" + c.Key, label, model.Selected.Contains(c.Key));
                    check.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
                    check.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    check.Margin = new Thickness(18, 0, 0, 0);
                    visible.Add(c.Key, check);
                    check.Click += (_, _) =>
                    {
                        if (check.IsChecked == true) model.Selected.Add(c.Key); else model.Selected.Remove(c.Key);
                        heading.IsChecked = model.GroupState(group.Key);
                        changed(model.Selected.Count);
                    };
                    list.Children.Add(check);
                }
                heading.Click += (_, _) =>
                {
                    model.SetGroup(group.Key, heading.IsChecked == true);
                    foreach (var (key, check) in visible) check.IsChecked = model.Selected.Contains(key);
                    heading.IsChecked = model.GroupState(group.Key);
                    changed(model.Selected.Count);
                };
            }
            LauncherCornerStyle.Sweep(list, _rounded);
            if (_animateDetails && list.IsLoaded)
            {
                pageFade?.Stop();
                var fade = new DoubleAnimation
                {
                    From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(150),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, list);
                Storyboard.SetTargetProperty(fade, nameof(Opacity));
                pageFade = new Storyboard { Children = { fade } };
                pageFade.Begin();
            }
        }

        bool Move(int step)
        {
            if (!model.Move(step)) return false;
            Render();
            SoundRequested?.Invoke(this, "select");
            var focus = step > 0 && next.IsEnabled || !back.IsEnabled ? next : back;
            focus.Focus(FocusState.Keyboard);
            pager.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = _animateDetails });
            return true;
        }
        number.SelectionChanged += (_, _) =>
        {
            if (!syncingPage && number.SelectedIndex >= 0 && Move(number.SelectedIndex - model.Page))
                number.Focus(FocusState.Keyboard);
        };
        back.Click += (_, _) => Move(-1);
        next.Click += (_, _) => Move(1);
        var root = XamlRoot;
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            if (list.IsLoaded && model.Resize(PageSize())) Render();
        }
        list.Loaded += (_, _) =>
        {
            root.Changed += RootChanged;
            // Use the dialog's own presenter so wheel, touch and keyboard scrolling
            // still work when wrapped labels or a large text scale exceed one page.
            for (DependencyObject? parent = body; parent is not null && parent is not ContentDialog;
                 parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer scroll) continue;
                scroll.VerticalScrollMode = ScrollMode.Enabled;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                break;
            }
        };
        list.Unloaded += (_, _) => root.Changed -= RootChanged;
        Render();
        changed(model.Selected.Count);
        return (model.Selected, Move);
    }

    private async Task PreviewPresetAsync(string name, PresetData data, WorkshopPreset? item)
    {
        var body = new StackPanel { Spacing = 5 };
        var details = new StackPanel { Spacing = 5 };
        void Line(string text) => details.Children.Add(LauncherDialog.Text(text, DialogTheme));
        if (item is not null)
        {
            Line($"{item.Author} · v{item.Revision} · {P("Category_" + item.Category)}");
            if (item.Description.Length > 0) Line(item.Description);
        }
        Line(PF("Source", PresetEnvironment(data)));
        var target = LauncherPresets.Capture();
        if (target is null)
        {
            Line(P("NoProfile"));
            body.Children.Add(details);
            await ShowPresetDialogAsync(PresetDialog("Preview", name, body, null));
            return;
        }
        Line(PF("Target", PresetEnvironment(target)));
        var preview = LauncherPresets.Preview(data, _language);
        var skipped = preview.Changes.Where(c => !c.Supported).Select(c => c.Label).ToArray();
        var summary = LauncherDialog.Text("", DialogTheme);
        int Summary(bool pin)
        {
            int count = preview.Changes.Count(c => c.Supported && c.ChangesWith(pin));
            summary.Text = P(preview.Compatibility) + " · " + PF("Summary", count,
                preview.Changes.Count - count - skipped.Length, skipped.Length);
            return count;
        }
        int changed = Summary(false);
        if (skipped.Length > 0) Line(PF("Skipped", string.Join(", ", skipped)));
        bool canPin = preview.Changes.Any(c => c.CanPin);
        if (changed == 0 && !canPin)
        {
            body.Children.Add(summary);
            Line(P(preview.Compatibility == "incompatible" ? "CannotApply" : "Identical"));
            body.Children.Add(details);
            await ShowPresetDialogAsync(PresetDialog("Preview", name, body, null));
            return;
        }
        var more = new Expander
        {
            Header = P("Details"), Content = details, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(more, "WorkshopPresetDetails");
        body.Children.Add(summary);
        body.Children.Add(more);
        if (preview.Shared) body.Children.Add(LauncherDialog.Text(P("Shared"), DialogTheme));
        details.Children.Add(LauncherDialog.Text(P("Automatic"), DialogTheme));
        var pin = PresetCheck("Pin", P("Pin"));
        if (canPin || preview.Changes.Any(c => c.Pinned))
        {
            AutomationProperties.SetHelpText(pin, P("PinHint"));
            body.Children.Add(pin);
            ToolTipService.SetToolTip(pin, P("PinHint"));
            details.Children.Add(LauncherDialog.Text(P("PinHint"), DialogTheme));
        }
        var runningNotice = LauncherDialog.Text(P("GameRunning"), DialogTheme);
        AutomationProperties.SetLiveSetting(runningNotice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        body.Children.Add(runningNotice);
        var rows = new StackPanel { Spacing = 5 };
        body.Children.Add(rows);
        string verb = P(_presetScope == "history" ? "Restore" : "Apply");
        ContentDialog? dialog = null;
        void Update(int count)
        {
            if (dialog is null) return;
            dialog.IsPrimaryButtonEnabled = count > 0 && !GameSettingsSession.IsRunning;
            dialog.PrimaryButtonText = $"{verb} ({count})";
        }
        var (selected, move) = PickPresetSettings(rows, preview, false, Update);
        // Switching modes must not reselect a row the user explicitly excluded.
        var omitted = preview.Changes.Where(c => changed > 0 && !c.Changed).Select(c => c.Key)
            .ToHashSet(StringComparer.Ordinal);
        bool pinSupported = false;
        pin.Click += (_, _) =>
        {
            foreach (var row in preview.Changes.Where(c => c.ChangesWith(pinSupported)))
            {
                if (selected.Contains(row.Key)) omitted.Remove(row.Key);
                else omitted.Add(row.Key);
            }
            pinSupported = pin.IsChecked == true;
            Summary(pinSupported);
            rows.Children.Clear();
            (selected, move) = PickPresetSettings(rows, preview, false, Update, pinSupported: pinSupported, omitted: omitted);
            LauncherCornerStyle.Sweep(rows, _rounded);
            Update(selected.Count);
        };
        dialog = PresetDialog("Preview", name, body, verb);
        dialog.Resources["ContentDialogMaxWidth"] = 640d;
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.OriginalSource is ComboBox { IsDropDownOpen: true }) return;
            if (args.Key is Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown)
                args.Handled = move(args.Key == Windows.System.VirtualKey.PageUp ? -1 : 1);
        };
        void RefreshRunningState()
        {
            pin.IsEnabled = canPin && !GameSettingsSession.IsRunning;
            runningNotice.Visibility = GameSettingsSession.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            Update(selected.Count);
        }
        RefreshRunningState();
        GameSettingsSession.Changed += RefreshRunningState;
        try
        {
            if (await ShowPresetDialogAsync(dialog) != ContentDialogResult.Primary || selected.Count == 0) return;
        }
        finally { GameSettingsSession.Changed -= RefreshRunningState; }
        if (GameSettingsSession.IsRunning)
        {
            _presetNotice = P("GameRunning");
            return;
        }
        LauncherPresets.Apply(preview, selected, pinSupported);
        PresetApplied?.Invoke(this, EventArgs.Empty);
        _presetTarget = LauncherPresets.Capture();
        if (LocalScope) _localPresets = LauncherPresets.ListLocal();
        _presetNotice = PF("Applied", selected.Count);
    }

    private async Task EditPresetAsync(WorkshopPreset? update = null, PresetData? local = null,
        string? localName = null, bool saveOnly = false)
    {
        var data = local ?? LauncherPresets.Capture();
        if (data is null) { _presetNotice = P("NoProfile"); return; }
        if (update is not null && !string.Equals(update.Data.RepositoryId, data.RepositoryId, StringComparison.OrdinalIgnoreCase))
        {
            _presetNotice = P("WrongRepo");
            return;
        }
        var preview = LauncherPresets.Preview(data, _language);
        if (preview.Changes.All(c => !c.Supported)) { _presetNotice = P("CannotApply"); return; }

        var title = new TextBox { Header = P("Title"), MaxLength = 60, Text = update?.Title ?? localName ?? "" };
        var description = new TextBox
        {
            Header = P("Description"), MaxLength = 500, Text = update?.Description ?? "",
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 66, MaxHeight = 160,
        };
        AutomationProperties.SetAutomationId(title, "WorkshopPresetTitle");
        AutomationProperties.SetAutomationId(description, "WorkshopPresetDescription");
        var category = PresetCombo("Category", PresetCategories.Select(c => P("Category_" + c)),
            Math.Max(0, Array.IndexOf(PresetCategories, update?.Category)));
        var body = new StackPanel { Spacing = 6 };
        void Line(string text) => body.Children.Add(LauncherDialog.Text(text, DialogTheme));
        if (update != null) Line(PF("UpdateNote", update.Revision + 1, PresetEnvironment(update.Data)));
        Line(PF("Source", PresetEnvironment(data)));
        body.Children.Add(title);
        if (!saveOnly)
        {
            body.Children.Add(category);
            body.Children.Add(description);
            Line(P("Privacy"));
        }
        Line(P("Choose"));
        string action = P(saveOnly ? "Save" : update != null ? "Update" : "Publish");
        ContentDialog? dialog = null;
        void Update(int count)
        {
            if (dialog is null) return;
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(title.Text) && count > 0;
            dialog.PrimaryButtonText = $"{action} ({count})";
        }
        var selected = PickPresetSettings(body, preview, true, Update, update?.Data).Selected;
        dialog = PresetDialog("Edit", action, body, action);
        if (saveOnly) dialog.DefaultButton = ContentDialogButton.Primary;
        title.TextChanged += (_, _) => Update(selected.Count);
        Update(selected.Count);
        if (await ShowPresetDialogAsync(dialog) != ContentDialogResult.Primary ||
            selected.Count == 0 || string.IsNullOrWhiteSpace(title.Text)) return;
        var filtered = data with
        {
            Settings = data.Settings.Where(pair => selected.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
        if (saveOnly)
        {
            LauncherPresets.SaveLocal(title.Text.Trim(), filtered);
            await SwitchPresetScopeAsync("local", P("Saved"));
            return;
        }
        await WorkshopPresetsClient.PublishAsync(title.Text.Trim(), description.Text.Trim(),
            PresetCategories[category.SelectedIndex], filtered, update, _lifetime);
        await SwitchPresetScopeAsync("mine", P(update is null ? "Published" : "Updated"));
    }
}
