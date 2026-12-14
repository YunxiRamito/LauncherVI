using LauncherVI.Ai;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    internal void BindLauncherContext(Func<AiLauncherContext?> capture) =>
        _orchestrator.CaptureLauncherContext = capture;
}
