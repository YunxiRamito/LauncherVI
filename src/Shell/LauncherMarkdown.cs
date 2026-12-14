using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// 极简 Markdown 渲染：把更新日志塞进只读 RichEditBox，支持标题、列表、粗体、行内代码与代码块。
/// 只做排版，不做 HTML / 链接跳转——弹窗里的日志只需要能读、能滚动。
/// </summary>
internal static class LauncherMarkdown
{
    /// <summary>建一个只读、可滚动的日志框（弹窗正文用）。</summary>
    internal static RichEditBox CreateBox(LauncherDialogTheme theme, double maxHeight = 320) => new()
    {
        IsReadOnly = true,
        IsSpellCheckEnabled = false,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 180,
        MaxHeight = maxHeight,
        Background = new SolidColorBrush(theme.Surface),
        Foreground = new SolidColorBrush(theme.Text),
        BorderBrush = new SolidColorBrush(theme.Line),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(theme.Rounded ? 6 : 0),
        Padding = new Thickness(10, 8, 10, 8),
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        FontSize = 13,
    };

    /// <summary>把 markdown 渲染进控件；返回渲染后的纯文本长度，便于测试断言。</summary>
    internal static int Render(RichEditBox box, string? markdown)
    {
        string text = (markdown ?? string.Empty).Replace("\r\n", "\n").Trim();
        var plain = new StringBuilder(text.Length);
        var spans = new List<(int Start, int Length, bool Bold, bool Monospace)>();
        var headings = new List<(int Start, int Length, int Level)>();
        var monospaceLines = new List<(int Start, int Length)>();

        bool inCodeBlock = false;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCodeBlock = !inCodeBlock;
                continue;
            }

            int lineStart = plain.Length;
            string rendered;
            if (inCodeBlock)
            {
                rendered = line;
                monospaceLines.Add((lineStart, rendered.Length));
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                rendered = line[4..];
                headings.Add((lineStart, rendered.Length, 3));
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                rendered = line[3..];
                headings.Add((lineStart, rendered.Length, 2));
            }
            else if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                rendered = line[2..];
                headings.Add((lineStart, rendered.Length, 1));
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                rendered = "• " + line[2..];
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                rendered = "｜" + line[2..];
            }
            else
            {
                rendered = line;
            }

            if (!inCodeBlock)
                SplitInline(rendered, lineStart, spans);

            plain.Append(rendered).Append('\n');
        }

        box.Document.SetText(TextSetOptions.None, plain.ToString().TrimEnd('\n'));

        var document = box.Document;
        foreach (var (start, length, bold, monospace) in spans)
        {
            if (length <= 0)
                continue;
            var range = document.GetRange(start, start + length);
            range.CharacterFormat.Bold = bold ? FormatEffect.On : FormatEffect.Off;
            if (monospace)
            {
                range.CharacterFormat.Name = "Consolas";
                range.CharacterFormat.Size = 12f;
            }
        }

        foreach (var (start, length, level) in headings)
        {
            if (length <= 0)
                continue;
            var range = document.GetRange(start, start + length);
            range.CharacterFormat.Bold = FormatEffect.On;
            range.CharacterFormat.Size = level switch { 1 => 17f, 2 => 15f, _ => 14f };
        }

        foreach (var (start, length) in monospaceLines)
        {
            if (length <= 0)
                continue;
            var range = document.GetRange(start, start + length);
            range.CharacterFormat.Name = "Consolas";
            range.CharacterFormat.Size = 12f;
        }

        return plain.Length;
    }

    /// <summary>拆出 **粗体** 与 `代码` 片段（位置相对整段纯文本）。</summary>
    internal static void SplitInline(string line, int lineStart,
        List<(int Start, int Length, bool Bold, bool Monospace)> spans)
    {
        int index = 0;
        while (index < line.Length)
        {
            int boldOpen = line.IndexOf("**", index, StringComparison.Ordinal);
            int codeOpen = line.IndexOf('`', index);

            if (boldOpen >= 0 && (codeOpen < 0 || boldOpen < codeOpen))
            {
                int boldClose = line.IndexOf("**", boldOpen + 2, StringComparison.Ordinal);
                if (boldClose < 0)
                    break;
                int contentStart = boldOpen + 2;
                int length = boldClose - contentStart;
                if (length > 0)
                    spans.Add((lineStart + contentStart - 2, length + 4, true, false));
                index = boldClose + 2;
                continue;
            }

            if (codeOpen >= 0)
            {
                int codeClose = line.IndexOf('`', codeOpen + 1);
                if (codeClose < 0)
                    break;
                int length = codeClose - codeOpen - 1;
                if (length > 0)
                    spans.Add((lineStart + codeOpen, length + 2, false, true));
                index = codeClose + 1;
                continue;
            }

            break;
        }
    }
    /// <summary>把 markdown 清成可读纯文本（列表前缀、粗体标记、代码围栏都去掉）。</summary>
    internal static string ToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;
        var builder = new System.Text.StringBuilder(markdown.Length);
        bool inCode = false;
        foreach (string raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (!inCode)
            {
                if (line.StartsWith("### ", StringComparison.Ordinal)) line = line[4..];
                else if (line.StartsWith("## ", StringComparison.Ordinal)) line = line[3..];
                else if (line.StartsWith("# ", StringComparison.Ordinal)) line = line[2..];
                else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) line = "• " + line[2..];
                else if (line.StartsWith("> ", StringComparison.Ordinal)) line = "｜" + line[2..];
                line = line.Replace("**", string.Empty).Replace("`", string.Empty);
            }
            builder.Append(line).Append('\n');
        }
        return builder.ToString().TrimEnd('\n');
    }
}

