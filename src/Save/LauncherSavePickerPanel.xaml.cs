using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class LauncherSavePickerPanel : UserControl
{
    internal sealed record Entry(string Id, int SlotNumber, string Number, string Title, double? Percent, string Time, string? SelectedStatus, Action Choose)
    {
        internal bool IsAuto => SlotNumber == Engine.LauncherSaves.ManualSlotCount;
        internal string Heading => IsAuto || Title.Length == 0 ? Number : Title;
        internal string Subtitle => IsAuto || Title.Length == 0 ? Title : Number;
        internal string ProgressLabel => Percent is double value ? $"{value:0.##}%" : "";
        internal string Label => string.Join(" · ", new[] { Heading, Subtitle, ProgressLabel, Time }.Where(s => s.Length > 0));
    }

    private Microsoft.UI.Xaml.Media.Brush? _accent, _soft, _muted;
    internal bool IsOpen => Visibility == Visibility.Visible;
    internal event EventHandler? Dismissed;
    internal event EventHandler<string>? SoundRequested;
    internal event Action? ManageRequested;
    internal event Action? CloudRequested;

    internal void SetCloud(bool enabled, bool reduceMotion, string label, string hint, bool available = true)
    {
        CloudCommand.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(Manage, available ? 1 : 0);
        Grid.SetColumnSpan(Manage, available ? 1 : 2);
        if (!available)
        {
            SetCloudFeedback("");
            return;
        }
        CloudIndicator.SetState(enabled, reduceMotion, _accent ?? Foreground, _muted ?? Foreground);
        AutomationProperties.SetName(CloudCommand, label);
        AutomationProperties.SetItemStatus(CloudCommand, enabled ? "ON" : "OFF");
        AutomationProperties.SetHelpText(CloudCommand, hint);
        ToolTipService.SetToolTip(CloudCommand, hint);
    }

    internal void SetCloudFeedback(string message)
    {
        CloudFeedback.Text = message;
        CloudFeedback.Foreground = Foreground;
        CloudFeedback.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Cloud_Click(object sender, RoutedEventArgs args)
    {
        if (IsOpen && !_closing && CloudCommand.Visibility == Visibility.Visible) CloudRequested?.Invoke();
    }

    private Storyboard? _motion;
    private bool _reduceMotion, _closing;
    private Action? _afterClose;
    private LauncherPickerDock _dock;

    public LauncherSavePickerPanel()
    {
        InitializeComponent();
        SizeChanged += (_, _) => FitSheet();
    }

    internal void ShareAppearance(LauncherRepositoryPickerPanel repository) =>
        (_accent, _soft, _muted) = repository.ShareSheetAppearance(Sheet, Scrim);

    internal void SetDockAnchor(LauncherPickerDock dock)
    {
        _dock = dock;
        if (IsOpen) FitSheet();
    }

    private void FitSheet() => _dock.Arrange(this, Sheet, 320, alignRight: true);

    internal void SetRows(IEnumerable<Entry> entries, string empty, string manage)
    {
        if (_closing) return;
        string? previous = IsOpen && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Button current
            ? AutomationProperties.GetAutomationId(current) : null;
        Slots.Children.Clear();
        ManageLabel.Text = manage;
        AutomationProperties.SetName(Manage, manage);
        Manage.Foreground = Foreground;
        Button? target = previous switch { "HomeSaveManage" => Manage, "HomeSaveCloud" => CloudCommand, _ => null };
        // 只改变显示次序，不改变首页按待选或最近写入决定的角标。
        foreach (var entry in entries.OrderByDescending(e => e.IsAuto).ThenBy(e => e.SlotNumber))
        {
            var content = new SavePickerRow { Foreground = Foreground };
            var row = new Button { Style = (Style)Resources["SaveCommand"], Content = content, Foreground = Foreground };
            content.Populate(entry, row, _accent ?? Foreground, _muted ?? Foreground);
            if (entry.SelectedStatus is not null && _soft is not null) row.Background = _soft;
            AutomationProperties.SetName(row, entry.Label);
            AutomationProperties.SetAutomationId(row, entry.Id);
            if (entry.SelectedStatus is { } status) AutomationProperties.SetItemStatus(row, status);
            row.Click += (_, _) => Close(entry.Choose);
            Slots.Children.Add(row);
            if (previous == entry.Id || (previous is null && entry.SelectedStatus is not null)) target = row;
        }
        if (Slots.Children.Count == 0)
            Slots.Children.Add(new TextBlock { Text = empty, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 7, 8, 7) });
        target ??= Slots.Children.OfType<Button>().FirstOrDefault() ?? Manage;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsOpen && !_closing && target.IsLoaded)
                (target.Visibility == Visibility.Visible ? target : Manage).Focus(FocusState.Programmatic);
        });
    }

    internal void Show(bool reduceMotion)
    {
        if (IsOpen) return;
        _reduceMotion = reduceMotion;
        ApplyState(false);
        Visibility = Visibility.Visible;
        FitSheet();
        Animate(true);
    }

    private void Manage_Click(object sender, RoutedEventArgs args) => Close(ManageRequested);

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        RequestBack();
    }

    internal void RequestBack()
    {
        if (!IsOpen || _closing) return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    internal void Dismiss()
    {
        _afterClose = null;
        Close(null);
    }

    private void Close(Action? after)
    {
        if (!IsOpen || _closing) return;
        _afterClose = after;
        _closing = true;
        Animate(false);
    }

    private void Animate(bool opening)
    {
        // 先取当前帧再停止之前的动画，快速反向时不跳回起点。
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
            ApplyState(opening);
            if (opening) return;
            Visibility = Visibility.Collapsed;
            _closing = false;
            var after = _afterClose;
            _afterClose = null;
            Slots.Children.Clear();
            Dismissed?.Invoke(this, EventArgs.Empty);
            after?.Invoke();
        }
    }

    private void ApplyState(bool open) => LauncherButtonMotion.SetSheetState(Sheet, SheetScale, SheetMotion, open, Scrim);

    private void Panel_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.KeyStatus.IsMenuKeyDown) return;
        if (_closing) { args.Handled = true; return; }
        if (args.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End
            or VirtualKey.GamepadDPadUp or VirtualKey.GamepadDPadDown or VirtualKey.GamepadLeftThumbstickUp
            or VirtualKey.GamepadLeftThumbstickDown)) return;
        var rows = Slots.Children.OfType<Button>().Append(CloudCommand).Append(Manage)
            .Where(button => button.Visibility == Visibility.Visible).ToList();
        int index = FocusManager.GetFocusedElement(XamlRoot) is Button button ? rows.IndexOf(button) : -1;
        int next = args.Key switch
        {
            VirtualKey.Home => 0,
            VirtualKey.End => rows.Count - 1,
            VirtualKey.Up or VirtualKey.GamepadDPadUp or VirtualKey.GamepadLeftThumbstickUp => index - 1,
            _ => index + 1
        };
        args.Handled = true;
        var target = rows[Math.Clamp(next, 0, rows.Count - 1)];
        if (target.Focus(FocusState.Keyboard)) target.StartBringIntoView();
    }
}
