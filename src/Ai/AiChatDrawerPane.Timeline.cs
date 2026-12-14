using System.Diagnostics;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    // One expandable row per observed phase. Never store model reasoning, tool arguments or raw responses.
    private sealed class TurnTimeline
    {
        private readonly AiChatDrawerPane _pane;
        private readonly StackPanel _stack;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
        private readonly Stopwatch _elapsed = new();
        private TextBlock? _title;
        private TextBlock? _detail;
        private DateTime _started;
        private string _label = "";
        private string? _callId;

        internal TurnTimeline(AiChatDrawerPane pane, StackPanel stack)
        {
            _pane = pane;
            _stack = stack;
            _stack.Visibility = Visibility.Visible;
            _timer = pane.DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += (_, _) => Refresh();
        }

        internal void Think() => Begin(_pane.ActivityLabel.Text, _pane.ActivityText("aiActivityWaiting"), null);

        // The orchestrator executes tools sequentially and reports completion before the next call.
        internal void Tool(AiToolExecutionUpdate update)
        {
            if (!update.IsCompleted || _callId != update.CallId)
            {
                Finish(_pane.ActivityText("aiActivityDone"));
                Begin($"{_pane.ActivityLabel.Text} · {update.ToolName}", update.ToolName, update.CallId);
            }
            if (!update.IsCompleted) return;
            var status = update.Ok ? _pane.T("aiTranscriptToolDone", "已完成") : _pane.T("aiTranscriptToolFailed", "未完成");
            if (_detail != null)
                _detail.Text = string.IsNullOrWhiteSpace(update.Summary) ? status :
                    AiErrorContextFormatter.SanitizeText(LauncherDiagnostics.SanitizeText(update.Summary), 360);
            Finish($"{(update.Ok ? "✓" : "!")} {update.ToolName} · {status}");
        }

        private void Begin(string label, string detail, string? id)
        {
            _callId = id;
            _label = label;
            var muted = (Brush)_pane.Resources["AiMutedBrush"];
            var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 10, Foreground = muted };
            _title = new TextBlock { FontSize = 13, Foreground = muted, TextWrapping = TextWrapping.Wrap };
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(_title, 1);
            line.Children.Add(arrow);
            line.Children.Add(_title);
            var button = new Button
            {
                Content = line, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0), Padding = new Thickness(4, 4, 4, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(button, id == null ? "AiThinkingToggle" : "AiToolToggle");
            _detail = new TextBlock
            {
                Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true, Foreground = muted
            };
            var body = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(22, 0, 4, 6) };
            body.Children.Add(_detail);
            var activity = _pane.ActivityRow;
            if (activity.Parent is Panel previous) previous.Children.Remove(activity);
            body.Children.Add(activity);
            var pane = _pane;
            button.Click += (_, _) =>
            {
                bool open = body.Visibility == Visibility.Collapsed;
                body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                if (activity.Parent == body) pane.UpdateActivityMotion();
                arrow.Glyph = open ? "\uE70D" : "\uE76C";
            };
            _pane._activityButtons.Add(button);
            _stack.Children.Add(button);
            _stack.Children.Add(body);
            _started = DateTime.Now;
            _elapsed.Restart();
            Refresh();
            _timer.Start();
        }

        private void Refresh()
        {
            if (_title != null) _title.Text = $"{_label}  ·  {_elapsed.Elapsed.TotalSeconds:0.#} s";
        }

        internal void Finish(string label)
        {
            if (_title == null) return;
            _timer.Stop();
            _elapsed.Stop();
            _label = label;
            if (_callId == null && _detail != null)
                _detail.Text = $"{_detail.Text.TrimEnd('…', '.')}   {_started:T} – {DateTime.Now:T}";
            Refresh();
            if (_pane.ActivityRow.Parent is Panel parent) parent.Children.Remove(_pane.ActivityRow);
            _title = null;
            _detail = null;
            _callId = null;
        }
    }
}
