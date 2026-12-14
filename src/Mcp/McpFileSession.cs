namespace LauncherVI.Mcp;

internal enum McpFileAccessMode { ReadOnly, Ask, FullAccess }
internal enum McpFileOperation { List, Read, Write, CreateDirectory, Copy, Move, Delete }
internal enum McpFileApprovalKind { ExternalAccess, Destructive }
internal enum McpFileDestructiveAction { None, Delete, Overwrite }
internal enum McpFileApprovalDecision { Deny, AllowOnce, AllowForSession }
internal enum McpFileTargetRole { Target, Source, Destination }

internal sealed record McpFileApprovalTarget(string Path, string ScopeDirectory, McpFileTargetRole Role);

// Confirm only in a trusted UI. The values of Path and ScopeDirectory are untrusted display text.
internal sealed record McpFileApprovalRequest(
    McpFileApprovalKind Kind,
    McpFileOperation Operation,
    McpFileDestructiveAction DestructiveAction,
    IReadOnlyList<McpFileApprovalTarget> Targets,
    IReadOnlyList<McpFileApprovalTarget> RequestedScopes,
    bool CanAllowForSession);

internal delegate ValueTask<McpFileApprovalDecision> McpFileApprovalHandler(
    McpFileApprovalRequest request, CancellationToken cancellation);

// Keep one instance per chat. To revoke cached grants or change modes, replace the session
// and cancel pending requests. Tool arguments and stdio cannot construct or override this object.
internal sealed class McpFileSession
{
    private const int MaxGrants = 128;
    private readonly McpFileApprovalHandler? _approve;
    private readonly HashSet<McpFileGrant> _grants = new();

    internal McpFileSession(McpFileAccessMode mode, McpFileApprovalHandler? approve = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        _approve = approve;
    }

    internal McpFileAccessMode Mode { get; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal bool Granted(McpFileGrant grant) => _grants.Contains(grant);
    internal bool CanPrompt => _approve is not null;
    internal bool CanRemember(int count) => count > 0 && count <= MaxGrants - _grants.Count;
    internal void Remember(IEnumerable<McpFileGrant> grants) => _grants.UnionWith(grants);

    internal async ValueTask<McpFileApprovalDecision> ApproveAsync(
        McpFileApprovalRequest request, CancellationToken cancellation)
    {
        if (_approve is null) return McpFileApprovalDecision.Deny;
        // A faulty host callback cannot convert into permission or expose its exceptions to the model.
        try
        {
            McpFileApprovalDecision decision = await _approve(request, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return decision;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception) { return McpFileApprovalDecision.Deny; }
    }
}

internal readonly record struct McpFileGrant(
    McpFileOperation Operation, McpFileTargetRole Role, string ExactDirectory, string DirectoryIdentity, ulong FileId, long CreationTime);
