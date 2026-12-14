using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    // Keep streaming deltas cheap. Format the final reply and restored history identically.
    // Only native text runs are accepted. A model reply cannot introduce executable markup.
    private static void RenderAnswer(TextBlock target, string text)
    {
        target.Text = text;
        if (text.Length > 64 * 1024 || !text.AsSpan().ContainsAny('*', '`', '#') && !text.Contains("- ")) return;
        var spans = new List<(int Start, int Length, bool Bold, bool Monospace)>();
        var runs = new List<(string Text, bool Bold, bool Code)>();
        bool code = false;
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                code = !code;
                continue;
            }
            if (runs.Count > 0) runs.Add(("\n", false, false));
            if (code) { runs.Add((raw, false, true)); continue; }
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
        if (runs.Count is 0 or > 512 || code) return;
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
