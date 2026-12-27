using System.Net;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private static readonly string[] PresetCategories = ["general", "performance", "graphics", "controls", "other"];
    private readonly List<WorkshopPreset> _presets = [];
    private readonly Dictionary<string, Button> _presetLikeButtons = [];
    private readonly HashSet<(string Account, string Id)> _pendingLikes = [];
    private IReadOnlyList<LocalPreset> _localPresets = [];
    private PresetData? _presetTarget;
    private string? _presetAccount, _presetNotice;
    private string _presetScope = "all";
    private bool _presetBusy, _presetLoading, _presetHasMore;
    private int _presetOffset, _localLimit = 24;
    private CancellationTokenSource? _presetRequest;
    private sealed record PresetFilter(string Repo, string Version, string Endpoint, string? Category, bool Compatible);
    private PresetFilter? _presetFilter;

    internal event EventHandler? PresetApplied;
    internal Button[] PresetButtons => [FilterPresetButton, PresetScopeButton, PresetFilterButton, PresetSaveButton, PresetPublishButton, PresetEmptyButton];

    private string P(string key) => T("workshopPreset" + key, "");
    private string PF(string key, params object[] values) => string.Format(P(key), values);
    private static string PresetEnvironment(PresetData data) =>
        string.Join(" · ", new[] { data.RepositoryId, data.GameVersion, data.EndpointId }.Where(s => s.Length > 0));
    private bool PresetSignedIn => !string.IsNullOrEmpty(_presetAccount) && !string.IsNullOrEmpty(LauncherAccountClient.CurrentAccessToken);
    private bool LocalScope => _presetScope is "local" or "history";
    private PresetFilter CurrentPresetFilter => _presetFilter ?? (_presetScope == "all" && _presetTarget is { } current
        ? new(current.RepositoryId, current.GameVersion, "", null, true) : new("", "", "", null, false));

    internal void SetPresetAccount(string? uid)
    {
        if (uid == _presetAccount) return;
        _presetAccount = uid;
        _presetRequest?.Cancel();
        _presets.Clear();
        _presetNotice = null;
        if (_presetScope is "mine" or "favorites")
        {
            _presetScope = "all";
            _presetFilter = null;
        }
        if (_kindFilter == "preset") _ = LoadPresetsAsync();
    }

    private void UpdatePresetToolbar()
    {
        bool active = _kindFilter == "preset";
        if (!active && PresetTools.Visibility == Visibility.Collapsed) return;
        if (!active) PresetEmptyPanel.Visibility = Visibility.Collapsed;
        SearchBox.MaxLength = active ? 200 : 0;
        PresetTargetText.Visibility = PresetTools.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.PlaceholderText = active ? P("Search") : T("workshopSearchPlaceholder", "");
        ToolTipService.SetToolTip(SearchBox, active ? P("Search") : T("workshopSubtitle", ""));
        if (!active)
        {
            _presetRequest?.Cancel();
            RefreshButton.IsEnabled = !_loading;
            return;
        }

        // LauncherFocusFrost owns Button.Content. Keep the visual tree stable during refresh.
        static void Label(Button button, TextBlock text, string value, string suffix = "")
        {
            text.Text = value + suffix;
            AutomationProperties.SetName(button, value);
        }
        Label(PresetScopeButton, PresetScopeText, P("Scope_" + _presetScope));
        Label(PresetFilterButton, PresetFilterText, P("Filter"), _presetFilter is null ? "" : " •");
        Label(PresetSaveButton, PresetSaveText, P("Save"));
        Label(PresetPublishButton, PresetPublishText, P("Publish"));
        foreach (var button in PresetButtons.Skip(1)) button.IsEnabled = !_presetBusy;
        PresetPublishButton.IsEnabled = PresetSaveButton.IsEnabled = !_presetBusy && _presetTarget is not null;
        RefreshButton.IsEnabled = !_presetBusy && !_presetLoading;
        PresetTargetText.Text = _presetTarget is { } data ? PF("Target", PresetEnvironment(data)) : P("NoProfile");
        var f = CurrentPresetFilter;
        if (_presetFilter is not null)
        {
            var terms = new[] { f.Repo, f.Version, f.Endpoint, f.Category is null ? "" : P("Category_" + f.Category),
                f.Compatible ? P("CompatibleOnly") : "" }.Where(s => !string.IsNullOrEmpty(s));
            PresetTargetText.Text += "\n" + P("Filter") + " · " + (terms.Any() ? string.Join(" · ", terms) : T("workshopFilterAll", ""));
        }
        else if (f.Compatible) PresetTargetText.Text += " · " + P("CompatibleOnly");
    }

    private void PresetScope_Click(object sender, RoutedEventArgs args)
    {
        var menu = new MenuFlyout();
        foreach (var scope in new[] { "all", "favorites", "mine", "local", "history" })
        {
            var entry = new MenuFlyoutItem { Text = P("Scope_" + scope) };
            if (scope == _presetScope) entry.Icon = new SymbolIcon(Symbol.Accept);
            AutomationProperties.SetAutomationId(entry, "WorkshopPresetScope_" + scope);
            entry.Click += (_, _) =>
            {
                if (scope is "mine" or "favorites" && !PresetSignedIn)
                {
                    _ = PromptLoginAsync(P("Login"));
                    return;
                }
                SoundRequested?.Invoke(this, "select");
                _ = SwitchPresetScopeAsync(scope);
            };
            menu.Items.Add(entry);
        }
        menu.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(menu, DialogTheme);
        menu.ShowAt(PresetScopeButton);
    }

    private Task SwitchPresetScopeAsync(string scope, string? notice = null)
    {
        _presetScope = scope;
        _presetFilter = null;
        _searchQuery = SearchBox.Text = "";
        WorkshopScrollViewer.ChangeView(null, 0, null, true);
        return LoadPresetsAsync(notice);
    }

    private async Task LoadPresetsAsync(string? notice = null, bool append = false, bool debounce = false)
    {
        _presetRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _presetRequest = request;
        _presetLoading = true;
        _presetNotice = notice;
        if (!append)
        {
            _presets.Clear();
            _localPresets = [];
            _presetOffset = 0;
            _localLimit = 24;
            _presetHasMore = false;
        }
        try
        {
            if (debounce)
            {
                // Retire old cards and the previous page's More action before
                // it can cancel the pending search and append to the new query.
                RenderList();
                await Task.Delay(300, request.Token);
            }
            request.Token.ThrowIfCancellationRequested();
            if (!append)
            {
                _presetTarget = null;
                try { _presetTarget = LauncherPresets.Capture(); }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                    or System.IO.InvalidDataException or System.Text.DecoderFallbackException)
                {
                    // A damaged local profile should not prevent browsing the community or backup lists.
                    _presetNotice = P("Error");
                }
                WorkshopScrollViewer.ChangeView(null, 0, null, true);
            }
            var f = CurrentPresetFilter;
            if (LocalScope)
            {
                _localPresets = LauncherPresets.ListLocal();
                return;
            }
            RenderList();
            var page = await WorkshopPresetsClient.ListAsync(_presetScope, f.Repo, f.Version, _searchQuery.Trim(),
                _presetOffset, request.Token, f.Category, f.Endpoint);
            request.Token.ThrowIfCancellationRequested();
            _presets.AddRange(page.Items.Where(item => !_presets.Any(previous => previous.Id == item.Id)));
            _presetOffset += page.Items.Length;
            _presetHasMore = page.HasMore && page.Items.Length > 0;
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
                _presetNotice ??= error is HttpRequestException { StatusCode: null or HttpStatusCode.NotFound or
                    HttpStatusCode.ServiceUnavailable } or OperationCanceledException ? P("Unavailable") : PresetError(error);
        }
        finally
        {
            if (ReferenceEquals(request, _presetRequest))
            {
                _presetRequest = null;
                _presetLoading = false;
                if (_kindFilter == "preset") RenderList();
            }
        }
    }

    private string PresetError(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => P("Login"),
        HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.Forbidden or HttpStatusCode.NotFound } => P("Stale"),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => P("Quota"),
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge
            or HttpStatusCode.UnprocessableEntity or HttpStatusCode.UnsupportedMediaType } => P("Invalid"),
        HttpRequestException or OperationCanceledException => T("workshopLoadFailed", ""),
        _ => P("Error"),
    };

    private string PresetCompatibility(PresetData data) => _presetTarget is { } target
        ? LauncherPresets.Compatibility(data, target) : "incompatible";

    private bool HasPresetFilters => _searchQuery.Trim().Length != 0 ||
        CurrentPresetFilter != new PresetFilter("", "", "", null, false);

    private void PresetEmpty_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "select");
        if (_presetScope == "all" && !HasPresetFilters)
            _ = SwitchPresetScopeAsync("local");
        else
        {
            _presetScope = "all";
            _presetFilter = new("", "", "", null, false);
            _searchQuery = SearchBox.Text = "";
            _ = LoadPresetsAsync();
        }
        PresetScopeButton.Focus(FocusState.Programmatic);
    }

    private string LikeLabel(WorkshopPreset row) => P(row.Liked ? "Liked" : "Like") + " " + row.Likes;

    // Keep scroll position, loaded pages and focus. The mutation already returns the
    // server's count (including concurrent likes), so there is no catalog read here.
    private async Task ToggleLikeAsync(string id, string? account, Button source)
    {
        if (_presetBusy || _kindFilter != "preset" || _lifetime.IsCancellationRequested ||
            account != _presetAccount || _presetLikeButtons.GetValueOrDefault(id) != source) return;
        if (account is null || !PresetSignedIn)
        {
            _presetNotice = P("Login");
            await PromptLoginAsync(_presetNotice);
            return;
        }
        var row = _presets.Find(p => p.Id == id);
        if (row is null || !_pendingLikes.Add((account, id))) return;
        SoundRequested?.Invoke(this, "selected");
        source.IsEnabled = false;
        bool Current() => !_lifetime.IsCancellationRequested && account == _presetAccount && _kindFilter == "preset";
        try
        {
            var result = await WorkshopPresetsClient.LikeAsync(id, !row.Liked, _lifetime);
            if (!Current()) return;
            int index = _presets.FindIndex(p => p.Id == id);
            if (index < 0) return;
            var updated = _presets[index] with { Liked = result.Liked, Likes = result.Likes };
            _presets[index] = updated;
            if (_presetLikeButtons.TryGetValue(id, out var button))
            {
                string label = LikeLabel(updated);
                button.Content = label;
                AutomationProperties.SetName(button, label);
            }
        }
        catch (Exception error)
        {
            if (Current() && _presetLikeButtons.ContainsKey(id))
                _presetNotice = StatusText.Text = PresetError(error);
        }
        finally
        {
            _pendingLikes.Remove((account, id));
            if (Current() && _presetLikeButtons.TryGetValue(id, out var button))
                button.IsEnabled = !_presetBusy;
        }
    }

    private void RenderPresets()
    {
        UpdatePresetToolbar();
        var f = CurrentPresetFilter;
        bool more;
        if (LocalScope)
        {
            static bool Match(string actual, string expected) => expected.Length == 0 ||
                string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            var local = _localPresets.Where(item => item.IsBackup == (_presetScope == "history")
                && Match(item.Data.RepositoryId, f.Repo) && Match(item.Data.GameVersion, f.Version)
                && Match(item.Data.EndpointId, f.Endpoint)
                && $"{item.Name} {PresetEnvironment(item.Data)}".Contains(_searchQuery.Trim(), StringComparison.OrdinalIgnoreCase)
                && (!f.Compatible || PresetCompatibility(item.Data) != "incompatible")).ToList();
            foreach (var row in local.Take(_localLimit))
                ItemsHost.Children.Add(PresetCard(row.Id, row.IsBackup ? P("Backup") : row.Name, row.CreatedAt, row.Data));
            more = local.Count > _localLimit;
        }
        else
        {
            foreach (var row in _presets)
                if (!f.Compatible || PresetCompatibility(row.Data) != "incompatible")
                    ItemsHost.Children.Add(PresetCard(row.Id, row.Title, row.UpdatedAt, row.Data, row));
            more = _presetHasMore;
        }
        var count = ItemsHost.Children.Count;
        StatusText.Text = _presetNotice ?? (_presetLoading ? T("workshopLoading", "") : PF("Count", count));
        bool empty = !_presetLoading && count == 0 && !more;
        PresetEmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            PresetEmptyTitle.Text = P("EmptyTitle");
            PresetEmptyHint.Text = P(!HasPresetFilters && LocalScope
                ? _presetScope == "local" ? "EmptyLocal" : "EmptyHistory" : "EmptyHint");
            PresetEmptyActionText.Text = P(_presetScope == "all" && !HasPresetFilters ? "Scope_local" : "BrowseAll");
            AutomationProperties.SetName(PresetEmptyButton, PresetEmptyActionText.Text);
        }
        if (more)
        {
            int generation = _cardGeneration;
            var button = CreateActionButton(P("More"), false, !_presetBusy && !_presetLoading, "WorkshopPresetMore");
            button.Click += (_, _) =>
            {
                if (generation != _cardGeneration || _presetLoading || _kindFilter != "preset") return;
                if (LocalScope) { _localLimit += 24; RenderList(); }
                else _ = LoadPresetsAsync(append: true);
            };
            ItemsHost.Children.Add(button);
        }
        ArrangeTiles(ItemsHost.ActualWidth, force: true);
    }

    private Border PresetCard(string id, string name, DateTimeOffset date, PresetData data, WorkshopPreset? item = null)
    {
        var body = new StackPanel { Spacing = 5 };
        var layout = new Grid { RowSpacing = 7 };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(body);
        var card = new Border
        {
            Background = _cardBrush, BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8), Child = layout,
        };
        LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, new CornerRadius(8), _rounded);
        AutomationProperties.SetAutomationId(card, "WorkshopPreset_" + id);
        void Line(string value, bool title = false, bool accent = false, int lines = 2)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var text = new TextBlock
            {
                Text = value, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = lines, Foreground = title ? _textBrush : accent ? _accentBrush : _mutedBrush,
                FontSize = title ? 15 : 12,
            };
            if (title) text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ToolTipService.SetToolTip(text, value);
            body.Children.Add(text);
        }

        Line(name, title: true);
        if (item is not null)
        {
            Line($"{item.Author} · v{item.Revision} · {P("Category_" + item.Category)}");
            if (item.Status == "hidden") Line(P("Hidden"), accent: true);
            Line(item.Description, lines: 3);
        }
        Line($"{PresetEnvironment(data)} · {date.ToLocalTime():g}");
        Line($"{P(PresetCompatibility(data))} · {PF("Settings", data.Settings.Count)}", accent: true);
        Button? like = null, more = null;
        int generation = _cardGeneration;
        string? account = _presetAccount;
        Button ButtonFor(string label, string action, bool primary = false)
        {
            var button = CreateActionButton(label, primary, !_presetBusy, $"WorkshopPreset{action}_{id}");
            if (_animateDetails) LauncherButtonMotion.AttachFade(button);
            return button;
        }
        void Run(Func<Task> task, bool accountNeeded)
        {
            if (generation != _cardGeneration || account != _presetAccount || _kindFilter != "preset") return;
            _ = PresetActionAsync(task, accountNeeded);
        }
        var preview = ButtonFor(P(_presetScope == "history" ? "Restore" : "Compare"), "Compare", true);
        preview.Click += (_, _) => Run(() => PreviewPresetAsync(name, data, item), false);

        var menu = new MenuFlyout();
        void Extra(string key, Func<Task> task, bool accountNeeded = true)
        {
            var action = new MenuFlyoutItem { Text = P(key) };
            AutomationProperties.SetAutomationId(action, $"WorkshopPreset{key}_{id}");
            action.Click += (_, _) => Run(task, accountNeeded);
            menu.Items.Add(action);
        }
        if (item is not null)
        {
            if (item.Status == "published")
            {
                like = ButtonFor(LikeLabel(item), "Like");
                _presetLikeButtons[id] = like;
                if (account is not null && _pendingLikes.Contains((account, id))) like.IsEnabled = false;
                like.Click += (_, _) => _ = ToggleLikeAsync(id, account, like);
                Extra(item.Favorited ? "Unfavorite" : "Favorite", async () =>
                {
                    await WorkshopPresetsClient.FavoriteAsync(id, !item.Favorited, _lifetime);
                    await LoadPresetsAsync(P(item.Favorited ? "Removed" : "Added"));
                });
                if (item.Mine) Extra("Update", () => EditPresetAsync(item));
                else Extra("Report", () => ConfirmPresetAsync("Report", name, () => WorkshopPresetsClient.ReportAsync(id, _lifetime)));
            }
            if (item.Mine)
                Extra("Delete", () => ConfirmPresetAsync("Delete", name, () => WorkshopPresetsClient.DeleteAsync(item, _lifetime)));
        }
        else
        {
            Extra("Publish", () => EditPresetAsync(local: data, localName: name));
            Extra("Delete", () => ConfirmPresetAsync("Delete", name, () =>
            {
                LauncherPresets.DeleteLocal(id);
                return Task.CompletedTask;
            }), false);
        }

        if (menu.Items.Count != 0)
        {
            more = CreateMoreButton($"WorkshopPresetActions_{id}", !_presetBusy);
            if (_animateDetails) LauncherButtonMotion.AttachFade(more);
            menu.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(menu, DialogTheme);
            more.Flyout = menu;
        }
        AddCardActions(layout, preview, more, like);
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }
}
