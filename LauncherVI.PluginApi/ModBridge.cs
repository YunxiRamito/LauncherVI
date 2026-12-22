namespace LauncherVI.Plugins;

/// <summary>
/// Read-only bridge letting a companion plugin inspect Workshop Mod status, navigate the
/// player to Workshop / Installed Mods settings, or request a user-confirmed repair (contract v10).
/// Resolve via <c>host.Services.TryGet&lt;IModBridgeService&gt;()</c>.
/// </summary>
public interface IModBridgeService
{
    /// <summary>Returns a point-in-time installation, health, and runtime snapshot for <paramref name="modId"/>.</summary>
    ModBridgeSnapshot GetModStatus(string modId);

    /// <summary>
    /// Raised when the selected repository, tracked Workshop mod records, or game running state
    /// changes. Subscribers should re-query <see cref="GetModStatus"/>.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>Opens Settings → Workshop focused on <paramref name="modId"/>.</summary>
    void OpenWorkshopMod(string modId);

    /// <summary>Opens Settings → Installed Mods (optionally hinting <paramref name="modId"/>).</summary>
    void OpenInstalledMods(string? modId = null);

    /// <summary>
    /// Prompts the player with a native host confirmation dialog and, if confirmed, delegates to
    /// the launcher's Workshop Mod repair / same-version redeploy handler. Never performs silent
    /// writes; returns <c>Ok = false</c> if cancelled, unavailable, or failed.
    /// </summary>
    Task<ModBridgeActionResult> RequestRepairModAsync(string modId, CancellationToken cancellation = default);
}

/// <summary>Outcome of a user-confirmed mod bridge action such as repair/redeploy (contract v10).</summary>
public sealed record ModBridgeActionResult(bool Ok, string Message);

/// <summary>Status of one Workshop Mod relative to the launcher's current state (contract v10).</summary>
public sealed class ModBridgeSnapshot
{
    public string ModId { get; init; } = string.Empty;

    public string SelectedRepository { get; init; } = string.Empty;

    public string SelectedVersion { get; init; } = string.Empty;

    public string BuildId { get; init; } = string.Empty;

    public string InstallId { get; init; } = string.Empty;

    public int? GamePid { get; init; }

    public bool Busy { get; init; }

    public bool CanRepair { get; init; }

    public bool InstalledInSelectedRepo { get; init; }

    public bool EnabledInSelectedRepo { get; init; }

    public bool InstalledAnywhere { get; init; }

    public string InstalledVersion { get; init; } = string.Empty;

    public string SelectedBuildDirectory { get; init; } = string.Empty;

    /// <summary>Local deployment root. Never include this path in an external status request.</summary>
    public string InstallPath { get; init; } = string.Empty;

    public bool IsGameRunning { get; init; }

    public int ActiveBuildCount { get; init; }

    /// <summary>
    /// Mod health in the selected repository:
    /// <c>"not-installed"</c>, <c>"ready"</c>, <c>"disabled"</c>, <c>"missing"</c>, or <c>"conflict"</c>.
    /// </summary>
    public string HealthStatus { get; init; } = "not-installed";

    /// <summary>Number of tracked files in the selected (or active) Mod install record.</summary>
    public int InstalledFilesCount { get; init; }
}
