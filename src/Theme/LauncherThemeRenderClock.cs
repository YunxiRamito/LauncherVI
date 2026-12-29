using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// Samples the scene timeline on compositor frames. Elapsed is playback time,
/// excluding startup and render suspensions; the refresh rate only affects sampling.
/// </summary>
internal sealed class LauncherThemeRenderClock : IDisposable
{
    internal static readonly TimeSpan DefaultMaxDelta = TimeSpan.FromMilliseconds(250);

    private readonly Stopwatch _stopwatch = new();
    private readonly TimeSpan _maxDelta;
    private TimeSpan? _lastTimestamp;
    private bool _isRunning;
    private bool _suspended;
    private bool _isDisposed;

    internal LauncherThemeRenderClock(TimeSpan? maxDelta = null)
    {
        _maxDelta = maxDelta ?? DefaultMaxDelta;
        if (_maxDelta <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxDelta), "The render delta limit must be greater than zero.");
    }

    internal event EventHandler<LauncherThemeRenderTickEventArgs>? Tick;

    internal bool IsRunning => _isRunning;

    internal TimeSpan MaxDelta => _maxDelta;

    internal TimeSpan Elapsed { get; private set; }

    internal void Start(bool suspended = false)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_isRunning)
            return;

        _stopwatch.Reset();
        _lastTimestamp = null;
        Elapsed = TimeSpan.Zero;
        _isRunning = true;
        _suspended = true;
        SetSuspended(suspended);
    }

    internal void SetSuspended(bool suspended)
    {
        if (!_isRunning || _suspended == suspended)
            return;

        _suspended = suspended;
        _lastTimestamp = null;
        if (suspended)
        {
            CompositionTarget.Rendering -= OnRendering;
            _stopwatch.Stop();
        }
        else
        {
            _stopwatch.Start();
            CompositionTarget.Rendering += OnRendering;
        }
    }

    internal void Stop()
    {
        if (!_isRunning)
            return;

        SetSuspended(true);
        _isRunning = false;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        Stop();
        _isDisposed = true;
    }

    private void OnRendering(object? sender, object args)
    {
        if (!_isRunning || _suspended)
            return;

        TimeSpan timestamp = args is RenderingEventArgs rendering ? rendering.RenderingTime : _stopwatch.Elapsed;
        TimeSpan? previous = _lastTimestamp;
        _lastTimestamp = timestamp;
        if (previous == timestamp)
            return;

        TimeSpan delta = previous is { } last ? timestamp - last : TimeSpan.Zero;
        // Rebase after a long stall instead of jumping ahead on the first frame back.
        if (delta < TimeSpan.Zero || delta > _maxDelta)
            delta = TimeSpan.Zero;

        Elapsed += delta;
        Tick?.Invoke(this, new LauncherThemeRenderTickEventArgs(Elapsed, delta));
    }
}

internal sealed class LauncherThemeRenderTickEventArgs(TimeSpan elapsed, TimeSpan delta) : EventArgs
{
    /// <summary>Total playback time since the first rendered frame of this run.</summary>
    internal TimeSpan Elapsed { get; } = elapsed;

    /// <summary>Time since the previous distinct frame, or zero after a suspension.</summary>
    internal TimeSpan Delta { get; } = delta;
}
