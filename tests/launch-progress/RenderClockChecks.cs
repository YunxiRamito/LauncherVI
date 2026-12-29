using LauncherVI;
using Microsoft.UI.Xaml.Media;

// Stand in for the WinUI compositor so the actual clock runs on a headless test host.
namespace Microsoft.UI.Xaml.Media
{
    internal sealed class RenderingEventArgs(TimeSpan time)
    {
        public TimeSpan RenderingTime => time;
    }

    internal static class CompositionTarget
    {
        public static event EventHandler<object>? Rendering;
        public static int Subscribers => Rendering?.GetInvocationList().Length ?? 0;
        public static void Draw(int ms) =>
            Rendering?.Invoke(null, new RenderingEventArgs(TimeSpan.FromMilliseconds(ms)));
    }
}

internal static class RenderClockChecks
{
    internal static void Run(Action<bool, string> check)
    {
        using var clock = new LauncherThemeRenderClock();
        int frames = 0;
        clock.Tick += (_, _) => frames++;
        clock.Start(suspended: true);
        CompositionTarget.Draw(10);
        check(CompositionTarget.Subscribers == 0 && frames == 0, "a hidden start must not subscribe");
        clock.SetSuspended(false);
        clock.SetSuspended(false);
        check(CompositionTarget.Subscribers == 1, "resume must subscribe exactly once");
        CompositionTarget.Draw(20);
        CompositionTarget.Draw(36);
        for (int i = 0; i < 1000; i++)
        {
            clock.SetSuspended(true);
            clock.SetSuspended(false);
        }
        clock.SetSuspended(true);
        for (int i = 37; i < 10037; i++) CompositionTarget.Draw(i);
        check(frames == 2 && CompositionTarget.Subscribers == 0, "hidden frames must not wake the clock");
        clock.SetSuspended(false);
        CompositionTarget.Draw(10037);
        CompositionTarget.Draw(10053);
        check(clock.Elapsed == TimeSpan.FromMilliseconds(32) && frames == 4, "exclude hidden time after resume");
        clock.SetSuspended(true);
        clock.Stop();
        clock.SetSuspended(false);
        check(!clock.IsRunning && CompositionTarget.Subscribers == 0, "restore must not restart a stopped clock");
        clock.Start();
        check(clock.Elapsed == TimeSpan.Zero && CompositionTarget.Subscribers == 1, "restart resets elapsed time");
        clock.Dispose();
        check(CompositionTarget.Subscribers == 0, "dispose must unsubscribe");
    }
}
