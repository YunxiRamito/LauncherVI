using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// Called on the UI thread after the benchmark collector posts a final verdict.
    /// The launch generation and consent epoch make an old run's callback harmless once
    /// consent changes or another launch has started.
    /// </summary>
    private void ShowScoutCaptureFeedback(ScoutCaptureFeedback feedback, int launchGeneration, int scoutEpoch)
    {
        if (_closed || feedback == ScoutCaptureFeedback.None)
            return;
        if (launchGeneration != Volatile.Read(ref _launchFlowGeneration) ||
            scoutEpoch != Volatile.Read(ref _scoutEpoch))
        {
            return;
        }
        if (!string.Equals(LauncherRuntime.Settings.Telemetry.ConsentState, "accepted",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        string key = ScoutCapture.FeedbackTextKey(feedback);
        if (key.Length == 0)
            return;
        ShowLauncherNotice("scout.capture", _text.Get("noticeScoutCaptureTitle"), _text.Get(key));
    }
}
