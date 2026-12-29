using System.IO;
using System.Text.Json;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private bool _managedActionBusy;
    private CancellationTokenSource? _extraInstallCancellation;
    private int _turnDrawerGeneration;
    internal Func<string, Func<bool>, Task<string>>? ConfirmShaderCleanup { get; set; }
    internal Func<IReadOnlyList<(string Repo, string Build, string ExtraId)>>? ListInstallableExtras { get; set; }
    internal Func<string, string, string, Func<bool>, CancellationToken, Task<string>>? ConfirmExtraInstall { get; set; }

    private void BindManagedActions()
    {
        _orchestrator.ManagedActionDispatch = RequestManagedActionAsync;
        _orchestrator.OldShaderDispatch = RequestOldShaderCacheAsync;
        _orchestrator.LocalModDispatch = RequestLocalModAsync;
        _orchestrator.DataMigrationDispatch = RequestDataMigrationAsync;
        _orchestrator.DeepSettingsDispatch = RequestDeepSettingsAsync;
        _orchestrator.SettingVerificationDispatch = RequestSettingVerificationAsync;
        _orchestrator.SaveApproval = RequestSaveApprovalAsync;
        _orchestrator.PickSaveFolder = PickSaveFolderAsync;
        _orchestrator.ListSettingsBackups = ListManagedBackups;
        _orchestrator.SettingsUndo.Read = ReadUndoSettings;
        _orchestrator.SettingsUndo.Confirm = ConfirmSettingsUndoAsync;
        _orchestrator.ListInstallableExtras = () =>
        {
            if (!DispatcherQueue.HasThreadAccess || ConfirmExtraInstall is null || !CanInstallExtra()) return [];
            try { return ListInstallableExtras?.Invoke() ?? []; }
            catch (Exception) { return []; } // A missing local catalog must not prevent ordinary chat.
        };
    }

    private bool CanInstallExtra() =>
        IsLoaded && _isOpen && !_isClosing && _turnDrawerGeneration == _animationGeneration && !NeedsAcknowledgement &&
        _officialConversationUid is > 0 && LauncherAuth.IsSignedIn &&
        AiManagedAction.ExtraAllowed(_settings) && !ConversationScopeChanged(_settings) &&
        AiManagedAction.ExtraAllowed(LauncherAiSettingsStore.Load());

    private ValueTask<bool> RequestSaveApprovalAsync(McpSaveApprovalRequest request, CancellationToken cancellation)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_managedActionBusy || _fileApprovalDialog is not null || _deleteConversationDialog is not null ||
                _issueDialogOpen || XamlRoot is not { } root)
            {
                result.TrySetResult(false);
                return;
            }
            int generation = _conversationGeneration;
            bool CanProceed() => generation == _conversationGeneration && !cancellation.IsCancellationRequested &&
                _turnCts?.Token == cancellation && _isOpen && !_isClosing && !ConversationScopeChanged(_settings) &&
                AiManagedAction.Allowed(_settings) && AiManagedAction.Allowed(LauncherAiSettingsStore.Load()) &&
                _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning != true &&
                McpSaveTools.ActiveRoot(LauncherRuntime.Settings) == (request.IsDirectoryChange ? request.SourceRoot : request.TargetRoot);
            try
            {
                _managedActionBusy = true;
                if (!CanProceed()) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = root, Title = request.Title(T),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock { Text = request.Detail(T), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                    },
                    PrimaryButtonText = request.IsDirectoryChange
                        ? T("mcpSaveDirectoryConfirm", "更改目录")
                        : T("mcpSaveImportConfirm", "导入存档"),
                    CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
                };
                _fileApprovalDialog = dialog;
                using var cancel = cancellation.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                result.TrySetResult(CanProceed() && await ShowAiDialogAsync(dialog) == ContentDialogResult.Primary && CanProceed());
            }
            catch (Exception) { result.TrySetResult(false); }
            finally
            {
                _fileApprovalDialog = null;
                _managedActionBusy = false;
                result.TrySetResult(false);
            }
        })) return ValueTask.FromResult(false);
        return new ValueTask<bool>(result.Task.WaitAsync(cancellation));
    }

    private Task<string> RequestManagedActionAsync(AiManagedAction request, CancellationToken cancellation)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_managedActionBusy || _fileApprovalDialog is not null || _deleteConversationDialog is not null || _issueDialogOpen)
            {
                result.TrySetResult("busy");
                return;
            }
            try
            {
                _managedActionBusy = true;
                result.TrySetResult(await ConfirmManagedActionAsync(request, cancellation));
            }
            catch (OperationCanceledException) { result.TrySetResult("cancelled"); }
            catch (Exception) { result.TrySetResult("operation_failed"); }
            finally { _managedActionBusy = false; }
        })) return Task.FromResult("gui_unavailable");
        return result.Task;
    }

    private async Task<string> ConfirmManagedActionAsync(AiManagedAction request, CancellationToken cancellation)
    {
        int generation = _conversationGeneration;
        bool CanProceed() => !cancellation.IsCancellationRequested && generation == _conversationGeneration &&
            _isOpen && !_isClosing && AiManagedAction.Allowed(_settings) && AiManagedAction.Allowed(LauncherAiSettingsStore.Load());
        bool Running(LauncherSettings settings) => _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning == true ||
            McpToolHelpers.DetectRunningGameProcesses(settings).Running;
        if (!CanProceed() || XamlRoot is not { } root) return "cancelled";
        var settings = LauncherRuntime.Settings;
        if (Running(settings)) return "game_running";
        if (request.IsExtraInstall)
        {
            if (ConfirmExtraInstall is not { } install || request.Repo is not { } target ||
                request.Version is not { } build) return "gui_unavailable";
            bool CanInstall() => !cancellation.IsCancellationRequested && generation == _conversationGeneration &&
                _turnCts?.Token == cancellation && CanInstallExtra() && !Running(LauncherRuntime.Settings);
            if (!CanInstall()) return "cancelled";
            string result = "operation_failed";
            using var installCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            try
            {
                _extraInstallCancellation = installCancellation;
                result = AiManagedAction.ExtraOutcome(await install(target, build, request.Id, CanInstall, installCancellation.Token));
                return result;
            }
            catch (OperationCanceledException)
            {
                result = "cancelled";
                return result;
            }
            finally
            {
                _extraInstallCancellation = null;
                LauncherLog.Write("ai", $"install_extra: {result}");
            }
        }
        if (request.IsShaderCleanup)
        {
            if (ConfirmShaderCleanup is not { } confirm || request.Repo is not { } repo) return "gui_unavailable";
            string outcome = await confirm(repo, () => CanProceed() && !Running(LauncherRuntime.Settings));
            LauncherLog.Write("precompile", $"AI shader cleanup confirmation: {outcome}");
            return outcome;
        }

        // Fetch the target from the same stores used by list_saves_and_mods. Nothing from the model
        // is combined into a path. A second lookup after consent protects against changed selection.
        string title, detail, primaryLabel;
        (string File, string Name, long Bytes, DateTime At)? archive = null;
        string? saves = null;
        WorkshopInstalledRecord? mod = null;
        AiSettingsBackup? previous = null;
        if (request.IsRollback)
        {
            previous = ReadManagedBackup(request.Id);
            if (previous is null) return "backup_unavailable";
            if (previous.Changes.Count == 0) return "unchanged";
            title = T("aiSettingsRollback", "还原这些设置？");
            primaryLabel = T("aiSettingsRollbackConfirm", "还原设置");
            detail = T("aiSettingsRollbackDetail", "只还原下列全局画面或外观选项。当前设置会成为新的备份。") +
                "\n\n" + string.Join("\n", previous.Changes.Select(field => "• " + T(AiSettingsBackup.Label(field.Key), field.Key)));
        }
        else if (request.IsRestore)
        {
            archive = ResolveManagedBackup(settings, request.Id);
            if (archive is null) return "backup_unavailable";
            saves = LauncherSaves.ResolveSavesDir(settings);
            if (!SafeRestoreTarget(saves)) return "invalid_save_directory";
            title = T("aiRestoreTitle", "还原存档备份？");
            primaryLabel = T("aiRestoreConfirm", "还原存档");
            detail = T("aiRestoreDetail", "将替换下方目录中的存档。如有现有存档，会先自动备份，备份失败则停止。") +
                "\n\n" + archive.Value.Name + "\n" + saves;
        }
        else
        {
            mod = ResolveManagedMod(request);
            if (mod is null) return "mod_missing_or_ambiguous";
            if (mod.Enabled == request.Enabled) return "unchanged";
            title = request.Enabled == true ? T("aiEnableMod", "启用此模组？") : T("aiDisableMod", "停用此模组？");
            primaryLabel = request.Enabled == true
                ? T("aiEnableModConfirm", "启用 Mod")
                : T("aiDisableModConfirm", "停用 Mod");
            detail = $"{mod.EffectiveDisplayName} ({mod.Id})\n{mod.TargetRepo} · {mod.TargetVersion}\n{mod.InstalledPath}";
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            },
            PrimaryButtonText = primaryLabel,
            CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
        };
        using (cancellation.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide())))
        {
            if (!CanProceed() || await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !CanProceed()) return "cancelled";
        }
        settings = LauncherRuntime.Settings;
        if (Running(settings)) return "game_running";
        if (previous is not null)
        {
            var latest = ReadManagedBackup(request.Id);
            if (latest is null || !previous.SameSelection(latest)) return "target_changed";
            cancellation.ThrowIfCancellationRequested();
            return RestoreManagedBackup(latest) ? "completed" : "restore_failed";
        }
        if (archive is { } chosen)
        {
            if (chosen != ResolveManagedBackup(settings, request.Id) ||
                saves != LauncherSaves.ResolveSavesDir(settings) || !SafeRestoreTarget(saves!)) return "target_changed";
            cancellation.ThrowIfCancellationRequested();
            var restored = await LauncherSaves.RestoreBackupAsync(settings, chosen.File, saves, null, cancellation);
            return restored.Ok ? "completed" : "restore_failed";
        }
        var current = ResolveManagedMod(request);
        if (current is null || JsonSerializer.Serialize(current) != JsonSerializer.Serialize(mod)) return "target_changed";
        cancellation.ThrowIfCancellationRequested();
        return LauncherWorkshopStore.SetModEnabled(current, request.Enabled!.Value, language: settings.Ui.Language).Ok
            ? "completed" : "mod_update_failed";
    }

    private static bool SafeRestoreTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || !McpToolHelpers.TryValidateDirectoryPath(target, "savesDir", out _, out _) ||
            Path.GetPathRoot(target) is not { } root || Path.TrimEndingDirectorySeparator(target) == root ||
            LauncherPaths.HasReparsePoint(root, target)) return false;
        // Never replace an unrecognized non-empty directory, for which the engine would skip its backup.
        return !Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any() ||
            LauncherSaves.ListSlots(target).Count > 0;
    }

    private static (string File, string Name, long Bytes, DateTime At)? ResolveManagedBackup(LauncherSettings settings, string name)
    {
        string folder = LauncherSaves.BackupDirOf(settings);
        if (string.IsNullOrWhiteSpace(folder) || !McpToolHelpers.TryValidateDirectoryPath(folder, "saveBackupDir", out _, out _) ||
            LauncherPaths.HasReparsePoint(Path.GetPathRoot(folder)!, folder)) return null;
        var rows = LauncherSaves.ListBackups(folder).Where(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (rows.Count != 1 || rows[0].Bytes <= 0 || File.GetAttributes(rows[0].File).HasFlag(FileAttributes.ReparsePoint)) return null;
        return rows[0];
    }

    private static WorkshopInstalledRecord? ResolveManagedMod(AiManagedAction request)
    {
        var rows = LauncherWorkshopRegistry.Default().Load().Where(m => request.Matches(m.Kind, m.Id, m.TargetRepo, m.TargetVersion))
            .Take(2).ToList();
        if (rows.Count != 1) return null;
        string path = rows[0].InstalledPath;
        return Path.IsPathFullyQualified(path) && Directory.Exists(path) &&
            !LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, path) ? rows[0] : null;
    }
}
