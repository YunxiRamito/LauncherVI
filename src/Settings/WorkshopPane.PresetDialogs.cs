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
            _presetNotice = StatusText.Text = P("Login");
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
    private HashSet<string> PickPresetSettings(StackPanel body, PresetPreview preview, bool exporting,
        Action<int> changed, PresetData? previous = null, bool pinSupported = false, HashSet<string>? omitted = null)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var active = preview.Changes.Where(c => c.Supported && (exporting || c.ChangesWith(pinSupported))).ToList();
        int groupIndex = 0;
        foreach (var group in active.GroupBy(c => c.Group))
        {
            var heading = PresetCheck($"Group_{groupIndex++}", $"{group.Key}  ({group.Count()})");
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var rows = new Dictionary<string, CheckBox>();
            void Recalculate()
            {
                int count = rows.Keys.Count(selected.Contains);
                heading.IsChecked = count == 0 ? false : count == rows.Count ? true : null;
                changed(selected.Count);
            }
            body.Children.Add(heading);
            foreach (var c in group)
            {
                string value = exporting || c.Before == c.After ? c.After : $"{c.Before}  →  {c.After}";
                if (!exporting && (c.Pinned || c.CanPin))
                    value += "  ·  " + P(c.Pinned ? "Pinned" : "PinEligible");
                bool include = (previous is null || previous.Settings.ContainsKey(c.Key)) && omitted?.Contains(c.Key) != true;
                var check = PresetCheck("Option_" + c.Key, $"{c.Label}  ·  {value}", include);
                check.Margin = new Thickness(18, 0, 0, 0);
                if (include) selected.Add(c.Key);
                rows.Add(c.Key, check);
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true) selected.Add(c.Key); else selected.Remove(c.Key);
                    Recalculate();
                };
                body.Children.Add(check);
            }
            heading.Click += (_, _) =>
            {
                foreach (var (key, check) in rows)
                {
                    check.IsChecked = heading.IsChecked;
                    if (heading.IsChecked == true) selected.Add(key); else selected.Remove(key);
                }
                Recalculate();
            };
            Recalculate();
        }
        return selected;
    }

    private async Task PreviewPresetAsync(string name, PresetData data, WorkshopPreset? item)
    {
        var body = new StackPanel { Spacing = 5 };
        void Line(string text) => body.Children.Add(LauncherDialog.Text(text, DialogTheme));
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
            await ShowPresetDialogAsync(PresetDialog("Preview", name, body, null));
            return;
        }
        Line(PF("Target", PresetEnvironment(target)));
        var preview = LauncherPresets.Preview(data, _language);
        var skipped = preview.Changes.Where(c => !c.Supported).Select(c => c.Label).ToArray();
        var summary = LauncherDialog.Text("", DialogTheme);
        body.Children.Add(summary);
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
            Line(P(preview.Compatibility == "incompatible" ? "CannotApply" : "Identical"));
            await ShowPresetDialogAsync(PresetDialog("Preview", name, body, null));
            return;
        }
        if (preview.Shared) Line(P("Shared"));
        Line(P("Automatic"));
        var pin = PresetCheck("Pin", P("Pin"));
        if (canPin || preview.Changes.Any(c => c.Pinned))
        {
            AutomationProperties.SetHelpText(pin, P("PinHint"));
            body.Children.Add(pin);
            Line(P("PinHint"));
        }
        var runningNotice = LauncherDialog.Text(P("GameRunning"), DialogTheme);
        AutomationProperties.SetLiveSetting(runningNotice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        body.Children.Add(runningNotice);
        var rows = new StackPanel { Spacing = 5 };
        if (_animateDetails)
            rows.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 6, IsStaggeringEnabled = false },
                new RepositionThemeTransition(), new AddDeleteThemeTransition(),
            };
        body.Children.Add(rows);
        string verb = P(_presetScope == "history" ? "Restore" : "Apply");
        ContentDialog? dialog = null;
        void Update(int count)
        {
            if (dialog is null) return;
            dialog.IsPrimaryButtonEnabled = count > 0 && !GameSettingsSession.IsRunning;
            dialog.PrimaryButtonText = $"{verb} ({count})";
        }
        var selected = PickPresetSettings(rows, preview, false, Update);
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
            selected = PickPresetSettings(rows, preview, false, Update, pinSupported: pinSupported, omitted: omitted);
            LauncherCornerStyle.Sweep(rows, _rounded);
            Update(selected.Count);
        };
        dialog = PresetDialog("Preview", name, body, verb);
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
        var selected = PickPresetSettings(body, preview, true, Update, update?.Data);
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
