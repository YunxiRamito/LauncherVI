using LauncherVI.Plugins;

namespace LauncherVI.PluginManifestChecks;

internal static class PluginLaunchChecks
{
    private sealed class Clock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public void Advance(int seconds) => _seconds += seconds;
    }

    private sealed class Observer : ILaunchObserver
    {
        internal readonly List<string> Events = [];
        internal GameExitInfo? LastExit { get; private set; }
        public void OnGameLaunching(LaunchSessionInfo session) => Events.Add("launching");
        public void OnGameStarted(LaunchSessionInfo session) => Events.Add($"started:{session.ProcessId}");
        public void OnGameExited(GameExitInfo session)
        {
            LastExit = session;
            Events.Add($"exited:{session.ExitCode}");
        }
    }

    internal static void Run(Action<string, bool> check)
    {
        var clock = new Clock();
        var tracker = new PluginLaunchTracker(clock);
        var observer = new Observer();
        LaunchSessionInfo Launch()
        {
            var session = new LaunchSessionInfo { RepositoryId = "test", Executable = "game.exe" };
            tracker.Begin(session);
            observer.OnGameLaunching(session);
            return session;
        }
        void Started(LaunchSessionInfo session, int pid)
        {
            if (tracker.TryStart(session, pid)) observer.OnGameStarted(session);
        }
        void End(LaunchSessionInfo? session, int exitCode = -1, double? actual = null)
        {
            if (tracker.Finish(session, exitCode, actual) is { } exit) observer.OnGameExited(exit);
        }

        var normal = Launch();
        clock.Advance(30);
        Started(normal, 42);
        clock.Advance(10);
        Started(normal, 42);
        clock.Advance(110);
        End(normal, 0);
        End(normal);
        check("插件会话排除准备耗时，重复开始和结束只发一次",
            observer.Events.SequenceEqual(["launching", "started:42", "exited:0"]) &&
            observer.LastExit is { DurationSeconds: 120, RepositoryId: "test", Executable: "game.exe" } &&
            tracker.Current is null);

        observer.Events.Clear();
        var failed = Launch();
        clock.Advance(45);
        End(failed);
        End(failed);
        Started(failed, 99);
        check("建程失败或交接期间取消只有一次终态，不上报准备耗时",
            observer.Events.SequenceEqual(["launching", "exited:-1"]) &&
            observer.LastExit is { DurationSeconds: 0 });

        observer.Events.Clear();
        var first = Launch();
        Started(first, 7);
        clock.Advance(12);
        End(tracker.Current);
        check("强停按进程起点计时", observer.LastExit is { ExitCode: -1, DurationSeconds: 12 });
        var retry = Launch();
        Started(retry, 7);
        End(first, 1, 50);
        End(null);
        check("旧进程迟到退出或没有创建会话的失败不会关闭复用 PID 的重试",
            ReferenceEquals(tracker.Current, retry));
        clock.Advance(17);
        End(retry, 1, 2.5);
        End(tracker.Current);
        check("退出采用进程实际运行时长，排除 UI 延迟并防止关窗重复终结",
            observer.Events.SequenceEqual(["launching", "started:7", "exited:-1", "launching", "started:7", "exited:1"]) &&
            observer.LastExit is { DurationSeconds: 2.5 } && tracker.Current is null);
    }
}
