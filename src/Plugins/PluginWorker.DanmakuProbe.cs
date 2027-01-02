#if MODULE_FAULT_TESTS
using System.Net.Http;
using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    // Exercise the real in-window component with the existing offline HTTP fixtures.
    // Neither the anonymous stream nor a signed-in probe can touch a live endpoint.
    internal sealed class DanmakuProbeServices : IHttpAccess, IPluginAccount
    {
        public HttpClient CreateClient() => new(new OfflineDanmaku()) { Timeout = Timeout.InfiniteTimeSpan };
        public string DescribeRoute() => "Offline";
        public bool SignedIn => ProbeSignedIn;
        public string DisplayName => SignedIn ? "Offline" : "";
        public string AvatarUrl => "";
        public string BadgeId => "";
        public HttpClient? CreateAuthorizedClient() => SignedIn ? CreateClient() : null;
        public event EventHandler? Changed { add { } remove { } }
    }
}
#endif
