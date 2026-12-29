using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private void ShareSave_Click(object sender, RoutedEventArgs args) =>
        _ = SaveActionAsync(() => EditSaveAsync());

    internal void ShareLocalSave(string root, string directory) =>
        _ = SaveActionAsync(() => EditSaveAsync(root: root, directory: directory));

    private void SaveFilter_Click(object sender, RoutedEventArgs args) =>
        _ = SaveActionAsync(FilterSavesAsync);

    private async Task SaveActionAsync(Func<Task> run)
    {
        if (_saveBusy || XamlRoot is null) return;
        SoundRequested?.Invoke(this, "selected");
        _saveBusy = true;
        _saveNotice = null;
        UpdateSaveToolbar();
        try { await run(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { _saveNotice = SaveError(error); }
        finally
        {
            _saveBusy = false;
            if (_kindFilter == "save") RenderList();
        }
    }

    private ContentDialog SaveDialog(string id, string title, StackPanel body, string primary) =>
        WorkshopForm("WorkshopSave" + id, title, body, primary);

    private static Task<ContentDialogResult> ShowSaveDialogAsync(ContentDialog dialog) =>
        LauncherDialog.ShowSerializedAsync(dialog, "workshop");

    private ComboBox SaveCombo(string id, string label, IEnumerable<string> items, int selected)
    {
        var combo = new LauncherComboBox
        {
            Header = label, ItemsSource = items.ToArray(), SelectedIndex = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 280,
        };
        AutomationProperties.SetAutomationId(combo, "WorkshopSave" + id);
        AutomationProperties.SetName(combo, label);
        combo.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(combo, _rounded);
        return combo;
    }

    private CheckBox SaveCheck(string id, string label, bool selected = false)
    {
        var check = new CheckBox
        {
            Content = label,
            IsChecked = selected, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(check, "WorkshopSave" + id);
        AutomationProperties.SetName(check, label);
        return check;
    }

    private TextBox SaveField(string id, int limit, string text = "")
    {
        var box = new TextBox
        {
            Header = S(id), Text = text, MaxLength = limit, AcceptsReturn = limit > 50,
            TextWrapping = TextWrapping.Wrap, MinHeight = limit > 50 ? 90 : 32, MaxHeight = 160,
        };
        AutomationProperties.SetAutomationId(box, "WorkshopSave" + id);
        return box;
    }

    private async Task FilterSavesAsync()
    {
        string all = T("workshopFilterAll", "");
        var category = SaveCombo("CategoryFilter", S("Category"),
            SaveCategories.Select(c => S("Category_" + c)).Prepend(all), _saveCategory);
        var progress = SaveCombo("ProgressFilter", S("Progress"), SaveRanges.Prepend(all), _saveRange);
        var tag = SaveCombo("TagFilter", S("Tags"), SaveTags.Select(t => S("Tag_" + t)).Prepend(all), _saveTag);
        var hide = SaveCheck("HideSpoilers", S("HideSpoilers"), _hideSaveSpoilers);
        var panel = new StackPanel { Spacing = 10, Children = { category, progress, tag, hide } };
        var dialog = SaveDialog("FilterDialog", S("Filter"), panel, S("Apply"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.SecondaryButtonText = S("Reset");
        var result = await ShowSaveDialogAsync(dialog);
        if (result == ContentDialogResult.None) return;
        bool reset = result == ContentDialogResult.Secondary;
        _saveCategory = reset ? 0 : category.SelectedIndex;
        _saveTag = reset ? 0 : tag.SelectedIndex;
        _saveRange = reset ? 0 : progress.SelectedIndex;
        _hideSaveSpoilers = !reset && hide.IsChecked == true;
        _saveLimit = 24;
    }

    private string ManualLabel(int? index) => string.Format(T("savesSlotManualBadgeFormat", "{0}"),
        index is int number ? LauncherSaves.ManualSlotLabel(number) : "");

    private string SlotLabel(SaveSlot slot)
    {
        string label = slot.IsAutosave ? T("savesSlotAutosaveBadge", "") : ManualLabel(slot.SlotNumber);
        string title = slot.CleanTitle.Length > 0 ? slot.CleanTitle : S("Unknown");
        return $"{label} · {title} · {slot.ModifiedLabel} · {slot.SizeLabel}";
    }

    private async Task EditSaveAsync(WorkshopSave? item = null, string? root = null, string? directory = null)
    {
        if (!CanManageSaves) { _saveNotice = S("Login"); await PromptLoginAsync(_saveNotice); return; }
        string? account = _saveAccount;
        var body = new StackPanel { Spacing = 10 };
        WorkshopSaveShare? source = null;
        if (item is null)
        {
            var settings = LauncherRuntime.Settings;
            var scope = WorkshopSaveScope.Capture(settings);
            if (root is not null && !StringComparer.OrdinalIgnoreCase.Equals(
                LauncherSaves.CanonicalPath(root), LauncherSaves.CanonicalPath(scope.Root)))
                throw new WorkshopSaveChangedException();
            var slots = await Task.Run(() => scope.ShareableSlots()
                .Where(slot => directory is null || string.Equals(slot.Dir, directory, StringComparison.OrdinalIgnoreCase))
                .ToList(), _lifetime);
            if (slots.Count == 0) { _saveNotice = directory is null ? S("NoSave") : T("savesFolderChanged", ""); return; }
            if (_kindFilter != "save" || !IsLoaded || account != _saveAccount) return;
            var selected = slots[0];
            if (slots.Count > 1)
            {
                var pick = SaveCombo("Source", S("Choose"), slots.Select(SlotLabel), -1);
                var choose = SaveDialog("ChooseDialog", S("Share"),
                    new StackPanel { Children = { pick } }, T("extraPageNext", ""));
                choose.IsPrimaryButtonEnabled = false;
                pick.SelectionChanged += (_, _) => choose.IsPrimaryButtonEnabled = pick.SelectedIndex >= 0;
                if (await ShowSaveDialogAsync(choose) != ContentDialogResult.Primary || pick.SelectedIndex < 0) return;
                selected = slots[pick.SelectedIndex];
            }
            source = await Task.Run(() => new WorkshopSaveShare(scope, selected, settings, _lifetime), _lifetime);
            if (_kindFilter != "save" || !IsLoaded || account != _saveAccount ||
                !ReferenceEquals(settings, LauncherRuntime.Settings) || !scope.Matches(settings)) return;
            body.Children.Add(LauncherDialog.Text(SlotLabel(selected), DialogTheme));
        }
        else if (item.Reason.Length > 0)
            body.Children.Add(LauncherDialog.Text(SaveReason(item), DialogTheme));

        var title = SaveField("Title", 50, item?.Title ?? "");
        var description = SaveField("Description", 500, item?.Description ?? "");
        var category = SaveCombo("Category", S("Category"), SaveCategories.Select(c => S("Category_" + c)),
            Math.Max(0, Array.IndexOf(SaveCategories, item?.Category ?? "other")));
        body.Children.Add(title);
        body.Children.Add(description);
        body.Children.Add(category);
        body.Children.Add(LauncherDialog.Text(S("Tags"), DialogTheme));
        var tags = SaveTags.ToDictionary(t => t, t => SaveCheck("Tag_" + t, S("Tag_" + t), item?.Tags.Contains(t) == true));
        foreach (var check in tags.Values) body.Children.Add(check);
        tags["vanilla"].Checked += (_, _) => tags["modified"].IsChecked = tags["mods"].IsChecked = false;
        tags["modified"].Checked += (_, _) => tags["vanilla"].IsChecked = false;
        tags["mods"].Checked += (_, _) => tags["vanilla"].IsChecked = false;
        var consent = SaveCheck("Consent", S("Consent"));
        body.Children.Add(consent);
        var dialog = SaveDialog("EditDialog", S(item is null ? "Share" : "Edit"), body, S("Submit"));
        void Validate() => dialog.IsPrimaryButtonEnabled = title.Text.Trim().Length >= 2 &&
            description.Text.Trim().Length >= 5 && consent.IsChecked == true;
        title.TextChanged += (_, _) => Validate();
        description.TextChanged += (_, _) => Validate();
        consent.Checked += (_, _) => Validate();
        consent.Unchecked += (_, _) => Validate();
        Validate();
        if (await ShowSaveDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (!CanManageSaves || account != _saveAccount) { _saveNotice = S("Login"); return; }
        StatusText.Text = S("Uploading");
        await WorkshopSavesClient.SubmitAsync(source, title.Text.Trim(), description.Text.Trim(),
            SaveCategories[category.SelectedIndex], SaveTags.Where(t => tags[t].IsChecked == true).ToArray(), item?.Id, _lifetime);
        if (account != _saveAccount || _kindFilter != "save") return;
        SetSaveScope(true);
        await LoadSavesAsync(S("Submitted"));
    }

    private async Task WithdrawSaveAsync(WorkshopSave item)
    {
        string? account = _saveAccount;
        var body = new StackPanel { Children = { LauncherDialog.Text(item.Title, DialogTheme) } };
        var dialog = SaveDialog("WithdrawDialog", S("WithdrawConfirm"), body, S("Withdraw"));
        if (await ShowSaveDialogAsync(dialog) != ContentDialogResult.Primary || account != _saveAccount) return;
        await WorkshopSavesClient.WithdrawAsync(item.Id, _lifetime);
        if (_kindFilter == "save" && account == _saveAccount) await LoadSavesAsync(S("Withdrawn"));
    }

    private async Task ReportSaveAsync(WorkshopSave item)
    {
        if (!CanManageSaves) { _saveNotice = S("Login"); await PromptLoginAsync(_saveNotice); return; }
        string? account = _saveAccount;
        var reason = SaveField("Reason", 300);
        var body = new StackPanel { Spacing = 10, Children = { LauncherDialog.Text(item.Title, DialogTheme), reason } };
        var dialog = SaveDialog("ReportDialog", S("Report"), body, S("Report"));
        dialog.IsPrimaryButtonEnabled = false;
        reason.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = reason.Text.Trim().Length > 0;
        if (await ShowSaveDialogAsync(dialog) != ContentDialogResult.Primary || account != _saveAccount) return;
        await WorkshopSavesClient.ReportAsync(item.Id, reason.Text.Trim(), _lifetime);
        _saveNotice = S("Reported");
    }

    private async Task ImportSaveAsync(WorkshopSave item)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        StatusText.Text = S("Downloading");
        using var import = await WorkshopSavesClient.PrepareAsync(item, settings, _lifetime);
        if (_kindFilter != "save" || !IsLoaded || Visibility != Visibility.Visible || CanShowSummary?.Invoke() == false) return;
        int reserved = settings.Saves.ReservedManualSlots.GetValueOrDefault(import.ReservationKey);
        var choices = import.Targets(reserved);
        if (choices.Count == 0) { _saveNotice = S("Profile"); return; }
        string Describe(SaveFolderMapping option) => option.Existing is { } previous
            ? $"{ManualLabel(option.SlotNumber)} · {previous.CleanTitle} · {previous.ModifiedLabel}"
            : $"{ManualLabel(option.SlotNumber)} · {T(WorkshopSaveImport.IsReserved(option, reserved) ?
                "savesReservedBadge" : "savesSlotFree", "")}";
        var destination = SaveCombo("Destination", T("savesSlotChoose", ""), choices.Select(Describe),
            choices.FindIndex(c => c.Existing is null));
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(LauncherDialog.Text(item.Title, DialogTheme));
        body.Children.Add(LauncherDialog.Text(item.Description, DialogTheme));
        body.Children.Add(LauncherDialog.Text(S("Target") + " · " + repo, DialogTheme));
        if (choices.All(c => c.Existing is not null)) body.Children.Add(LauncherDialog.Text(T("savesSlotSelectHint", ""), DialogTheme));
        body.Children.Add(destination);
        var dialog = SaveDialog("ImportDialog", S("Import"), body, S("Import"));
        dialog.IsPrimaryButtonEnabled = destination.SelectedIndex >= 0;
        destination.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = destination.SelectedIndex >= 0;
        if (await ShowSaveDialogAsync(dialog) != ContentDialogResult.Primary || destination.SelectedIndex < 0) return;
        var selected = choices[destination.SelectedIndex];
        bool confirmedReplace = false;
        if (selected.Existing is not null)
        {
            var replace = new StackPanel { Spacing = 8 };
            replace.Children.Add(LauncherDialog.Text(Describe(selected), DialogTheme));
            replace.Children.Add(LauncherDialog.Text(S("Replace"), DialogTheme));
            if (await ShowSaveDialogAsync(SaveDialog("ReplaceDialog", S("ReplaceConfirm"), replace,
                T("savesSlotBackupReplace", ""))) != ContentDialogResult.Primary) return;
            confirmedReplace = true;
        }
        if (repo != settings.Ui.SelectedRepo || !ReferenceEquals(settings, LauncherRuntime.Settings))
        {
            _saveNotice = T("savesFolderChanged", "");
            return;
        }
        StatusText.Text = T("savesImportWorking", "");
        var result = await import.ImportAsync(selected.SlotNumber!.Value, _lifetime, confirmedReplace);
        _saveNotice = result.Ok ? $"{S("Imported")} · {ManualLabel(selected.SlotNumber)}" :
            result.FailureOperation switch
            {
                "SaveChanged" or "SaveConflict" => T("savesFolderChanged", ""),
                "SaveBackup" => T("savesFolderBackupFailed", ""),
                "SaveBusy" => T("scoutDbGraphicsBusy", ""),
                _ => S("ImportFailed"),
            };
    }
}
