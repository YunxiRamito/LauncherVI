using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    // The pane survives navigation. Keep the transfer lifetime independent of filtered/recreated rows.
    private readonly List<Transfer> _transfers = [];
    private WorkshopTransferCard? _transferCard;
    internal event Action<Transfer?>? TransferChanged;
    internal Func<bool>? CanShowSummary { get; set; }

    private string? _pendingTransferResult;
    internal event Action<string>? TransferResult;

    private bool PresentTransferResult(string result)
    {
        if (_lifetime.IsCancellationRequested) return false;
        bool visible = CanShowSummary?.Invoke() == true;
        _pendingTransferResult = visible ? null : result;
        StatusText.Text = result;
        if (visible) TransferResult?.Invoke(result);
        return visible;
    }

    internal Transfer StartTransfer()
    {
        _pendingTransferResult = null;
        var transfer = new Transfer(this, CancellationTokenSource.CreateLinkedTokenSource(_lifetime));
        _transfers.Add(transfer);
        return transfer;
    }

    private void PublishTransfer()
    {
        if (_lifetime.IsCancellationRequested) return;
        if (_transferCard == null)
        {
            _transferCard = new WorkshopTransferCard("Workshop", _cardBrush, _lineBrush, _textBrush, _accentBrush);
            TransferHost.Child = _transferCard.Card;
            _transferCard.Card.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
                (_, _) => TransferHost.Visibility = _transferCard.Card.Visibility);
        }
        var current = _transfers.LastOrDefault();
        _transferCard.Show(current, _animateDetails, _rounded);
        TransferChanged?.Invoke(current);
    }

    internal sealed class Transfer(WorkshopPane owner, CancellationTokenSource action) : IDisposable
    {
        private int _generation;
        private bool _ended;
        internal CancellationToken Token => action.Token;
        internal string Caption { get; private set; } = "";
        internal string CancelLabel => action.IsCancellationRequested
            ? owner.T("savesFolderCanceling", "正在取消…") : owner.T("cancel", "取消");
        internal double Ratio { get; private set; }
        internal WorkshopModUpdate? ActiveUpdate { get; set; }
        internal int Index { get; private set; } = 1;
        internal int Count { get; private set; } = 1;

        internal void Stage(string title, int index = 0, int count = 0)
        {
            if (_ended) return;
            _generation++;
            if (index > 0) Index = index;
            if (count > 0) Count = count;
            Caption = $"{owner.T("settingsWorkshop", "创意工坊")} · " +
                (Count > 1 ? $"{Index}/{Count} · " : "") + title;
            Update(0);
        }

        internal void Update(double ratio)
        {
            if (_ended || action.IsCancellationRequested) return;
            Ratio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) : 0;
            if (ActiveUpdate is { } update)
                owner.ReportUpdate(update, ModUpdatePhase.Active, Ratio);
            if (owner._transfers.LastOrDefault() == this) owner.PublishTransfer();
        }

        internal IProgress<double> StartStep(string label, int index, int count)
        {
            Stage(label, index, count);
            var generation = _generation;
            var queue = owner.DispatcherQueue;
            long last = 0;
            return new InlineProgress<double>(value =>
            {
                long now = Environment.TickCount64;
                if (value < 1 && now - Interlocked.Read(ref last) < ProgressUpdateIntervalMs) return;
                Interlocked.Exchange(ref last, now);
                queue.TryEnqueue(() => { if (generation == _generation) Update(value); });
            });
        }

        internal void Cancel()
        {
            if (_ended || action.IsCancellationRequested) return;
            action.Cancel();
            owner.PublishTransfer();
        }

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            owner._transfers.Remove(this);
            action.Dispose();
            owner.PublishTransfer();
        }
    }
}

internal sealed class WorkshopTransferCard
{
    private readonly TextBlock _title = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap,
        MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _percent = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, MinHeight = 4 };
    private readonly Button _cancel = new() { MinHeight = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
    private WorkshopPane.Transfer? _current;
    private Storyboard? _fade;
    internal Border Card { get; } = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(10, 6, 10, 8),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };

    internal WorkshopTransferCard(string prefix, Brush background, Brush line, Brush text, Brush accent)
    {
        Card.Background = background;
        Card.BorderBrush = line;
        _title.Foreground = text;
        _percent.Foreground = _bar.Foreground = accent;
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_percent, 1);
        Grid.SetColumn(_cancel, 2);
        header.Children.Add(_title);
        header.Children.Add(_percent);
        header.Children.Add(_cancel);
        Card.Child = new StackPanel { Spacing = 4, Children = { header, _bar } };
        AutomationProperties.SetAutomationId(Card, prefix + "TransferCard");
        AutomationProperties.SetAutomationId(_bar, prefix + "TransferProgress");
        AutomationProperties.SetAutomationId(_cancel, prefix + "TransferCancel");
        _cancel.Click += (_, _) => _current?.Cancel();
    }

    internal void Show(WorkshopPane.Transfer? transfer, bool animate, bool rounded)
    {
        bool changed = !ReferenceEquals(_current, transfer);
        _current = transfer;
        if (transfer == null)
        {
            _bar.IsIndeterminate = false;
            _bar.Value = 0;
            Card.IsHitTestVisible = false;
            _cancel.IsEnabled = false;
            if (changed && animate) Fade(false);
            else { _fade?.Stop(); Card.Visibility = Visibility.Collapsed; }
            return;
        }
        Card.Visibility = Visibility.Visible;
        Card.IsHitTestVisible = true;
        if (changed)
        {
            LauncherCornerStyle.Sweep(Card, rounded);
            if (animate) Fade(true);
            else { _fade?.Stop(); Card.Opacity = 1; }
        }
        if (_title.Text != transfer.Caption)
        {
            _title.Text = transfer.Caption;
            AutomationProperties.SetName(_bar, transfer.Caption);
            ToolTipService.SetToolTip(_title, transfer.Caption);
        }
        _cancel.Content = transfer.CancelLabel;
        _cancel.IsEnabled = !transfer.Token.IsCancellationRequested;
        _bar.IsIndeterminate = transfer.Ratio <= 0;
        _bar.Value = transfer.Ratio * 100;
        _percent.Text = _bar.IsIndeterminate ? "" : $"{transfer.Ratio:P0}";
    }

    private void Fade(bool show)
    {
        _fade?.Stop();
        var fade = new DoubleAnimation { From = show ? 0 : 1, To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 180 : 120), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(fade, Card);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var board = new Storyboard { Children = { fade } };
        _fade = board;
        board.Completed += (_, _) =>
        {
            if (_fade != board) return;
            if (!show) Card.Visibility = Visibility.Collapsed;
            _fade = null;
        };
        board.Begin();
    }
}
