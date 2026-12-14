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
        private readonly StackPanel _body = new() { Spacing = 6, Margin = new Thickness(20, 0, 4, 5), Visibility = Visibility.Collapsed };
        private readonly Grid _line = new() { ColumnSpacing = 7 };
        private readonly Button _toggle;
        private readonly FontIcon _arrow;
        private readonly TextBlock _title;
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private readonly Stopwatch _step = new();
        private TextBlock? _current;
        private int _tools;
        private bool _attention;
        private bool _complete;
        private bool _trimmed;
        private string? _id;
        private readonly Brush _muted;

        internal TurnTimeline(AiChatDrawerPane pane, StackPanel stack)
        {
            _pane = pane;
            _muted = (Brush)pane.Resources["AiMutedBrush"];
            _arrow = new FontIcon { Glyph = "\uE76C", FontSize = 10, Foreground = _muted };
            _title = new TextBlock { FontSize = 12, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
            _line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _line.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(_title, 1);
            _line.Children.Add(_arrow);
            _line.Children.Add(_title);
            _toggle = new Button
            {
                Content = _line, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0), Padding = new Thickness(3, 2, 3, 2), MinHeight = 24,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(_toggle, "AiThinkingToggle");
            _toggle.Click += (_, _) => Expand(_body.Visibility == Visibility.Collapsed);
            stack.Children.Add(_toggle);
            stack.Children.Add(_body);
            stack.Visibility = Visibility.Visible;
        }

        private void Expand(bool open)
        {
            _body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _arrow.Glyph = open ? "\uE70D" : "\uE76C";
            if (open && !_pane._reduceMotion) _pane.AnimateMessageEntry(_body);
        }

        private TextBlock Detail(string value)
        {
            var detail = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = _muted, IsTextSelectionEnabled = true };
            _body.Children.Add(detail);
            return detail;
        }

        private void Begin(string name, string? id)
        {
            // One active indicator per turn. Return it to its permanent host on completion.
            var activity = _pane.ActivityRow;
            if (activity.Parent != _line)
            {
                if (activity.Parent is Panel previous) previous.Children.Remove(activity);
                Grid.SetColumn(activity, 1);
                _line.Children.Add(activity);
            }
            _title.Visibility = Visibility.Collapsed;
            _complete = false;
            _id = id;
            _current = Detail(name);
            _step.Restart();
            AutomationProperties.SetName(_toggle, _pane.ActivityLabel.Text);
        }

        internal void Think() => Begin(_pane.ActivityText("aiActivityWaiting").TrimEnd('…', '.'), null);

        internal void Trimmed()
        {
            if (_trimmed) return;
            _trimmed = true;
            Detail(_pane.T("aiTurnTrim", "已精简上下文"));
            if (_complete) UpdateTitle();
        }

        internal void Tool(AiToolExecutionUpdate update)
        {
            if (!update.IsCompleted || _id != update.CallId)
            {
                EndStep();
                _tools++;
                string label = _pane.T("aiTool_" + update.ToolName, update.ToolName);
                Begin(label == update.ToolName ? label : $"{label}  ·  {update.ToolName}", update.CallId);
            }
            if (!update.IsCompleted) return;
            string result = update.Status switch
            {
                "ready" when update.Count is int count && update.MatchingCount is int matches =>
                    string.Format(_pane.T("aiTurnCatalog", "共 {0} 个仓库，{1} 个符合品牌筛选"), count, matches),
                "empty" => _pane.T("aiTurnEmpty", "暂无可下载版本"),
                "offline" or "stale" => _pane.T("aiTurnOffline", "仅有离线数据"),
                "partial" => _pane.T("aiTurnPartial", "部分数据不可用"),
                "awaiting_user_confirmation" => _pane.T("aiTurnAction", "等待确认"),
                "requested" or "page_requested" or "download_requested" => _pane.T("aiTurnSent", "已发送请求"),
                _ when !update.Ok => _pane.T("aiTranscriptToolFailed", "未完成"),
                _ => _pane.T("aiTranscriptToolDone", "已完成")
            };
            EndStep(result);
            if (!update.Ok || update.Status is "unavailable" or "partial" or "stale" or "offline" or "failed" or "awaiting_user_confirmation")
            {
                _attention = true;
                if (!update.Ok && !string.IsNullOrWhiteSpace(update.Summary))
                    Detail(AiErrorContextFormatter.SanitizeText(LauncherDiagnostics.SanitizeText(update.Summary), 360));
                Expand(true);
            }
        }

        private void EndStep(string? result = null)
        {
            if (_current is null) return;
            _step.Stop();
            _current.Text += $"  ·  {_step.Elapsed.TotalSeconds:0.0} s" + (result is null ? "" : "\n" + result);
            _current = null;
            _id = null;
        }

        private void UpdateTitle()
        {
            string text = string.Format(_pane.T("aiTurnTime", "已思考 {0} 秒"), _elapsed.Elapsed.TotalSeconds.ToString("0.#"));
            if (_tools > 0) text += " · " + string.Format(_pane.T("aiTurnTools", "调用工具 {0} 次"), _tools);
            if (_trimmed) text += " · " + _pane.T("aiTurnTrim", "已精简上下文");
            if (_attention) text += " · " + _pane.T("aiTurnCheck", "有步骤需要查看");
            _title.Text = text;
            AutomationProperties.SetName(_toggle, text);
        }

        internal void Finish(string label)
        {
            if (_complete) return;
            _complete = true;
            _elapsed.Stop();
            EndStep();
            if (_line.Children.Contains(_pane.ActivityRow))
            {
                _line.Children.Remove(_pane.ActivityRow);
                Grid.SetColumn(_pane.ActivityRow, 0);
                _pane.ActivityHost.Children.Add(_pane.ActivityRow);
            }
            _title.Visibility = Visibility.Visible;
            if (label == _pane.ActivityText("aiActivityError") || label == _pane.ActivityText("aiActivityStopped"))
            {
                _title.Text = label;
                AutomationProperties.SetName(_toggle, label);
            }
            else UpdateTitle();
            if (!_pane._reduceMotion) _pane.AnimateMessageEntry(_title);
        }
    }
}
