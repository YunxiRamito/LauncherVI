using System.Diagnostics;
using LauncherVI.Ai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    // Only show observed calls and context trimming. Do not retain arguments, raw results or reasoning.
    private sealed class TurnTimeline
    {
        private readonly AiChatDrawerPane _pane;
        private readonly StackPanel _body = new() { Spacing = 1, Margin = new Thickness(22, 0, 0, 4), Visibility = Visibility.Collapsed };
        private readonly Grid _line = new() { ColumnSpacing = 6 };
        private readonly Grid _summary = new() { ColumnSpacing = 6, Visibility = Visibility.Collapsed };
        private readonly Button _toggle;
        private readonly FontIcon _arrow;
        private readonly TextBlock _title;
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private readonly Brush _muted, _attentionBrush;
        private string? _pendingTool;
        private int _tools;
        private bool _attention;
        private bool _complete;
        private bool _trimmed;

        private readonly string _topic;

        internal TurnTimeline(AiChatDrawerPane pane, StackPanel stack, string prompt = "")
        {
            _pane = pane;
            _topic = pane.T(AiActivityTopic.ForPrompt(prompt, pane._orchestrator.History), pane.ActivityText("aiActivityThinking"));
            _muted = (Brush)pane.Resources["AiMutedBrush"];
            _attentionBrush = (Brush)pane.Resources["AiAccentStrongBrush"];
            _arrow = new FontIcon { Glyph = "\uE76C", FontSize = 10, Foreground = _muted, Visibility = Visibility.Collapsed };
            _title = new TextBlock { HorizontalAlignment = HorizontalAlignment.Left, FontSize = 12, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
            _summary.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _summary.ColumnDefinitions.Add(new ColumnDefinition());
            // The live sprite is shared by all turns. Keep only its first frame beside past summaries.
            var viewport = pane.TailViewport;
            if (viewport.Children[0] is BitmapIcon sprite)
            {
                var still = new Canvas
                {
                    Width = viewport.Width, Height = viewport.Height,
                    Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, viewport.Width, viewport.Height) }
                };
                still.Children.Add(new BitmapIcon { Width = sprite.Width, Height = sprite.Height,
                    UriSource = sprite.UriSource, ShowAsMonochrome = true, Foreground = sprite.Foreground });
                _summary.Children.Add(still);
            }
            Grid.SetColumn(_title, 1);
            _summary.Children.Add(_title);
            _line.ColumnDefinitions.Add(new ColumnDefinition());
            _line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_arrow, 1);
            _line.Children.Add(_summary);
            _line.Children.Add(_arrow);
            _toggle = RowButton(_line);
            _toggle.IsHitTestVisible = _toggle.IsTabStop = false;
            AutomationProperties.SetAutomationId(_toggle, "AiThinkingToggle");
            _toggle.Click += (_, _) => Expand(_body.Visibility == Visibility.Collapsed);
            stack.Children.Add(_toggle);
            stack.Children.Add(_body);
            stack.Visibility = Visibility.Visible;
        }

        internal bool HasSteps => _body.Children.Count != 0;

        internal void InsertNote(StackPanel stack, string text)
        {
            // Keep public speech visible, outside the collapsible technical steps.
            var note = new TextBlock
            {
                FontSize = 13.5, LineHeight = 21, Foreground = (Brush)_pane.Resources["AiTextBrush"],
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Margin = new Thickness(3, 5, 16, 4)
            };
            RenderProse(note, text);
            AutomationProperties.SetName(note, text);
            stack.Children.Insert(stack.Children.IndexOf(_toggle), note);
            if (!_pane._reduceMotion) _pane.AnimateMessageEntry(note);
        }

        private static Button RowButton(Grid line) => new()
        {
            Content = line, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Padding = new Thickness(3, 2, 3, 2), MinHeight = 24,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        private void Expand(bool open)
        {
            if (_body.Children.Count == 0) return;
            _body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _arrow.Glyph = open ? "\uE70D" : "\uE76C";
            if (open && !_pane._reduceMotion) _pane.AnimateMessageEntry(_body);
        }

        internal void Think()
        {
            // A streamed preamble can finish the visible phase before a tool starts.
            // Resume the accumulated thinking time, excluding the interval spent writing.
            _elapsed.Start();
            _complete = false;
            _summary.Visibility = Visibility.Collapsed;
            var activity = _pane.ActivityRow;
            if (!_line.Children.Contains(activity))
            {
                // WinUI may still report a null Parent while the initially collapsed
                // row is already in ActivityHost.Children. Remove from its actual owner.
                if (_pane.ActivityHost.Children.Contains(activity)) _pane.ActivityHost.Children.Remove(activity);
                else if (activity.Parent is Panel previous) previous.Children.Remove(activity);
                Grid.SetColumn(activity, 0);
                _line.Children.Add(activity);
            }
            string summary = _pendingTool is not null ? ToolLabel(_pendingTool)
                : _tools > 0 ? _pane.T("aiSummarizeResult", "整理查询结果…") : _topic;
            _pane.StartActivity(summary);
            AutomationProperties.SetName(_toggle, summary);
        }

        internal void Trimmed()
        {
            if (_trimmed) return;
            _trimmed = true;
            string label = _pane.T("aiTurnTrim", "已精简上下文");
            AddStep(label, _pane.T("aiTranscriptToolDone", "已完成"), null);
            if (_complete) UpdateTitle();
        }

        internal void Tool(AiToolExecutionUpdate update)
        {
            if (!update.IsCompleted)
            {
                _pendingTool = update.ToolName;
                Think();
                return;
            }
            _pendingTool = null;
            string result = update.Status switch
            {
                "awaiting_user_confirmation" => _pane.T("aiTurnAction", "等待确认"),
                "offline" or "stale" => _pane.T("aiTurnOffline", "仅有离线数据"),
                "partial" => _pane.T("aiTurnPartial", "部分数据不可用"),
                "failed" or "unavailable" => _pane.T("aiTranscriptToolFailed", "未完成"),
                _ when !update.Ok => _pane.T("aiTranscriptToolFailed", "未完成"),
                "ready" when update.Count is int count && update.MatchingCount is int matches =>
                    string.Format(_pane.T("aiTurnCatalog", "共 {0} 个仓库，{1} 个符合品牌筛选"), count, matches),
                "empty" => _pane.T("aiTurnEmpty", "暂无可下载版本"),
                "requested" or "page_requested" or "download_requested" => _pane.T("aiTurnSent", "已发送请求"),
                _ => _pane.T("aiTranscriptToolDone", "已完成")
            };
            bool attention = !update.Ok || update.Status is "unavailable" or "partial" or "stale" or "offline" or "failed" or "awaiting_user_confirmation";
            AddTool(update.ToolName, result, update.Duration, attention);
        }

        private void AddTool(string name, string result, TimeSpan? duration, bool attention)
        {
            _tools++;
            // Only a protocol identifier can appear in details. Unknown tools use a localized short label.
            bool safeName = name.Length is > 0 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
            AddStep(ToolLabel(name), result, duration, safeName ? name : null, attention);
        }

        private string ToolLabel(string name) => name switch
            {
                "list_local_skills" => _pane.ActivityText("aiListSkills"),
                "read_local_skill" => _pane.ActivityText("aiReadSkill"),
                _ when name.Length is > 0 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') =>
                    _pane.T("aiTool_" + name, _pane.ActivityText("aiOtherTool")),
                _ => _pane.ActivityText("aiOtherTool")
            };

        private void AddStep(string label, string result, TimeSpan? duration, string? toolName = null, bool attention = false)
        {
            var row = new Grid { ColumnSpacing = 7 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var brush = attention ? _attentionBrush : _muted;
            row.Children.Add(new FontIcon { Glyph = attention ? "\uE7BA" : "\uE73E", FontSize = 11, Foreground = brush });
            var caption = new TextBlock
            {
                Text = attention ? $"{label} · {result}" : label, FontSize = 12, Foreground = brush,
                TextWrapping = attention ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(caption, 1);
            row.Children.Add(caption);
            string time = duration is { TotalMilliseconds: >= 100 } elapsed ? $"{elapsed.TotalSeconds:0.0}s" : "";
            if (time.Length > 0)
            {
                var clock = new TextBlock { Text = time, FontSize = 11, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(clock, 2);
                row.Children.Add(clock);
            }
            var button = RowButton(row);
            AutomationProperties.SetAutomationId(button, $"AiThinkingStep{_body.Children.Count}");
            AutomationProperties.SetName(button, $"{label} · {result} {time}".TrimEnd());
            button.Flyout = new Flyout
            {
                Content = new TextBlock
                {
                    Text = $"{toolName ?? label}\n{result}", MaxWidth = 256, TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            };
            _body.Children.Add(button);
            _toggle.IsHitTestVisible = _toggle.IsTabStop = true;
            _arrow.Visibility = Visibility.Visible;
            if (attention)
            {
                _attention = true;
                _arrow.Foreground = _attentionBrush;
                if (_body.Visibility == Visibility.Collapsed) Expand(true);
            }
            if (_body.Visibility == Visibility.Visible && !_pane._reduceMotion) _pane.AnimateMessageEntry(button);
        }

        private string SummaryText()
        {
            string text = _elapsed.Elapsed.TotalMilliseconds < 100 ? _pane.ActivityText("aiActivityDone")
                : string.Format(_pane.T("aiTurnTime", "已思考 {0} 秒"), _elapsed.Elapsed.TotalSeconds.ToString("0.#"));
            if (_tools > 0) text += " · " + string.Format(_pane.T("aiTurnTools", "调用工具 {0} 次"), _tools);
            if (_attention) text += " · " + _pane.T("aiTurnCheck", "有步骤需要查看");
            else if (_trimmed) text += " · " + _pane.T("aiTurnTrim", "已精简上下文");
            return text;
        }

        private void UpdateTitle(string? terminal = null)
        {
            string text = terminal ?? SummaryText();
            AutomationProperties.SetName(_toggle, text);
            _pane.TransitionStatus(_title, text, _summary.Visibility == Visibility.Visible ? null : _pane.ActivityDetail);
            _summary.Visibility = Visibility.Visible;
        }

        internal void Finish(string label)
        {
            if (_complete) return;
            _complete = true;
            _elapsed.Stop();
            if (_pendingTool is { } tool)
            {
                _pendingTool = null;
                AddTool(tool, _pane.T("aiTranscriptToolFailed", "未完成"), null, true);
            }
            if (_line.Children.Contains(_pane.ActivityRow))
            {
                _line.Children.Remove(_pane.ActivityRow);
                _pane.ActivityHost.Children.Add(_pane.ActivityRow);
            }
            bool interrupted = label == _pane.ActivityText("aiActivityError") || label == _pane.ActivityText("aiActivityStopped");
            UpdateTitle(interrupted ? label : null);
        }
    }
}
