using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    private sealed record Suggestions(int Generation, int Selected, string[] Names, bool[] Enabled);
    private sealed record MentionPick(long Revision, long Edit, int Generation, int Index, string Text, int Caret);

    private sealed partial class NativeViews
    {
        private Suggestions? _suggestions;
        private Suggestions? ReadMentions(TextBox editor)
        {
            if (!editor.Resources.TryGetValue("LauncherVI.Mention.Read", out var value) ||
                value is not Func<(int, int, string[], bool[])> read) return null;
            var (generation, selected, names, enabled) = read();
            if (names.Length == 0 || names.Length != enabled.Length) return _suggestions = null;
            if (_suggestions?.Generation != generation)
                _suggestions = new(generation, selected, names, enabled);
            return _suggestions;
        }

        internal void PickMention(MentionPick pick)
        {
            if (!_visible || _captureArea?.Revision != pick.Revision || pick.Edit != _applied ||
                _dock?.Visibility != Visibility.Visible || _editor is not { IsEnabled: true, IsReadOnly: false } editor ||
                editor.Text != pick.Text || editor.SelectionStart != pick.Caret ||
                ReadMentions(editor)?.Generation != pick.Generation) return;
            if (editor.Resources.TryGetValue("LauncherVI.Mention.Select", out var value) && value is Action<int, int> select)
                select(pick.Generation, pick.Index);
        }
    }

    private sealed partial class OverlayProxy
    {
        private bool _syncingEditor;
        private ListBox? _choices;
        private void AddSuggestions(Grid panel, TextBox editor)
        {
            var choices = _choices = new ListBox
            {
                Visibility = Visibility.Collapsed, Width = 230, MaxHeight = 200,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            };
            Canvas.SetZIndex(choices, 1);
            choices.Tapped += (_, args) =>
            {
                if (!ReferenceEquals(_root?.Child, panel) || !ReferenceEquals(choices, _choices)) return;
                var source = args.OriginalSource as DependencyObject;
                while (source != null && source != choices && source is not ListBoxItem)
                    source = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(source);
                if (source is not ListBoxItem { IsEnabled: true } item) return;
                int index = choices.Items.IndexOf(item);
                if (index < 0 || !Pick(editor, index)) return;
                args.Handled = true;
                editor.Focus(FocusState.Programmatic);
            };
            panel.Children.Add(choices);
        }

        private bool Pick(TextBox editor, int index)
        {
            if (_choices is not { Visibility: Visibility.Visible, Tag: MentionPick pick } list ||
                editor.IsReadOnly || !editor.IsEnabled || editor.Visibility != Visibility.Visible ||
                editor.Tag is not Draft { Mentions: { } choices } || pick.Edit != _editSequence ||
                editor.Text != pick.Text || editor.SelectionStart != pick.Caret || pick.Revision != owner._revision ||
                _composing || owner.Lifetime.IsCancellationRequested ||
                (index != -1 && ((uint)index >= (uint)choices.Enabled.Length || !choices.Enabled[index]))) return false;
            CancelSend();
            owner.Notify(new("danmaku.mention", Pick: pick with { Index = index }));
            list.Visibility = Visibility.Collapsed;
            return true;
        }

        internal bool EditorKey(Grid panel, VirtualKey key, bool repeated)
        {
            if (_composing || owner.Lifetime.IsCancellationRequested || !ReferenceEquals(_root?.Child, panel) ||
                panel.Children[2] is not TextBox { IsEnabled: true, IsReadOnly: false, Visibility: Visibility.Visible })
                return false;
            if (key == VirtualKey.Enter && repeated) return true;
            if (MentionKey(panel, key)) return true;
            if (key != VirtualKey.Enter) return false;
            Submit(panel);
            return true;
        }

        private bool MentionKey(Grid panel, VirtualKey key)
        {
            if (_choices is not { Visibility: Visibility.Visible } list || !ReferenceEquals(_root?.Child, panel)) return false;
            var editor = (TextBox)panel.Children[2];
            if (key == VirtualKey.Escape) return Pick(editor, -1);
            if (key == VirtualKey.Enter)
            {
                if (list.SelectedIndex >= 0) Pick(editor, list.SelectedIndex);
                return true;
            }
            if (key is not (VirtualKey.Up or VirtualKey.Down)) return false;
            int step = key == VirtualKey.Up ? -1 : 1;
            for (int i = 1; i <= list.Items.Count; i++)
            {
                int index = (list.SelectedIndex + step * i + list.Items.Count * 2) % list.Items.Count;
                if (list.Items[index] is not ListBoxItem { IsEnabled: true }) continue;
                list.SelectedIndex = index;
                list.ScrollIntoView(list.Items[index]);
                break;
            }
            return true;
        }

        private void UpdateSuggestions(TextBox editor, Draft? draft)
        {
            if (_choices is not { } list) return;
            if (_composing || draft is not { Enabled: true, ReadOnly: false, W: > 0, H: > 0,
                Mentions: { Names.Length: > 0 and <= 100 } choices } ||
                choices.Enabled.Length != choices.Names.Length || draft.Applied != _editSequence ||
                editor.Text != draft.Text || editor.SelectionStart != draft.Caret)
            {
                list.Visibility = Visibility.Collapsed;
                list.Tag = null;
                return;
            }
            var pick = new MentionPick(owner._revision, draft.Applied, choices.Generation, -1, draft.Text, draft.Caret);
            if (Equals(list.Tag, pick)) return;
            CancelSend();
            list.Tag = pick;
            list.Items.Clear();
            for (int i = 0; i < choices.Names.Length; i++)
                list.Items.Add(new ListBoxItem { Content = "@" + choices.Names[i], IsEnabled = choices.Enabled[i] });
            list.SelectedIndex = choices.Selected;
            list.Margin = new Thickness(Math.Max(0, draft.X), Math.Max(0, draft.Y - 205), 0, 0);
            list.Visibility = Visibility.Visible;
        }
    }
#if MODULE_FAULT_TESTS
    internal void ProbeInvalidMention(object value)
    {
        var pick = (MentionPick)value;
        EnqueueInvalid(pick with { Index = 2 });
        EnqueueInvalid(pick with { Index = 0, Generation = pick.Generation - 1 });
        EnqueueInvalid(pick with { Index = 0, Edit = pick.Edit - 1 });
        void EnqueueInvalid(MentionPick invalid) => Notify(new("danmaku.mention", Pick: invalid));
    }
    internal bool ProbeMention(Grid panel, VirtualKey key, bool repeated = false) => _overlay!.EditorKey(panel, key, repeated);
#endif
}
