using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

// Only display data and opaque commands reach the ListView, including in recycled containers.
internal sealed class MultiplayerPickerEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    internal required int Index { get; init; }
    internal required string Title { get; init; }
    internal required string Summary { get; init; }
    internal required string Last { get; init; }
    internal required string Status { get; init; }
    internal required string AccessibleStatus { get; init; }
    internal required MultiplayerPresence Presence { get; init; }
    internal required bool Current { get; init; }
    internal required Action Select { get; init; }
    internal Action<MultiplayerPickerEntry>? LoadIcon { get; set; }
    internal Visibility Checkmark => Current ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility SummaryVisibility => Summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility LastVisibility => Last.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility Online => Presence.Count is not null ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility Busy => Presence.Busy ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility Offline => Presence.Count is null && !Presence.Busy ? Visibility.Visible : Visibility.Collapsed;
    internal CornerRadius CardRadius { get; set; }
    internal CornerRadius IconRadius { get; set; }
    internal Brush? Ink { get; set; }
    internal Brush? Muted { get; set; }
    internal Brush? Accent { get; set; }
    internal Brush? Soft { get; set; }
    internal Brush? Card { get; set; }
    internal Brush? BorderBrush { get; set; }
    internal ImageSource? Icon { get; private set; }
    internal Visibility Placeholder => Icon is null ? Visibility.Visible : Visibility.Collapsed;

    internal void SetIcon(ImageSource source)
    {
        Icon = source;
        PropertyChanged?.Invoke(this, new(nameof(Icon)));
        PropertyChanged?.Invoke(this, new(nameof(Placeholder)));
    }
}

public sealed partial class MultiplayerPickerPanel : UserControl
{
    internal sealed record Commands(Action Refresh, Action CancelIcons);
    private Commands? _commands;
    private FrameworkElement? _anchor;
    private IReadOnlyList<MultiplayerPickerEntry> _entries = [];
    private Brush? _accent, _soft, _muted, _card, _border;
    private string _empty = "", _noMatch = "", _close = "";
    private Storyboard? _motion;
    private bool _closing, _reduceMotion;
    private Action? _afterClose;
    internal bool IsOpen => Visibility == Visibility.Visible;
    internal event EventHandler? Dismissed;

    public MultiplayerPickerPanel()
    {
        InitializeComponent();
        SizeChanged += (_, _) => FitSheet();
    }

    internal void ShareAppearance(LauncherRepositoryPickerPanel repository)
    {
        (_accent, _soft, _muted) = repository.ShareSheetAppearance(Sheet, Scrim);
        if (_accent is null) return;
        Brush Resource(string key) => (Brush)repository.Resources[key];
        _card = Resource("PanelCardBrush");
        _border = Resource("PanelCardBorderBrush");
        Heading.Foreground = SearchBox.Foreground = Resource("PanelTextBrush");
        SearchBox.Background = Resource("PanelControlBrush");
        SearchBox.BorderBrush = Resource("PanelControlStrokeBrush");
        Empty.Foreground = _muted;
        foreach (var button in new[] { SearchToggle, Refresh })
            button.Style = (Style)repository.Resources["PickerCommand"];
    }

