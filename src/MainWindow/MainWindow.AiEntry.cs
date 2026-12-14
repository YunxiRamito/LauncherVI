using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _aiEntrySweep;
    private bool? _aiEntrySeen;
    private static string AiSeenMarker => Path.Combine(LauncherPaths.DataDir, "ai-notices", "entry.seen");

    private static bool HasOpenedAi()
    {
        if (File.Exists(AiSeenMarker)) return true;
        try
        {
            // Older builds only recorded acknowledgement and conversations.
            string notices = Path.Combine(LauncherPaths.DataDir, "ai-notices");
            string history = Path.Combine(LauncherPaths.DataDir, "ai-conversations");
            return (Directory.Exists(notices) && Directory.EnumerateFiles(notices, "*.accepted").Any())
                || (Directory.Exists(history) && Directory.EnumerateFileSystemEntries(history).Any());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    private void MarkAiEntrySeen()
    {
        StopAiEntrySweep();
        if (_aiEntrySeen == true && File.Exists(AiSeenMarker)) return;
        _aiEntrySeen = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AiSeenMarker)!);
            using var marker = File.Open(AiSeenMarker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void StopAiEntrySweep()
    {
        _aiEntrySweep?.Stop();
        _aiEntrySweep = null;
        AiSweep.Opacity = 0;
    }

    private void UpdateAiEntrySweep()
    {
        if (!AiTitleButton.IsLoaded || AiTitleButton.Visibility != Visibility.Visible || _closed
            || _reduceMotion || _highContrast || _appearance.MotionEffects != AppearanceMotionEffects.Full
            || (_aiEntrySeen ??= HasOpenedAi()))
        {
            StopAiEntrySweep();
            return;
        }
        if (_aiEntrySweep is not null) return;

        // Three brief glints with quiet intervals. Only the star masks the highlight.
        var sweep = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = -1 });
        sweep.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(1060), Value = 1,
            KeySpline = new KeySpline { ControlPoint1 = new Point(.32, 0), ControlPoint2 = new Point(.5, 1) }
        });
        Storyboard.SetTarget(sweep, AiSweepOffset);
        Storyboard.SetTargetProperty(sweep, "X");
        _aiEntrySweep = new Storyboard
        {
            BeginTime = TimeSpan.FromMilliseconds(650),
            Duration = TimeSpan.FromSeconds(5),
            RepeatBehavior = new RepeatBehavior(3),
            FillBehavior = FillBehavior.Stop
        };
        _aiEntrySweep.Children.Add(sweep);
        AiSweep.Opacity = 1;
        _aiEntrySweep.Begin();
    }
}
