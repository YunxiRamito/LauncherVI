using Microsoft.UI.Text;
using LauncherVI.Ai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    // Keep streaming deltas cheap. Format the final reply and restored history identically.
    // Only native text runs are accepted. A model reply cannot introduce executable markup.
    private void RenderAnswer(TextBlock target, string text)
    {
        if (text.Length > 64 * 1024) { target.Text = text; return; }
        var parts = AiReplyPresentation.Parts(text);
        if (parts.Count <= 1 && parts.FirstOrDefault()?.Language is null)
        {
            RenderProse(target, parts.FirstOrDefault()?.Text ?? "");
            return;
        }
        if (parts.Count > 48 || target.Parent is not StackPanel bubble) { target.Text = text; return; }
        var body = new StackPanel { Spacing = 7 };
        foreach (var part in parts)
        {
            if (part.Language is not null)
                body.Children.Add(CodeCard(part.Language, part.Text));
            else
            {
                var prose = new TextBlock
                {
                    FontSize = target.FontSize, LineHeight = target.LineHeight, Foreground = target.Foreground,
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                };
                RenderProse(prose, part.Text);
                body.Children.Add(prose);
            }
        }
        target.Visibility = Visibility.Collapsed;
        target.Text = text;
        bubble.Children.Insert(1, body);
        bubble.Visibility = Visibility.Visible;
    }

    private FrameworkElement CodeCard(string language, string text)
    {
        var card = new StackPanel
        {
            Background = (Brush)Resources["AiSurfaceBrush"], BorderBrush = (Brush)Resources["AiLineBrush"],
            BorderThickness = new Thickness(1), CornerRadius = ComposerBar.CornerRadius
        };
        var header = new Grid { Padding = new Thickness(9, 3, 4, 3), Background = (Brush)Resources["AiCardBrush"] };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string label = language switch
        {
            "path" or "paths" => T("aiPaths", "路径"),
            "" or "text" or "plaintext" => T("aiCodeBlock", "代码块"),
            _ => language
        };
        header.Children.Add(new TextBlock
        {
            Text = label, Foreground = (Brush)Resources["AiMutedBrush"], FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        });
        var icon = new FontIcon { Glyph = "\uE8C8", FontSize = 13 };
        var copy = new Button { Content = icon, Padding = new Thickness(6), MinWidth = 30, MinHeight = 28 };
        string copyLabel = T("aiCopyUrl", "复制");
        ToolTipService.SetToolTip(copy, copyLabel);
        AutomationProperties.SetName(copy, copyLabel + " " + label);
        copy.Click += async (_, _) =>
        {
            if (!copy.IsEnabled) return;
            copy.IsEnabled = false;
            try
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                icon.Glyph = "\uE73E";
                LiveAnnouncementText.Text = string.Format(T("aiCopied", "已复制 {0}"), label);
            }
            catch (Exception)
            {
                icon.Glyph = "\uE711";
                LiveAnnouncementText.Text = T("aiClipboardBusy", "复制失败，请重试");
            }
            await Task.Delay(1200);
            icon.Glyph = "\uE8C8";
            copy.IsEnabled = true;
        };
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);
        card.Children.Add(header);
        card.Children.Add(new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, LineHeight = 19,
                IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap, Foreground = (Brush)Resources["AiTextBrush"],
                Margin = new Thickness(9, 6, 9, 10)
            }
        });
        card.Loaded += (_, _) => AnimateMessageEntry(card);
        return card;
    }

    private static void RenderProse(TextBlock target, string text)
    {
        target.Text = text;
        if (text.Length > 64 * 1024 || !text.AsSpan().ContainsAny('*', '`', '#') && !text.Contains("- ")) return;
        var spans = new List<(int Start, int Length, bool Bold, bool Monospace)>();
        var runs = new List<(string Text, bool Bold, bool Code)>();
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (runs.Count > 0) runs.Add(("\n", false, false));
            string line = raw;
            bool heading = line.StartsWith("# ") || line.StartsWith("## ") || line.StartsWith("### ");
            if (heading) line = line[(line.IndexOf(' ') + 1)..];
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..];
            spans.Clear();
            LauncherMarkdown.SplitInline(line, 0, spans);
            int cursor = 0;
            foreach (var span in spans)
            {
                if (span.Start > cursor) runs.Add((line[cursor..span.Start], heading, false));
                int trim = span.Bold ? 2 : 1;
                runs.Add((line.Substring(span.Start + trim, span.Length - 2 * trim), heading || span.Bold, span.Monospace));
                cursor = span.Start + span.Length;
            }
            if (cursor < line.Length) runs.Add((line[cursor..], heading, false));
            if (runs.Count > 512) return;
        }
        if (runs.Count is 0 or > 512) return;
        target.Inlines.Clear();
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var part in runs)
        {
            var run = new Run { Text = part.Text };
            if (part.Bold) run.FontWeight = FontWeights.Bold;
            if (part.Code) run.FontFamily = mono;
            target.Inlines.Add(run);
        }
    }
}
