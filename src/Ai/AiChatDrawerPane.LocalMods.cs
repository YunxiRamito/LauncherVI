using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private (string Session, LocalModScan Scan)? _modPreview;

    private Task<(bool, string, string)> RequestLocalModAsync(string name, JsonObject args, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_managedActionBusy || _fileApprovalDialog is not null || _issueDialogOpen || _deleteConversationDialog is not null)
            {
                result.TrySetResult(ModError("busy"));
                return;
            }
            try
            {
                _managedActionBusy = true;
                result.TrySetResult(await HandleLocalModAsync(name, args, ct));
            }
            catch (OperationCanceledException) { result.TrySetResult(ModError("cancelled")); }
            catch (McpFileFault ex) { result.TrySetResult(ModError(ex.Code)); }
            catch (Exception) { result.TrySetResult(ModError("operation_failed")); }
            finally { _managedActionBusy = false; }
        })) result.TrySetResult((false, """{"ok":false,"error":"gui_unavailable"}""", "GUI unavailable"));
        return result.Task;
    }

    private (bool, string, string) ModError(string code) =>
        (false, JsonSerializer.Serialize(new { ok = false, error = code }),
            code == "rollback_incomplete" ? T("aiModIncomplete", "回退未完成，请检查目标目录和 Mod 列表。") :
            code == "no_mod_folders" ? T("aiModFindEmpty", "未找到可访问的 mods 文件夹，请直接选择 Mod 所在的文件夹。") :
            code == "cancelled" ? T("cancel", "取消") : T("aiModStopped", "Mod 操作未完成"));

    private async Task<(bool, string, string)> HandleLocalModAsync(string name, JsonObject args, CancellationToken ct)
    {
        string session = _orchestrator.SessionId;
        bool Active() => _turnCts?.Token == ct && !ct.IsCancellationRequested && _orchestrator.SessionId == session &&
            IsLoaded && _isOpen && !_isClosing && !NeedsAcknowledgement && _turnDrawerGeneration == _animationGeneration &&
            !ConversationScopeChanged(_settings) && AiManagedAction.Allowed(_settings) &&
            AiManagedAction.Allowed(LauncherAiSettingsStore.Load());
        bool Running() => _orchestrator.CaptureLauncherContext?.Invoke()?.TrackedGameRunning == true ||
            McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running;
        if (!Active() || XamlRoot is not { } root) return ModError("cancelled");
        async Task<ContentDialogResult> Confirm(string title, string detail, bool offerSearch = false, ComboBox? choices = null)
        {
            if (!Active()) return ContentDialogResult.None;
            var description = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var scroll = new ScrollViewer
            {
                MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = title, Content = scroll,
                PrimaryButtonText = offerSearch ? T("aiModHere", "检查当前") : T("aiFileOnce", "仅允许本次"),
                SecondaryButtonText = offerSearch ? T("aiModFind", "查找 mods") : "",
                CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
            };
            if (choices is not null)
            {
                // Display the full path below the picker even when the closed item is elided.
                var pathText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                AutomationProperties.SetLiveSetting(pathText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
                var panel = new StackPanel { Spacing = 10 };
                if (!_reduceMotion)
                    panel.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 3 } };
                panel.Children.Add(description);
                panel.Children.Add(choices);
                panel.Children.Add(pathText);
                scroll.Content = panel;
                dialog.IsPrimaryButtonEnabled = false;
                choices.SelectionChanged += (_, _) =>
                {
                    pathText.Text = choices.SelectedItem as string ?? "";
                    dialog.IsPrimaryButtonEnabled = choices.SelectedIndex >= 0;
                };
            }
            else scroll.Content = description;
            _fileApprovalDialog = dialog;
            using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
            try
            {
                if (!Active()) return ContentDialogResult.None;
                var answer = await ShowAiDialogAsync(dialog);
                return Active() ? answer : ContentDialogResult.None;
            }
            finally { _fileApprovalDialog = null; }
        }
        string? Text(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) &&
            !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl) ? s : null;
        var latest = _modPreview;
        _modPreview = null;
        if (name == "scan_local_mods")
        {
            if (args.Any(p => p.Key is not ("path" or "targetRepo" or "targetVersion") || Text(p.Key) is null))
                return ModError("invalid_arguments");
            var state = _orchestrator.CaptureLauncherContext?.Invoke();
            string? repo = Text("targetRepo") ?? state?.SelectedRepo;
            string? version = Text("targetVersion");
            var targets = LauncherWorkshopStore.LoadDeployedBuilds().Where(t =>
                (repo is null || t.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)) &&
                (version is null || t.Version == version)).ToArray();
            if (targets.Length > 1 && version is null && repo == state?.SelectedRepo && state?.SelectedVersion is { } activeVersion &&
                targets.Count(t => t.Version == activeVersion) == 1)
                targets = targets.Where(t => t.Version == activeVersion).ToArray();
            if (targets.Length != 1) return ModError(targets.Length == 0 ? "no_deployed_target" : "specify_repo_and_version");
            var target = targets[0];
            string title = T("aiModScanTitle", "检查这些本地 Mod？");
            string? path = Text("path") ?? LauncherPluginFileDialog.Show(App.MainWindowHandle(), PluginPathKind.Folder, title, "", [], privateSelection: true);
            if (string.IsNullOrWhiteSpace(path)) return ModError("cancelled");
            var source = McpLocalPath.Parse(path.Replace('/', '\\').TrimEnd('\\'));
            var policy = McpLauncherFilePolicy.Load();
            if (policy.Blocks(source)) return ModError("protected_path");
            string scope = T("aiModScanDetail", "仅检查所选文件或文件夹第一层的 DLL 和 ZIP。助手会收到文件名和布局检查结果，不会收到文件内容。");
            string targetLabel = "\n→ " + target.Repo + " · " + target.Version;
            bool offerSearch = !source.Leaf.Equals("mods", StringComparison.OrdinalIgnoreCase) &&
                (Text("path") is null || Path.GetExtension(source.Leaf).ToLowerInvariant() is not (".dll" or ".zip"));
            string find = offerSearch ? "\n\n" + T("aiModFindDetail", "选了旧启动器目录？可在本机查找两层以内名为 mods 的文件夹，再选择要检查的一个。") : "";
            var answer = await Confirm(title, scope + find + "\n\n" + source.Value + targetLabel, offerSearch);
            if (answer == ContentDialogResult.Secondary && offerSearch)
            {
                var found = await Task.Run(() => LocalModMigration.FindModFolders(source, policy, ct), ct);
                if (!Active()) return ModError("cancelled");
                if (found.Folders.Length == 0) return ModError("no_mod_folders");
                var choices = new LauncherComboBox
                {
                    PlaceholderText = T("aiModChoose", "选择 Mod 来源文件夹"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = found.Folders.Select(f => f.Value).ToArray(), SelectedIndex = -1
                };
                AutomationProperties.SetAutomationId(choices, "AiModSourceFolder");
                AutomationProperties.SetName(choices, choices.PlaceholderText);
                string limit = found.Truncated ? "\n" + T("aiModFindLimit", "仅列出部分结果。找不到目标时，请直接选择对应的 mods 文件夹。") : "";
                answer = await Confirm(choices.PlaceholderText, scope + limit + targetLabel, choices: choices);
                if (answer != ContentDialogResult.Primary || choices.SelectedIndex < 0) return ModError("cancelled");
                source = found.Folders[choices.SelectedIndex];
            }
            if (answer != ContentDialogResult.Primary) return ModError("cancelled");
            policy = McpLauncherFilePolicy.Load();
            var scan = await Task.Run(() => LocalModMigration.Scan(source, target, policy, LauncherWorkshopRegistry.Default(), ct), ct);
            if (!Active()) return ModError("cancelled");
            _modPreview = (session, scan);
            var clashes = scan.Items.SelectMany(i => i.Destinations ?? []).GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (true, JsonSerializer.Serialize(new
            {
                ok = true, scanId = scan.Id, targetRepo = target.Repo, targetVersion = target.Version, truncated = scan.Truncated,
                items = scan.Items.Select(i => new
                {
                    itemId = i.ItemId, name = Path.GetFileName(i.File), status = i.Status, layout = i.Layout,
                    conflictsWith = scan.Items.Where(other => other != i && i.Destinations is { } paths &&
                        paths.Any(p => clashes.Contains(p) && other.Destinations?.Contains(p, StringComparer.OrdinalIgnoreCase) == true))
                        .Select(o => o.ItemId)
                })
            }), T("aiModScanDone", "已检查本地 Mod"));
        }

        if (name != "import_local_mods" || args.Count != 2 || Text("scanId") is not { } scanId ||
            args["itemIds"] is not JsonArray { Count: >= 1 and <= 16 } items ||
            items.Any(i => i is not JsonValue v || !v.TryGetValue<string>(out _))) return ModError("invalid_arguments");
        if (latest is not { } saved || saved.Session != session) return ModError("scan_required");
        var preview = saved.Scan;
        string[] ids = items.Select(i => i!.GetValue<string>()).ToArray();
        var selected = preview.Select(scanId, ids);
        if (selected.Length == 0) return ModError("invalid_or_conflicting_selection");
        bool SameTarget() => LauncherWorkshopStore.LoadDeployedBuilds().Contains(preview.Target);
        if (!SameTarget()) return ModError("target_changed");
        if (Running()) return ModError("game_running");
        string detail = T("aiModImportDetail", "Mod 可在游戏启动时运行代码。仅导入你信任的来源。布局检查不能保证安全或游戏兼容性。保留原件，不覆盖已有文件。可在设置 → Mod 中卸载。") +
            "\n\n" + preview.Source + "\n→ " + preview.Target.Repo + " · " + preview.Target.Version + "\n" + preview.Target.Directory +
            "\n\n" + string.Join("\n\n", selected.Select(i => Path.GetFileName(i.File) + " · SHA256 " + i.Sha256[..12] +
                "\n" + string.Join("\n", i.Destinations!.Select(p => "→ " + p))));
        if (await Confirm(T("aiModImportTitle", "将这些 Mod 导入启动器？"), detail) != ContentDialogResult.Primary)
            return ModError("cancelled");
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null) return ModError("busy");
        if (!SameTarget()) return ModError("target_changed");
        if (Running()) return ModError("game_running");
        string outcome = await Task.Run(() => LocalModMigration.Import(preview, scanId, ids, McpLauncherFilePolicy.Load(),
            LauncherWorkshopRegistry.Default(), ct), ct);
        return outcome == "completed"
            ? (true, JsonSerializer.Serialize(new { ok = true, status = outcome, imported = ids, undoPage = "settings/mods" }),
                T("aiModImportDone", "已导入本地 Mod"))
            : ModError(outcome);
    }
}
