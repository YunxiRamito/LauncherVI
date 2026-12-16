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

// Native-only, single-use consent. Never include provider/user paths or fingerprints
// from this preview in a tool result, and never turn a file grant into save consent.
internal sealed record McpSavePreview(string RelativePath, int? Number, bool Autosave, string Progress,
    string Version, string Modified);

internal sealed record McpSaveChange(McpSavePreview Source, McpSavePreview Target, bool Skip);

internal sealed record McpSaveApprovalRequest(
    string SourceRoot, string TargetRoot, IReadOnlyList<McpSaveChange> Changes, bool IsDirectoryChange)
{
    internal string Title(Func<string, string, string> t) => IsDirectoryChange
        ? t("mcpSaveDirectoryTitle", "更改存档目录？") : t("mcpSaveImportTitle", "导入选中的存档？");

    internal string Detail(Func<string, string, string> t)
    {
        string Display(string path) => path.Length == 0 ? t("mcpSaveDefault", "自动选择") : path;
        string Describe(McpSavePreview slot)
        {
            string name = slot.Autosave ? t("savesSlotAutosaveBadge", "自动保存槽")
                : slot.Number is { } number ? string.Format(t("savesSlotManualBadgeFormat", "手动槽位 {0}"), number) : "";
            string progress = slot.Version.Length == 0 ? t("savesSlotFree", "空闲槽位")
                : slot.Progress.Length == 0 ? t("savesSlotUnnamed", "未命名存档") : slot.Progress;
            return string.Join(" · ", new[] { name, progress, slot.Modified }.Where(s => s.Length > 0))
                + "\n" + slot.RelativePath;
        }
        var lines = new List<string>
        {
            IsDirectoryChange
                ? t("mcpSaveDirectoryDetail", "这会改变启动器使用的存档位置，不会移动或复制存档。")
                : t("mcpSaveImportDetail", "将复制以下存档槽的全部版本。已有存档会先备份，备份失败则停止。"),
            "", t("aiFileSource", "来源") + " · " + Display(SourceRoot),
            t("aiFileDestination", "目标") + " · " + Display(TargetRoot)
        };
        foreach (var item in Changes)
        {
            string action = item.Skip ? t("mcpSaveSkip", "跳过") : item.Target.Version.Length == 0
                ? t("mcpSaveAdd", "新增") : t("mcpSaveReplace", "替换");
            string version = item.Target.Version.Length == 0 || item.Skip ? item.Source.Version
                : item.Target.Version + " → " + item.Source.Version;
            lines.Add("\n" + action + " · " + version);
            lines.Add(t("aiFileSource", "来源") + " · " + Describe(item.Source));
            lines.Add(t("aiFileDestination", "目标") + " · " + Describe(item.Target));
        }
        return string.Join("\n", lines);
    }
}

internal delegate ValueTask<bool> McpSaveApprovalHandler(McpSaveApprovalRequest request, CancellationToken cancellation);

// Keep one instance per chat. To revoke cached grants or change modes, replace the session
// and cancel pending requests. Tool arguments and stdio cannot construct or override this object.
internal sealed class McpFileSession
{
    private const int MaxGrants = 128;
    private readonly McpFileApprovalHandler? _approve;
    private readonly HashSet<McpFileGrant> _grants = new();

    internal McpFileSession(McpFileAccessMode mode, McpFileApprovalHandler? approve = null,
        McpSaveApprovalHandler? approveSave = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        _approve = approve;
        ApproveSave = mode == McpFileAccessMode.ReadOnly ? null : approveSave;
    }

    internal McpFileAccessMode Mode { get; }
    internal McpSaveApprovalHandler? ApproveSave { get; }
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
