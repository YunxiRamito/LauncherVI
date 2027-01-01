namespace LauncherVI;

// A single capture loop owns both buffers. Only acknowledged frames become the comparison base.
internal sealed class WorkerFrameCache<T> where T : class
{
    private byte[] _previous = [];
    private byte[] _current = [];
    private (long Revision, int Width, T? State) _key;

    internal byte[] Prepare(int length) =>
        _current.Length == length ? _current : _current = new byte[length];

    internal bool Unchanged(long revision, int width, T? state) =>
        _key.Equals((revision, width, state)) && _current.AsSpan().SequenceEqual(_previous);

    internal void Accept(long revision, int width, T? state)
    {
        _key = (revision, width, state);
        (_current, _previous) = (_previous, _current);
    }

    internal void Reset() => _key = default;
}