    internal void Show(FrameworkElement anchor, IReadOnlyList<MultiplayerPickerEntry> entries, Commands commands,
        Func<string, string> t, string noMatch, string close, bool reduceMotion)
    {
        if (IsOpen) return;
        _anchor = anchor;
        _commands = commands;
        _entries = entries;
        _reduceMotion = reduceMotion;
        _empty = t("empty");
        _noMatch = noMatch;
        _close = close;
        Heading.Text = t("allServers");
        AutomationProperties.SetName(Servers, Heading.Text);
        SearchBox.PlaceholderText = t("searchServers");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        SetSearch(false);
        Label(Refresh, t("refresh"));
        bool rounded = LauncherCornerStyle.RoundedFor(this);
        foreach (var row in entries)
        {
            row.CardRadius = new CornerRadius(rounded ? 8 : 0);
            row.IconRadius = new CornerRadius(rounded ? 6 : 0);
            row.Ink = Heading.Foreground;
            row.Muted = _muted ?? Foreground;
            row.Accent = _accent ?? Foreground;
            row.Soft = _soft;
            row.Card = row.Current ? _soft : _card;
            row.BorderBrush = row.Current ? _accent : _border;
        }
        LauncherButtonMotion.SetSheetState(Sheet, SheetScale, SheetMotion, false, Scrim);
        Visibility = Visibility.Visible;
        FitSheet();
        Filter();
        Animate(true);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsOpen || _closing || _commands != commands || SearchBox.Visibility == Visibility.Visible) return;
            FocusRow(Servers.SelectedItem ?? entries.FirstOrDefault());
        });
    }

    private void FitSheet()
    {
        if (!IsOpen || _anchor is not { } anchor || Parent is not FrameworkElement parent) return;
        const double width = 420;
        var point = anchor.TransformToVisual(parent).TransformPoint(new Windows.Foundation.Point(0, 0));
        double right = Math.Max(12, parent.ActualWidth - point.X - width);
        new LauncherPickerDock(right, parent.ActualHeight - point.Y + 6, null).Arrange(this, Sheet, width);
        // Vertical padding, the toolbar, its gap and the sheet border.
        const double chromeHeight = 16 + 30 + 6 + 2;
        Sheet.Height = Math.Min(Sheet.MaxHeight, chromeHeight + 59 * Math.Max(1, _entries.Count));
    }

    private static void Label(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private void Servers_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not MultiplayerPickerEntry entry) return;
        var container = args.ItemContainer;
        container.CornerRadius = entry.CardRadius;
        AutomationProperties.SetAutomationId(container, "E5MenuServer" + entry.Index);
        AutomationProperties.SetName(container, string.Join(" · ", new[] { entry.Title, entry.Summary,
            entry.AccessibleStatus, entry.Last }.Where(s => s.Length > 0)));
        if (_closing || entry.LoadIcon is not { } load) return;
        entry.LoadIcon = null;
        load(entry);
    }

    private void Servers_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is MultiplayerPickerEntry entry) Close(entry.Select);
    }

    private void Refresh_Click(object sender, RoutedEventArgs args) => Close(_commands?.Refresh);

    private void SearchBox_Changed(object sender, TextChangedEventArgs args)
    {
        if (IsOpen && !_closing) Filter();
    }

    private void Filter()
    {
        string query = SearchBox.Text.Trim();
        var matches = query.Length == 0 ? _entries : _entries.Where(entry =>
            entry.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            entry.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Servers.ItemsSource = matches;
        Servers.SelectedItem = matches.FirstOrDefault(s => s.Current);
        if (Servers.SelectedItem is { } selected) Servers.ScrollIntoView(selected);
        Empty.Text = query.Length == 0 ? _empty : _noMatch;
        Empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusRow(object? target)
    {
        if (target is null) { Refresh.Focus(FocusState.Programmatic); return; }
        Servers.ScrollIntoView(target);
        if (Servers.ContainerFromItem(target) is ListViewItem row) row.Focus(FocusState.Programmatic);
        else Servers.Focus(FocusState.Programmatic);
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_closing || Servers.Items.Count == 0 || args.Key is not (VirtualKey.Down or VirtualKey.Enter)) return;
        args.Handled = true;
        if (args.Key == VirtualKey.Enter && Servers.Items.Count == 1)
            Close(((MultiplayerPickerEntry)Servers.Items[0]).Select);
        else FocusRow(Servers.Items[0]);
    }

    private void SearchToggle_Click(object sender, RoutedEventArgs args) => SetSearch(SearchBox.Visibility != Visibility.Visible);

    private void SetSearch(bool open)
    {
        if (!open) SearchBox.Text = "";
        Heading.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SearchGlyph.Glyph = open ? "\uE711" : "\uE721";
        Label(SearchToggle, open ? _close : SearchBox.PlaceholderText);
        if (open) SearchBox.Focus(FocusState.Programmatic);
        else if (IsOpen) SearchToggle.Focus(FocusState.Programmatic);
    }

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        if (!_closing) Dismiss();
    }

    internal void RequestBack()
    {
        if (!IsOpen || _closing) return;
        if (SearchBox.Visibility == Visibility.Visible) SetSearch(false);
        else Dismiss();
    }

    internal void Dismiss()
    {
        _afterClose = null;
        Close(null);
    }

    private void Close(Action? after)
    {
        if (!IsOpen || _closing) return;
        _closing = true;
        _afterClose = after;
        _commands?.CancelIcons();
        Animate(false);
    }

    private void Animate(bool opening)
    {
        var next = _reduceMotion ? null : LauncherButtonMotion.SheetTransition(Sheet, SheetScale, SheetMotion, opening, Scrim);
        _motion?.Stop();
        _motion = next;
        if (next is null) Finish();
        else
        {
            next.Completed += (_, _) => Finish();
            next.Begin();
        }

        void Finish()
        {
            if (_motion != next) return;
            _motion?.Stop();
            _motion = null;
            LauncherButtonMotion.SetSheetState(Sheet, SheetScale, SheetMotion, opening, Scrim);
            if (opening) return;
            Visibility = Visibility.Collapsed;
            _closing = false;
            var after = _afterClose;
            _afterClose = null;
            Servers.ItemsSource = null;
            _entries = [];
            _anchor = null;
            _commands = null;
            Dismissed?.Invoke(this, EventArgs.Empty);
            after?.Invoke();
        }
    }
}
