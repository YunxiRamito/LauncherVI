using System.Text;

namespace LauncherVI.Ai;

// Captured on the UI thread before the first await. The editor remains usable
// while the skill check runs. Removing an attachment revokes that submission.
internal sealed record AiComposerSubmission(string Draft, long Revision,
    int Conversation, int Drawer, AiComposerAttachment[] Attachments)
{
    // Drawer visibility may change while an explicitly submitted message is being prepared.
    // Its original drawer generation is still required for interactive installation consent.
    internal bool StillCurrent(int conversation, IReadOnlyList<AiComposerAttachment> selected)
    {
        if (Conversation != conversation || selected.Count != Attachments.Length) return false;
        for (int i = 0; i < selected.Count; i++)
            if (!ReferenceEquals(Attachments[i], selected[i])) return false;
        return true;
    }

    internal bool OwnsDraft(string current, long revision) => Revision == revision && current == Draft;

    internal static bool CanDiagnose(bool resume, bool busy, bool hasDraft, bool hasAttachments,
        bool hasTranscript, bool saved) =>
        !busy && !hasAttachments && (resume || !hasDraft) && (!hasTranscript || (resume && saved));
}

// One network turn can deliver many deltas per frame. Schedule only one
// preview per burst, and keep the final text available even before the UI tick.
internal sealed class AiStreamPreview
{
    private readonly StringBuilder _text = new();
    private bool _pending;

    internal bool Append(string chunk)
    {
        if (chunk.Length == 0) return false;
        lock (_text)
        {
            _text.Append(chunk);
            if (_pending) return false;
            _pending = true;
            return true;
        }
    }

    internal string Snapshot()
    {
        lock (_text)
        {
            _pending = false;
            return _text.ToString();
        }
    }
}

// Changes in content height alone must not detach a reader following a stream.
// A new conversation or an explicit send gets a fresh follow state.
internal sealed class AiTranscriptFollow
{
    private double _lastOffset;
    private const double BottomTolerance = 24;
    internal bool Following { get; private set; } = true;
    internal bool ScrollQueued { get; set; }

    internal void ViewChanged(double offset, double scrollableHeight)
    {
        if (offset < _lastOffset && scrollableHeight - offset > BottomTolerance)
            Following = false;
        else if (offset > _lastOffset && scrollableHeight - offset <= BottomTolerance)
            Following = true;
        _lastOffset = offset;
    }
}
