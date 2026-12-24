using System.Net;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private static readonly string[] SaveCategories = ["start", "mission", "free", "completed", "collection", "challenge", "other"];
    private static readonly string[] SaveTags = ["vanilla", "modified", "mods", "spoiler"];
    private static readonly string[] SaveRanges = ["0–25%", "25–50%", "50–75%", "75–100%"];
    private IReadOnlyList<WorkshopSave> _sharedSaves = [];
    private string? _saveAccount;
    private bool _mySaves, _saveLoading, _saveBusy;
    private int _saveGeneration, _saveCategory, _saveRange, _saveTag;
    private bool _hideSaveSpoilers;
    private string? _saveNotice;
    private int _saveLimit = 24;

    internal Button[] SaveButtons => [FilterSaveButton, ShareSaveButton, MySavesButton, SaveFilterButton];
    private string S(string key) => T("workshopSave" + key, "");
    private bool CanManageSaves => _saveAccount is not null && !string.IsNullOrEmpty(LauncherAccountClient.CurrentAccessToken);

    internal void SetSaveAccount(string? uid)
    {
        if (_saveAccount == uid) return;
        _saveAccount = uid;
        if (!_mySaves) return;
        // Never retain another player's private submissions after sign-out or account switching.
        _mySaves = false;
        _sharedSaves = [];
        _saveNotice = null;
        _saveGeneration++;
        if (_kindFilter == "save") _ = LoadSavesAsync();
    }

    private void UpdateSaveToolbar()
    {
        if (_kindFilter == "preset")
        {
            SaveActions.Visibility = Visibility.Collapsed;
            _saveGeneration++;
            return;
        }
        bool saves = _kindFilter == "save";
        InstalledOnlyCheckBox.Visibility = saves ? Visibility.Collapsed : Visibility.Visible;
        SaveActions.Visibility = saves ? Visibility.Visible : Visibility.Collapsed;
        SubmitWebButton.Visibility = saves ? Visibility.Collapsed : Visibility.Visible;
        DocsWebButton.Visibility = saves ? Visibility.Collapsed : Visibility.Visible;
        McpServiceButton.Visibility = !saves && _saveAccount is not null ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.PlaceholderText = saves ? S("Search") : T("workshopSearchPlaceholder", "");
        ToolTipService.SetToolTip(SearchBox, SearchBox.PlaceholderText);
        if (!saves)
        {
            _saveGeneration++;
            return;
        }
        ShareSaveText.Text = S("Share");
        AutomationProperties.SetName(ShareSaveButton, ShareSaveText.Text);
        MySavesText.Text = S(_mySaves ? "Public" : "Mine");
        AutomationProperties.SetName(MySavesButton, MySavesText.Text);
        ShareSaveButton.IsEnabled = MySavesButton.IsEnabled = SaveFilterButton.IsEnabled = !_saveBusy;
        var count = (_saveCategory > 0 ? 1 : 0) + (_saveRange > 0 ? 1 : 0) +
            (_saveTag > 0 ? 1 : 0) + (_hideSaveSpoilers ? 1 : 0);
        SaveFilterText.Text = count > 0 ? $"{S("Filter")} ({count})" : S("Filter");
        AutomationProperties.SetName(SaveFilterButton, SaveFilterText.Text);
    }

    private void MySaves_Click(object sender, RoutedEventArgs args)
    {
        if (!_mySaves && !CanManageSaves)
        {
            StatusText.Text = S("Login");
            return;
        }
        SoundRequested?.Invoke(this, "select");
        SetSaveScope(!_mySaves);
        _ = LoadSavesAsync();
    }

    private void SetSaveScope(bool mine)
    {
        _saveGeneration++;
        _mySaves = mine;
        _sharedSaves = [];
        _saveCategory = _saveTag = _saveRange = 0;
        _hideSaveSpoilers = false;
        _saveLimit = 24;
        SearchBox.Text = "";
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        UpdateSaveToolbar();
    }

    private async Task LoadSavesAsync(string? notice = null, int checks = 8)
    {
        int generation = ++_saveGeneration;
        _saveLoading = true;
        _saveNotice = notice;
        RenderList();
        try
        {
            var result = await WorkshopSavesClient.ListAsync(_mySaves, _lifetime);
            if (generation != _saveGeneration) return;
            if (_mySaves)
            {
                var update = result.FirstOrDefault(item => _sharedSaves.Any(previous =>
                    previous.Id == item.Id && previous.Status != item.Status));
                if (update is not null) _saveNotice = $"{update.Title} · {SaveStatus(update)}";
            }
            _sharedSaves = result;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            if (generation != _saveGeneration) return;
            _saveNotice = SaveError(error);
        }
        finally
        {
            if (generation == _saveGeneration)
            {
                _saveLoading = false;
                RenderList();
            }
        }

        if (_mySaves && checks > 0 && _sharedSaves.Any(s => s.Status is "pending" or "publishing"))
            _ = PollSaveStatusAsync(generation, checks);
    }

    private async Task PollSaveStatusAsync(int generation, int checks)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(8), _lifetime); }
        catch (OperationCanceledException) { return; }
        if (generation == _saveGeneration && IsLoaded && Visibility == Visibility.Visible &&
            CanShowSummary?.Invoke() == true && !_saveBusy)
            await LoadSavesAsync(_saveNotice, checks - 1);
    }

    private string SaveError(Exception error) => error switch
    {
        WorkshopSaveProfileException => S("Profile"),
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => S("Login"),
        HttpRequestException { StatusCode: HttpStatusCode.Conflict } => S("Conflict"),
        HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge } => S("Large"),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => S("Limit"),
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity } => S("Invalid"),
        HttpRequestException or OperationCanceledException => T("workshopLoadFailed", ""),
        _ => S("Error"),
    };

    private string SaveReason(WorkshopSave item) => item.Reason == "text_rejected" ? S("TextRejected") : item.Reason;

    private string SaveStatus(WorkshopSave item) => item.Status switch
    {
        "pending" or "review" or "publishing" or "published" or "rejected" or "withdrawn" => S("Status_" + item.Status),
        _ => S("Status_review"),
    };

    private bool MatchesSave(WorkshopSave item)
    {
        if (_saveCategory > 0 && item.Category != SaveCategories[_saveCategory - 1]) return false;
        if (_saveTag > 0 && !item.Tags.Contains(SaveTags[_saveTag - 1])) return false;
        if (_hideSaveSpoilers && item.Tags.Contains("spoiler")) return false;
        if (_saveRange > 0 && (item.Progress is not { } value ||
            Math.Min(3, (int)(value / 25)) != _saveRange - 1)) return false;
        string query = _searchQuery.Trim();
        return query.Length == 0 || $"{item.Title} {item.Mission} {item.Description} {item.Author} {item.Port}"
            .Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RenderSaves()
    {
        UpdateSaveToolbar();
        var entries = _sharedSaves.Where(MatchesSave).ToList();
        StatusText.Text = _saveNotice ?? (_saveLoading ? T("workshopLoading", "")
            : entries.Count == 0 ? T("workshopEmpty", "") : string.Format(T("workshopCount", "{0}"), entries.Count));
        foreach (var entry in entries.Take(_saveLimit))
            ItemsHost.Children.Add(BuildSaveCard(entry));
        if (entries.Count > _saveLimit)
        {
            var more = CreateActionButton(S("More"), false, true, "WorkshopSaveMore");
            more.Click += (_, _) => { _saveLimit += 24; RenderList(); };
            ItemsHost.Children.Add(more);
        }
        ArrangeTiles(ItemsHost.ActualWidth, force: true);
    }

    private string SaveMetadata(WorkshopSave item)
    {
        var labels = new List<string> { item.Author, item.Port, item.Build, LauncherPaths.FormatBytes(item.Size) };
        if (item.UpdatedAt != default) labels.Add(item.UpdatedAt.ToLocalTime().ToString("g"));
        return string.Join(" · ", labels.Where(label => !string.IsNullOrWhiteSpace(label)));
    }

    private Border BuildSaveCard(WorkshopSave item)
    {
        var body = new StackPanel { Spacing = 6 };
        var card = new Border
        {
            Background = _cardBrush, BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            Padding = new Thickness(12), Child = body,
        };
        LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, new CornerRadius(8), _rounded);
        AutomationProperties.SetAutomationId(card, $"WorkshopSave_{item.Id}");
        void Label(string value, bool accent = false, int lines = 2, bool title = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var text = new TextBlock
            {
                Text = value, FontSize = title ? 15 : 12, TextWrapping = TextWrapping.Wrap,
                Foreground = accent ? _accentBrush : title ? _textBrush : _mutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = lines,
            };
            if (title) text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ToolTipService.SetToolTip(text, value);
            body.Children.Add(text);
        }

        Label(item.Title, title: true);
        if (_mySaves)
        {
            Label(SaveStatus(item), accent: true);
            Label(SaveReason(item));
        }
        string progress = item.Progress is { } number ? $"{number:0.##}%" : S("Unknown");
        Label(string.Join(" · ", new[] { progress, item.Mission }.Where(x => x.Length > 0)), accent: true);
        if (item.Progress is { } percent)
            body.Children.Add(new ProgressBar { Value = Math.Clamp(percent, 0, 100), Foreground = _accentBrush });
        Label(item.Description, lines: 4);
        Label(SaveMetadata(item));
        Label(string.Join(" · ", SaveTags.Where(item.Tags.Contains).Select(t => S("Tag_" + t))
            .Prepend(S("Category_" + (SaveCategories.Contains(item.Category) ? item.Category : "other")))));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Action(string name, bool primary, Func<Task> task)
        {
            var button = CreateActionButton(S(name), primary, !_saveBusy, $"WorkshopSave{name}_{item.Id}");
            if (_animateDetails) LauncherButtonMotion.AttachFade(button);
            button.Click += (_, _) => _ = SaveActionAsync(task);
            actions.Children.Add(button);
        }
        if (_mySaves)
        {
            if (item.Status is "published" or "rejected") Action("Edit", true, () => EditSaveAsync(item));
            if (item.Status != "withdrawn") Action("Withdraw", false, () => WithdrawSaveAsync(item));
        }
        else
        {
            Action("Import", true, () => ImportSaveAsync(item));
            Action("Report", false, () => ReportSaveAsync(item));
        }
        if (actions.Children.Count > 0) body.Children.Add(actions);
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }
}
