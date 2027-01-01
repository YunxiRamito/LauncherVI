using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// Called on the UI thread after the benchmark collector posts a final verdict.
    /// The launch generation and consent epoch make an old run's callback harmless once
    /// consent changes or another launch has started.
    /// </summary>
    private Task ShowScoutCaptureFeedbackAsync(ScoutCaptureFeedback feedback, int launchGeneration, RunConsent consent)
    {
        if (_closed || feedback == ScoutCaptureFeedback.None)
            return Task.CompletedTask;
        if (launchGeneration != _preparation.Generation || !consent.Current()) return Task.CompletedTask;
        string key = ScoutCapture.FeedbackTextKey(feedback);
        if (key.Length == 0)
            return Task.CompletedTask;
        return _infoWindowClient.EnqueueTrackedAsync("scout.capture", _text.Get("noticeScoutCaptureTitle"), _text.Get(key));
    }
}
