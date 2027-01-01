using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record HistoryRow(HitBox Box, string Like, bool Likeable, string Quote, bool Quotable, string? Moderate);

    private sealed partial class NativeViews
    {
        private HistoryRow[] _rows = [];
        private FrameworkElement[] _rowTargets = [];
        private long _listVersion;
        private Button? _clear;

        private HitBox? ClearBounds(Func<FrameworkElement?, HitBox?> bounds, FrameworkElement root)
        {
            _clear ??= FindPart(root, "DanmakuClearQuoteButton") as Button;
            return _clear is { ActualWidth: > 0 } &&
                _clear.Parent is Grid { Parent: Border { Visibility: Visibility.Visible } } ? bounds(_clear) : null;
        }

        private void ReadHistory(Func<FrameworkElement?, HitBox?> bounds, bool authorized)
        {
            if (PanelScroll is not { Content: StackPanel list } scroll || _panel?.Child is ScrollViewer ||
                bounds(scroll) is not { } clip)
            {
                if (_rows.Length != 0) { _rows = []; _rowTargets = []; _listVersion++; }
                return;
            }
            var rows = new List<HistoryRow>();
            var targets = new List<FrameworkElement>();
            foreach (var child in list.Children)
            {
                if (child is not FrameworkElement { ContextFlyout: MenuFlyout menu } row ||
                    bounds(row) is not { } hit || hit.Y + hit.H <= clip.Y || hit.Y >= clip.Y + clip.H ||
                    menu.Items.Count < 2 || menu.Items[0] is not MenuFlyoutItem like ||
                    menu.Items[1] is not MenuFlyoutItem quote) continue;
                string? moderate = authorized ? menu.Items.OfType<MenuFlyoutItem>().FirstOrDefault(item =>
                    item.IsEnabled && AutomationProperties.GetAutomationId(item) == "DanmakuHistoryItemModerate")?.Text : null;
                double top = Math.Max(hit.Y, clip.Y);
                rows.Add(new(hit with { Y = top, H = Math.Min(clip.Y + clip.H, hit.Y + hit.H) - top },
                    like.Text, like.IsEnabled, quote.Text, quote.IsEnabled, moderate));
                targets.Add(row);
            }
            if (_rows.SequenceEqual(rows) && _rowTargets.SequenceEqual(targets)) return;
            _rows = rows.ToArray();
            _rowTargets = targets.ToArray();
            _listVersion++;
        }

        private void HandleHistory(PanelAction action, PanelState state)
        {
            if (action.Kind == "clear")
            {
                if (state.Clear != null && _clear != null)
                    ((IInvokeProvider)new ButtonAutomationPeer(_clear)).Invoke();
                return;
            }
            if (action.Layout != _listVersion || (uint)action.Delta >= (uint)_rows.Length) return;
            var row = _rows[action.Delta];
            bool allowed = action.Kind switch
            {
                "quote" => row.Quotable,
                "like" => row.Likeable,
                "moderate" => row.Moderate != null,
                _ => false
            };
            if (!allowed) return;
            if (_rowTargets[action.Delta].Resources.TryGetValue("LauncherVI.Danmaku.HistoryAction", out var callback)
                && callback is Action<string> invoke) invoke(action.Kind);
        }
    }

    private sealed partial class OverlayProxy
    {
        private PanelState? _historyState;
        private void AddHistory(Grid panel, Border shield)
        {
            shield.RightTapped += (_, args) =>
            {
                if (!ReferenceEquals(_root?.Child, panel) || shield.Tag is not PanelAction current ||
                    _historyState is not { } state || current.Revision != owner._revision) return;
                Point point = args.GetPosition(panel);
                if (HistoryMenu(panel, current, state, point) is not { } menu) return;
                args.Handled = true;
                menu.ShowAt(shield, args.GetPosition(shield));
            };
            var clear = new Button { Opacity = 0, MinWidth = 0, MinHeight = 0, Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            clear.Click += (_, _) =>
            {
                if (ReferenceEquals(_root?.Child, panel) && clear.Tag is PanelAction action && action.Revision == owner._revision)
                    owner.Notify(new("danmaku.panel", Panel: action));
            };
            panel.Children.Add(clear);
        }

        private MenuFlyout? HistoryMenu(Grid panel, PanelAction current, PanelState state, Point point)
        {
            int index = Array.FindIndex(state.Rows, row =>
                new Rect(row.Box.X, row.Box.Y, row.Box.W, row.Box.H).Contains(point));
            if (index < 0) return null;
            var menu = new MenuFlyout();
            var row = state.Rows[index];
            void Add(string label, bool enabled, string kind)
            {
                var item = new MenuFlyoutItem { Text = label, IsEnabled = enabled };
                var action = current with { Kind = kind, Layout = state.ListVersion, Delta = index };
                item.Click += (_, _) =>
                {
                    if (ReferenceEquals(_root?.Child, panel) && current.Revision == owner._revision && enabled)
                        owner.Notify(new("danmaku.panel", Panel: action));
                };
                menu.Items.Add(item);
            }
            Add(row.Like, row.Likeable, "like");
            Add(row.Quote, row.Quotable, "quote");
            if (row.Moderate is { } label)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                Add(label, true, "moderate");
            }
            return menu;
        }

        private void UpdateHistory(Grid panel, PanelState? state, long revision)
        {
            _historyState = state;
            var clear = (Button)panel.Children[9];
            if (state?.Clear is not { } box)
            {
                clear.Tag = null;
                clear.Visibility = Visibility.Collapsed;
                return;
            }
            clear.Margin = new Thickness(box.X, box.Y, 0, 0);
            clear.Width = box.W;
            clear.Height = box.H;
            clear.Tag = new PanelAction(revision, state.Generation, "clear");
            AutomationProperties.SetName(clear, box.Label);
            clear.Visibility = Visibility.Visible;
        }

#if MODULE_FAULT_TESTS
        internal async Task ProbeHistoryAsync(Grid panel, string kind)
        {
            if (_historyState is not { } state || panel.Children[7] is not Border { Tag: PanelAction action } shield)
                throw new InvalidOperationException("History inactive");
            var box = state.Rows.First(row => row.Box.H > 10 && (kind switch
            {
                "moderate" => row.Moderate != null,
                "quote" => row.Quotable,
                _ => row.Likeable
            })).Box;
            var point = new Point(box.X + box.W / 2, box.Y + box.H / 2);
            var menu = HistoryMenu(panel, action, state, point) ?? throw new InvalidOperationException("History miss");
            if (!ProbeAdmin && menu.Items.Count != 2) throw new InvalidOperationException("Unexpected history action");
            var item = (MenuFlyoutItem)menu.Items[kind switch { "moderate" => 3, "quote" => 1, _ => 0 }];
            try
            {
                menu.ShowAt(shield, panel.TransformToVisual(shield).TransformPoint(point));
                for (int i = 0; i < 20 && !item.IsLoaded; i++) await Task.Delay(50, owner.Lifetime);
                if (!item.IsLoaded || !item.IsEnabled) throw new InvalidOperationException("Menu not active");
                ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item)).Invoke();
            }
            finally { menu.Hide(); }
        }

        internal object? QuoteAction(Grid panel)
        {
            if (_historyState is not { } state || panel.Children[7] is not Border { Tag: PanelAction action }) return null;
            int i = Array.FindIndex(state.Rows, row => row.Quotable);
            return i < 0 ? null : action with { Kind = "quote", Layout = state.ListVersion, Delta = i };
        }
#endif
    }
#if MODULE_FAULT_TESTS
    internal Task ProbeHistoryAsync(Grid panel, string kind) => _overlay!.ProbeHistoryAsync(panel, kind);
    internal object? ProbeQuote(Grid panel) => _overlay?.QuoteAction(panel);
#endif
}
