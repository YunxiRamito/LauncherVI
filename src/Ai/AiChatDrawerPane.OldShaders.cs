using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Mcp;

namespace LauncherVI;

internal sealed record OldShaderRequest(string Session, string Repo, string? Version, string? PreviewId,
    bool Writable, Func<bool> Allowed, CancellationToken Cancellation);

public sealed partial class AiChatDrawerPane
{
    internal Func<OldShaderRequest, Task<(bool Ok, string ResultJson, string Summary)>>? ManageOldShaderCache { get; set; }

    private Task<(bool, string, string)> RequestOldShaderCacheAsync(JsonObject args, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            void Fail(string error) => result.TrySetResult((false, JsonSerializer.Serialize(new { ok = false, error }),
                T("aiOldShaderStopped", "旧版缓存清理未完成")));
            if (_managedActionBusy || _fileApprovalDialog is not null || _issueDialogOpen || _deleteConversationDialog is not null ||
                ManageOldShaderCache is not { } manage) { Fail("busy"); return; }
            try
            {
                _managedActionBusy = true;
                string? Field(string key) => args[key] is JsonValue node && node.TryGetValue<string>(out var value) &&
                    value is { Length: > 0 and <= 128 } && !value.Any(char.IsControl) ? value : null;
                string? version = Field("version"), id = Field("previewId");
                if (args.Any(p => p.Key is not ("repoId" or "version" or "previewId") || Field(p.Key) is null) ||
                    Field("repoId") is not { } repo || !LauncherProtocol.IsSafeRepoId(repo) ||
                    version is not null && !McpLocalPath.SafeName(version) ||
                    id is not null && (version is null || !Guid.TryParseExact(id, "N", out _)))
                {
                    Fail("invalid_arguments");
                    return;
                }
                string session = _orchestrator.SessionId;
                bool Writable() => AiManagedAction.Allowed(_settings) && AiManagedAction.Allowed(LauncherAiSettingsStore.Load());
                bool Allowed() => _turnCts?.Token == ct && !ct.IsCancellationRequested && session == _orchestrator.SessionId &&
                    _turnDrawerGeneration == _animationGeneration && _isOpen && !_isClosing && IsLoaded && !NeedsAcknowledgement &&
                    !ConversationScopeChanged(_settings) && _settings.AllowLauncherTools && LauncherAiSettingsStore.Load().AllowLauncherTools &&
                    (id is null || Writable());
                if (!Allowed()) { Fail("cancelled"); return; }
                result.TrySetResult(await manage(new(session, repo, version, id, Writable(), Allowed, ct)));
            }
            catch (OperationCanceledException) { Fail("cancelled"); }
            catch (McpFileFault error) { Fail(error.Code); }
            catch (Exception) { Fail("cannot_verify_cache"); }
            finally { _managedActionBusy = false; }
        })) result.TrySetResult((false, """{"ok":false,"error":"gui_unavailable"}""", "GUI unavailable"));
        return result.Task;
    }
}
