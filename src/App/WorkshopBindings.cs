using LauncherVI.Engine;

namespace LauncherVI;

// Shared by desktop and MCP. Never publish an unbound repository lock during startup.
internal static partial class LauncherWorkshopStore
{
    internal const string CustomModRepo = LauncherLocalRepository.Id;
    private const string XboxGameFile = LauncherGameAssets.ScarlettExecutable;
    private static string CustomModExecutable => Program.Runtime.Settings.Ui.CustomRepositoryExecutable;

    internal static Func<IDisposable?> TryBeginModUpdate { get; } = Program.Runtime.PortOperation.TryEnterUpdate;

    internal static Func<string, CancellationToken, Task<IDisposable>> AcquireRepoWriteLock { get; } =
        Program.Runtime.UpdateCoordinator.AcquireRepoWriteLockAsync;

    internal static Func<string, string, bool> IsModVersionSkipped { get; } =
        BindSkippedVersions(Program.Runtime);

    // Settings can be replaced after a commit. Bind the owner, never the current document.
    private static Func<string, string, bool> BindSkippedVersions(LauncherRuntime owner) =>
        (id, version) => owner.Settings.Updates.IsModVersionSkipped(id, version);

    internal static Func<WorkshopInstalledRecord, WorkshopInstalledRecord, LauncherModRollback.PendingSnapshot?>
        CaptureRollbackSnapshot { get; } = LauncherModRollback.CaptureBeforeUpdate;
}
