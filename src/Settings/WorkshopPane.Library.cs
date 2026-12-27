using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private enum LibraryView { All, Favorites, Recent }
    private LibraryView _libraryView;
    private WorkshopLibrary _library = WorkshopLibrary.Empty;
    private bool _libraryReadFailed;
    private int _libraryMenuGeneration;
    private readonly SemaphoreSlim _libraryGate = new(1, 1);
    private bool _detailOpen;

    private bool InLibraryView(WorkshopItem item) => _libraryView switch
    {
        LibraryView.Favorites => _library.Favorites.Contains(ItemKey(item.Kind, item.Id)),
        LibraryView.Recent => _library.Recent.Contains(ItemKey(item.Kind, item.Id)),
        _ => true
    };

    private string LibraryViewLabel(LibraryView view) => view switch
    {
        LibraryView.Favorites => T("workshopPresetScope_favorites", "收藏"),
        LibraryView.Recent => T("workshopRecent", "浏览历史"),
        _ => T("workshopFilterAll", "全部")
    };

    private void UpdateLibraryButton()
    {
        LibraryButton.Visibility = SubmitWebButton.Visibility;
        var label = T("workshopLibrary", "收藏与浏览历史");
        AutomationProperties.SetName(LibraryButton, label);
        AutomationProperties.SetItemStatus(LibraryButton, LibraryViewLabel(_libraryView));
        ToolTipService.SetToolTip(LibraryButton, label);
        LibraryIcon.Glyph = _libraryView switch
        {
            LibraryView.Favorites => "\uE735",
            LibraryView.Recent => "\uE81C",
            _ => "\uE734"
        };
        LibraryIcon.Foreground = _libraryView == LibraryView.All ? _textBrush : _accentBrush;
    }

    private async void LibraryButton_Click(object sender, RoutedEventArgs e)
    {
        int request = ++_libraryMenuGeneration;
        int generation = _cardGeneration;
        var previous = _library;
        bool loaded = await ReloadWorkshopLibraryAsync();
        if (request != _libraryMenuGeneration || generation != _cardGeneration ||
            _lifetime.IsCancellationRequested || !IsWorkshopPageActive || !LibraryButton.IsLoaded ||
            LibraryButton.Visibility != Visibility.Visible) return;
        if ((_libraryView == LibraryView.Recent && !previous.Recent.SequenceEqual(_library.Recent)) ||
            (_libraryView == LibraryView.Favorites && !previous.Favorites.SetEquals(_library.Favorites)))
            RenderList();
        if (!loaded) return;
        var menu = new MenuFlyout();
        foreach (var view in Enum.GetValues<LibraryView>())
        {
            var option = new MenuFlyoutItem { Text = LibraryViewLabel(view) };
            AutomationProperties.SetAutomationId(option, "WorkshopLibrary" + view);
            if (_libraryView == view)
            {
                option.Icon = new SymbolIcon(Symbol.Accept);
                AutomationProperties.SetItemStatus(option, T("shellActive", "已选中"));
            }
            option.Click += (_, _) =>
            {
                if (view == _libraryView || !IsWorkshopPageActive || _kindFilter is "save" or "preset") return;
                _libraryView = view;
                _batchSelectMode = false;
                _highlightedKey = null;
                _scrollToHighlighted = false;
                SoundRequested?.Invoke(this, "select");
                UpdateLibraryButton();
                WorkshopScrollViewer.ChangeView(null, 0, null, true);
                RenderList();
            };
            menu.Items.Add(option);
        }
        if (_library.Recent.Count != 0)
        {
            var clear = new MenuFlyoutItem { Text = T("workshopClearRecent", "") };
            AutomationProperties.SetAutomationId(clear, "WorkshopLibraryClear");
            clear.Click += async (_, _) =>
            {
                var dialog = LauncherDialog.Create(XamlRoot, DialogTheme, clear.Text,
                    LauncherDialog.Text(T("workshopClearRecentPrompt", ""), DialogTheme),
                    primaryButtonText: clear.Text, closeButtonText: T("cancel", "取消"),
                    defaultButton: ContentDialogButton.Close);
                AutomationProperties.SetAutomationId(dialog, "WorkshopLibraryClearDialog");
                if (await LauncherDialog.TryShowSerializedAsync(dialog, "workshop",
                    () => IsWorkshopPageActive && LibraryButton.IsLoaded && !_lifetime.IsCancellationRequested)
                    != ContentDialogResult.Primary) return;
                if (await ReloadWorkshopLibraryAsync(WorkshopLibrary.Change.ClearRecent)
                    && _libraryView == LibraryView.Recent && IsWorkshopPageActive) RenderList();
            };
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(clear);
        }
        menu.Opening += (_, _) => LauncherDialog.ApplyFlyoutPalette(menu, DialogTheme);
        menu.ShowAt(LibraryButton);
    }

    private async Task<bool> ReloadWorkshopLibraryAsync(WorkshopLibrary.Change? change = null, string key = "")
    {
        await _libraryGate.WaitAsync();
        try
        {
            if (_lifetime.IsCancellationRequested) return false;
            var snapshot = await Task.Run(() =>
            {
                string file = Path.Combine(LauncherPaths.DataDir, "workshop-library.json");
                return change is { } action ? WorkshopLibrary.Update(file, action, key) : WorkshopLibrary.Read(file);
            });
            if (_lifetime.IsCancellationRequested) return false;
            _library = snapshot;
            _libraryReadFailed = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or WaitHandleCannotBeOpenedException)
        {
            LauncherLog.Write("workshop", $"Library unavailable: {ex.GetType().Name}");
            if (change is null)
            {
                _library = WorkshopLibrary.Empty;
                _libraryReadFailed = true;
            }
            if (IsWorkshopPageActive && !_lifetime.IsCancellationRequested)
                StatusText.Text = T("workshopLibraryError", "");
            return false;
        }
        finally { _libraryGate.Release(); }
    }

    // Keep cards compact. Reuse the existing More flyout and only create its extra controls on demand.
    private void AttachLibraryActions(WorkshopItem item, StackPanel root, Border? preview, Button more,
        Flyout flyout, StackPanel actions, IReadOnlyList<string> details)
    {
        string key = ItemKey(item.Kind, item.Id);
        int generation = _cardGeneration;
        bool Current() => generation == _cardGeneration && more.IsLoaded && IsWorkshopPageActive &&
            !_lifetime.IsCancellationRequested;
        string FavoriteAction() => _library.Favorites.Contains(key)
            ? T("workshopPresetUnfavorite", "取消收藏") : T("workshopPresetFavorite", "收藏");

        Button? favorite = null;
        flyout.Opening += (_, _) =>
        {
            if (favorite is null)
            {
                var show = CreateActionButton(T("workshopViewDetails", "查看详情"), false, true,
                    $"WorkshopDetails_{item.Kind}_{item.Id}");
                show.HorizontalAlignment = HorizontalAlignment.Stretch;
                show.Click += async (_, _) =>
                {
                    flyout.Hide();
                    if (Current()) await ShowItemDetailsAsync();
                };
                favorite = CreateActionButton(FavoriteAction(), false, true, $"WorkshopFavorite_{item.Kind}_{item.Id}");
                favorite.HorizontalAlignment = HorizontalAlignment.Stretch;
                favorite.Click += async (_, _) =>
                {
                    flyout.Hide();
                    if (Current()) await ChangeFavoriteAsync(_library.Favorites.Contains(key));
                };
                actions.Children.Insert(0, show);
                actions.Children.Insert(1, favorite);
            }
            favorite.Content = FavoriteAction();
            AutomationProperties.SetName(favorite, FavoriteAction());
            LauncherDialog.ApplyFlyoutPalette(flyout, DialogTheme);
        };

        async Task ChangeFavoriteAsync(bool wasFavorite)
        {
            SoundRequested?.Invoke(this, "toggle");
            if (!await ReloadWorkshopLibraryAsync(wasFavorite ? WorkshopLibrary.Change.Remove :
                WorkshopLibrary.Change.Add, key) || !IsWorkshopPageActive) return;
            if (_libraryView == LibraryView.Favorites && !InLibraryView(item))
            {
                RenderList();
                LibraryButton.Focus(FocusState.Programmatic);
            }
            else if (Current()) StatusText.Text = T(wasFavorite ? "workshopPresetRemoved" : "workshopPresetAdded", "");
        }

        async Task ShowItemDetailsAsync()
        {
            if (_detailOpen || !Current()) return;
            _detailOpen = true;
            long? previewToken = null;
            try
            {
                double offset = WorkshopScrollViewer.VerticalOffset;
                string kind = _kindFilter, query = _searchQuery;
                var view = _libraryView;
                bool installed = _installedOnly;
                bool wasFavorite = _library.Favorites.Contains(key);
                var body = new StackPanel { Spacing = 10 };
                bool gallery = item.Kind == "theme" && item.PreviewImages.Count > 0;
                if (!gallery && preview is not null)
                {
                    // The card's normal download already validates size, host and image format.
                    var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 340 };
                    AutomationProperties.SetName(image, details[0]);
                    void SyncPreview()
                    {
                        image.Source = (preview.Background as ImageBrush)?.ImageSource;
                        image.Visibility = image.Source is null ? Visibility.Collapsed : Visibility.Visible;
                    }
                    SyncPreview();
                    previewToken = preview.RegisterPropertyChangedCallback(Border.BackgroundProperty, (_, _) => SyncPreview());
                    body.Children.Add(image);
                }
                foreach (string line in details.Skip(1)) body.Children.Add(LauncherDialog.Text(line, DialogTheme));
                var dialog = WorkshopForm("WorkshopItemDetails", details[0], body, FavoriteAction());
                dialog.CloseButtonText = T("close", "关闭");
                Task<bool>? visit = null;
                dialog.Opened += (_, _) => visit = ReloadWorkshopLibraryAsync(WorkshopLibrary.Change.Visit, key);
                var answer = gallery
                    ? await ShowThemeGalleryAsync(dialog, body, item, Current)
                    : await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current);
                if (!answer.HasValue || _lifetime.IsCancellationRequested) return;
                bool reorder = view == LibraryView.Recent && visit != null && await visit;
                if (_lifetime.IsCancellationRequested) return;
                if (IsWorkshopPageActive && kind == _kindFilter && query == _searchQuery &&
                    view == _libraryView && installed == _installedOnly && InLibraryView(item))
                {
                    var id = AutomationProperties.GetAutomationId(more);
                    if (reorder)
                    {
                        RenderList();
                        WorkshopScrollViewer.UpdateLayout();
                    }
                    var anchor = Current() ? more : _dynamicButtons.FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == id);
                    if (anchor?.IsLoaded == true) anchor.Focus(FocusState.Programmatic);
                    WorkshopScrollViewer.ChangeView(null, offset, null, true);
                }
                if (answer == ContentDialogResult.Primary) await ChangeFavoriteAsync(wasFavorite);
            }
            finally
            {
                if (previewToken is long token)
                    preview!.UnregisterPropertyChangedCallback(Border.BackgroundProperty, token);
                _detailOpen = false;
            }
        }

        async void OnTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        {
            e.Handled = true;
            await ShowItemDetailsAsync();
        }
        root.Tapped += OnTapped;
        if (preview is not null) preview.Tapped += OnTapped;
    }
}
