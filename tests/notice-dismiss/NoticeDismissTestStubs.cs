namespace Microsoft.UI.Dispatching
{
    internal sealed class DispatcherQueue : SynchronizationContext
    {
        private readonly object _sync = new();
        public bool HasThreadAccess => Monitor.IsEntered(_sync);
        public bool TryEnqueue(Action callback)
        {
            lock (_sync)
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try { callback(); }
                finally { SetSynchronizationContext(previous); }
            }
            return true;
        }
        // Never run a posted continuation inline inside the current dispatcher callback.
        public override void Post(SendOrPostCallback callback, object? state) =>
            ThreadPool.QueueUserWorkItem(_ => TryEnqueue(() => callback(state)));

        public DispatcherQueueTimer CreateTimer() => new();
    }

    internal sealed class DispatcherQueueTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsRunning { get; private set; }
        public event Action<DispatcherQueueTimer, object>? Tick;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        internal void Fire() => Tick?.Invoke(this, new object());
    }
}

namespace LauncherVI.Plugins
{
    internal interface IDanmakuNotifications
    {
        long CurrentUid { get; }
        bool IsDeferred(bool everyone);
        void Mention(string messageId, string sender, string original, bool everyone, Action<bool>? delivery);
    }
}

namespace LauncherVI.Engine
{
    internal sealed class NotificationSettings
    {
        public bool Enabled { get; set; } = true;
        public bool Quiet { get; set; }
        public bool AvoidFullscreen { get; set; }
        public bool FullscreenMentions { get; set; }
        public bool MentionSound { get; set; }
        public bool MessageSound { get; set; }
        public bool ScoutSound { get; set; }
        public bool PrivateMentions { get; set; }
        public int Volume { get; set; }
        public HashSet<string> DisabledIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Allows(string id, bool defaultEnabled = true) =>
            Enabled && !Quiet && !DisabledIds.Contains(id) && defaultEnabled;
    }

    internal sealed class LauncherRuntimeSettings
    {
        public NotificationSettings Notifications { get; } = new();
    }

    internal static class LauncherRuntime
    {
        public static LauncherRuntimeSettings Settings { get; } = new();
    }
}

namespace LauncherVI
{
    internal sealed class LauncherText
    {
        public string Get(string key) => key switch
        {
            "savesCloudUploadProgress" => "Uploading: {0:F2}/{1:F2} MB",
            "savesCloudUploadCount" => "Backed up {0}/{1}",
            _ => key
        };
    }

    internal static class PluginNotifications
    {
        public static bool DefaultFor(string key) => true;
    }

    internal static class FullscreenApp
    {
        public static bool IsActive { get; set; }
        public static bool Active() => IsActive;
    }

    internal static class MentionSoundSync
    {
        public static void Claim(string id) { }
    }

    internal sealed class StarScoutReportHost
    {
        public bool WaitForBackup { get; set; }
        internal readonly TaskCompletionSource FirstUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Done { get; set; }
        public bool Canceled { get; set; }
        public bool Success { get; set; }
        public int Percent { get; set; }
    }
}
