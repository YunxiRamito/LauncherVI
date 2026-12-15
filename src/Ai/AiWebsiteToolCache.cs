namespace LauncherVI.Ai;

/// <summary>Serialize discovery, but never cache an outage as an empty tool catalog.</summary>
internal sealed class AiWebsiteToolCache(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<AiWebsiteToolDef> _tools = [];
    private long _loadedAt;

    internal async Task<IReadOnlyList<AiWebsiteToolDef>> GetAsync(
        Func<CancellationToken, Task<IReadOnlyList<AiWebsiteToolDef>>> fetch, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tools.Count > 0 && _clock.GetElapsedTime(_loadedAt) < TimeSpan.FromMinutes(15))
                return _tools;

            var tools = await fetch(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (tools.Count == 0) return [];
            _tools = tools;
            _loadedAt = _clock.GetTimestamp();
            return _tools;
        }
        finally { _gate.Release(); }
    }
}
