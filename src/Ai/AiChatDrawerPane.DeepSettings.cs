using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private static readonly JsonSerializerOptions WebMaxDepth32Json = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal SettingsPane? DeepSettingsPane { get; set; }

    private Task<(bool, string, string)> RequestDeepSettingsAsync(JsonObject args, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(AiDeepSettings.Result outcome)
        {
            bool ok = outcome.Error == null;
            result.TrySetResult((ok, JsonSerializer.Serialize(new { ok, error = outcome.Error, data = outcome.Data,
                page = "settings/launch-params" }, AiV2Actions.ProjectionJson), T("launchParams", "启动参数")));
        }
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_managedActionBusy || _fileApprovalDialog != null || _issueDialogOpen || _deleteConversationDialog != null)
            {
                Finish(new("busy"));
                return;
            }
            try
            {
                _managedActionBusy = true;
                Finish(AiDeepSettings.Parse(args) is { } request
                    ? await ConfirmGameOptionAsync(request, ct) : new("invalid_arguments"));
            }
            catch (OperationCanceledException) { Finish(new("cancelled")); }
            catch (Exception) { Finish(new("cannot_verify_settings")); }
            finally
            {
                _fileApprovalDialog = null;
                _managedActionBusy = false;
            }
        })) result.TrySetResult((false, """{"ok":false,"error":"gui_unavailable"}""", "GUI unavailable"));
        return result.Task;
    }

    private async Task<AiDeepSettings.Result> ConfirmGameOptionAsync(AiDeepSettings.Request request, CancellationToken ct)
    {
        int generation = _conversationGeneration;
        Guid conversationId = _activeLocalConversationId;
        string session = _orchestrator.SessionId;
        bool Active()
        {
            if (!LauncherAiSettingsStore.TryLoad(out var persisted)) return false;
            return _turnCts?.Token == ct && !ct.IsCancellationRequested && _orchestrator.SessionId == session &&
                _activeLocalConversationId == conversationId &&
                _conversationGeneration == generation && _turnDrawerGeneration == _animationGeneration &&
                IsLoaded && _isOpen && !_isClosing && !NeedsAcknowledgement && !ConversationScopeChanged(_settings) &&
                !ConversationScopeChanged(persisted) && AiManagedAction.Allowed(_settings) && AiManagedAction.Allowed(persisted) &&
                (persisted.Mode != AiServiceMode.Official || _officialConversationUid is > 0 && LauncherAuth.IsSignedIn);
        }
        bool Running() => _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning == true ||
            McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running;
        if (!Active() || XamlRoot is not { } root || DeepSettingsPane?.AiLaunchParams is not { } pane)
            return new("cancelled");
        if (request.Value != null && Running()) return new("game_running");
        if (pane.IsCapturingKeybind) return new("busy");
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo, selected = settings.Ui.SelectedVersion;
        if (!LauncherProtocol.IsSafeRepoId(repo) || settings.FindInstalled(repo) is not { } installed ||
            !McpLocalPath.SafeName(installed.Version) || !Directory.Exists(installed.PortDir) ||
            selected.Length > 0 && !string.Equals(selected, installed.Version, StringComparison.OrdinalIgnoreCase))
            return new("select_installed_version");
        string build = installed.Version, installDir = installed.PortDir;
        bool bindings = request.Kind == "keybind";
        (AiDeepSettings.Result Result, AiProfileFile? File) Prepare(PortLaunchProfile profile)
        {
            var values = LauncherRuntime.Settings.PortProfileValuesFor(repo);
            AiProfileFile ReadFile() => ReadOptionFile(profile, bindings, installDir);
            if (bindings)
            {
                if (profile.KeybindSchema == null || profile.Storage.ControlsIni is not { } spec)
                    return (new("no_keybind_schema"), null);
                if (spec.EnabledByOption.Length > 0 && (profile.FindOption(spec.EnabledByOption) is not { } gate ||
                    !LauncherPortProfiles.IsTruthy(LauncherPortProfiles.ResolveEffectiveValue(profile, gate, values))))
                    return (new("keybinds_disabled", new { enableFirst = spec.EnabledByOption }), null);
                var file = ReadFile();
                return (AiDeepSettings.Binding(request, profile, file.Parse(), settings.Ui.Language), file);
            }
            var options = AiDeepSettings.Options(profile, request);
            if (request.Value != null && options is [var option] &&
                GameSettingPins.PinnedValue(profile, option, values) != null)
                return (new("option_pinned"), null);
            var ini = options is [{ Target: "ini" }] ? ReadFile() : null;
            return (AiDeepSettings.Graphics(request, profile, options, values, ini?.Parse(), settings.Ui.Language), ini);
        }
        if (pane.AiSelectedProfile() is not { } profile) return new("no_port_profile");
        var preview = Prepare(profile);
        if (preview.Result.Pending is not { } change) return preview.Result;
        string Display(string value) => bindings ? LauncherControlsIni.DisplayToken(value, settings.Ui.Language)
            : profile.FindOption(change.Key)?.Choices.FirstOrDefault(c => c.Value == value)?.Label(settings.Ui.Language)
                ?? (value.Length == 0 ? "—" : value);
        string detail = $"{repo}  /  {build}\n{change.Label}  ({change.Key})\n{Display(change.Before)}  →  {Display(change.After)}";
        if (preview.File != null)
            detail += $"\n\n{Path.GetFileName(preview.File.FileName)}\n" +
                T("aiDeepSettingsShared", "使用同一配置文件的其他版本或仓库也会受影响。");
        else
            detail += "\n\n" + T("aiDeepSettingsRepoShared", "此设置按仓库保存。该仓库中支持此选项的其他版本也可能使用新值。");
        detail += "\n\n" + T("aiDeepSettingsNote", "请核对仓库、版本及修改内容。下次启动游戏时使用新设置。");
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("aiDeepSettingsTitle", "修改当前版本的游戏设置？"),
            Content = new ScrollViewer { MaxHeight = 300, Content = new TextBlock
                { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
            PrimaryButtonText = T("aiDeepSettingsApply", "应用更改"),
            CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
        };
        _fileApprovalDialog = dialog;
        using (ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide())))
            if (!Active() || await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !Active()) return new("cancelled");

        using var lease = LauncherRuntime.PortOperation.TryEnter();
        if (lease == null || pane.IsCapturingKeybind) return new("busy");
        if (Running()) return new("game_running");
        var current = LauncherRuntime.Settings;
        if (current.Ui.SelectedRepo != repo || current.Ui.SelectedVersion != selected ||
            current.FindInstalled(repo) is not { } active || active.Version != build || active.PortDir != installDir ||
            !Directory.Exists(installDir) || pane.AiSelectedProfile() is not { } fresh || fresh.Id != profile.Id)
            return new("target_changed");
        var rechecked = Prepare(fresh);
        if (rechecked.Result.Pending != change || rechecked.File != preview.File || !Active()) return new("target_changed");
        bool SaveProfile()
        {
            var live = LauncherSettingsStore.Load(persistMigration: false);
            var json = WebMaxDepth32Json;
            var disk = ReadManagedJson(LauncherPaths.SettingsFile, true);
            if (!JsonNode.DeepEquals(disk, JsonSerializer.SerializeToNode(live, json)) ||
                !JsonNode.DeepEquals(disk, JsonSerializer.SerializeToNode(current, json)) || !Active()) return false;
            live.SetPortProfileValue(repo, change.Key, change.Remove ? null : change.After);
            return McpToolHelpers.SaveSettingsWithBackup(live);
        }
        SettingReceipts(_activeConversationScope).Invalidate();
        bool saved = preview.File != null ? preview.File.Apply(change, Active)
            : LauncherSettingsStore.TryReplaceSettings(SaveProfile);
        if (!saved || !Active()) return new("save_not_verified");
        string? readBack;
        try
        {
            var values = ReadProfileValues(repo);
            readBack = ReadOption(fresh, installDir, request.Kind, change.Key, values,
                new Lazy<PortIniDocument>(() => ReadOptionFile(fresh, false, installDir).Parse()));
        }
        catch (Exception) { return new("save_not_verified"); }
        if (!AiSettingVerification.ReadBackMatches(change.After, readBack))
            return new("save_not_verified", new { key = change.Key, before = change.Before, requested = change.After, readBack });
        var savedAt = DateTimeOffset.UtcNow;
        bool receiptSaved = SaveSettingReceipt(new(_activeConversationScope, conversationId, repo, build, fresh.Id,
            request.Kind, change.Key, change.Before, change.After, savedAt));
        try { pane.RevealAiOption(fresh, change.Key, bindings); }
        catch (Exception) { /* The verified write has already succeeded. Refresh on the next page open. */ }
        return new(Data: new { status = "saved", saved = true, savedAt, repo, version = build, key = change.Key,
            value = change.After, before = change.Before, after = change.After, readBack, nextLaunch = true,
            sharedFile = preview.File != null, storageScope = preview.File != null ? "shared_file" : "repository",
            receiptSaved, runtimeEffect = "unconfirmed",
            observed = (string?)null, faultVerification = "awaiting_retest", fixConfirmed = false });
    }
}
