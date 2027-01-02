using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.Windows.ApplicationModel.DynamicDependency;

namespace LauncherVI;

// Only compiled into the temporary UI host by Run.ps1. There is no test switch
// in the public application and this process never constructs MainWindow.
public static class Program
{
    internal static readonly string Root = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException();
    internal static LauncherRuntime Runtime { get; } = new(() => LauncherSettingsStore.Current, LauncherSettingsStore.Save);
    internal static void Record(string text) => File.AppendAllText(Path.Combine(Root, "native-result.txt"), text + "\n");
    internal static void Fail(Exception e)
    {
        Record($"FAIL {e.GetType().Name} {e.HResult:X8} {e.Message}\n{e.StackTrace}");
        Environment.Exit(1);
    }
    [STAThread]
    private static int Main(string[] args)
    {
        if (!Path.IsPathFullyQualified(Root) || Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA") != Path.Combine(Root, "fixture")
            || !AppContext.BaseDirectory.StartsWith(Path.Combine(Root, "native") + "\\", StringComparison.OrdinalIgnoreCase)) return 2;
        try {
            if (args is ["--save-tools"])
            {
                CheckSaveToolsAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (!Bootstrap.TryInitialize(Microsoft.WindowsAppSDK.Release.MajorMinor, Microsoft.WindowsAppSDK.Release.VersionTag,
                new PackageVersion(Microsoft.WindowsAppSDK.Runtime.Version.UInt64), Bootstrap.InitializeOptions.None, out int hr))
            {
                Record($"Runtime unavailable {hr:X8}");
                return 3;
            }
            Run();
        } catch (Exception e) { Fail(e); }
        return 0;
    }
    private static async Task CheckSaveToolsAsync()
    {
        if (LauncherPaths.DataDir != Path.Combine(Root, "fixture")) throw new Exception("Isolation check");
        LauncherAiSettingsStore.Save(LauncherAiSettings.Defaults with { Mode = AiServiceMode.Custom,
            AllowWebsiteMcp = false, AllowLauncherTools = true, FileAccessMode = McpFileAccessMode.Ask });
        var folder = Path.Combine(Program.Root, "旧启动器", "7952987A", "saves");
        var target = Path.Combine(Program.Root, "new", "7952987A", "saves");
        string slot = "SARC0000~abcdef0123456789";
        var path = Path.Combine("0009000000000001", "test-user", slot, "v1", "0");
        foreach (var root in new[] { folder, target })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllText(Path.Combine(root, path), root == folder ? "incoming" : "existing");
        }
        var settings = Runtime.Settings;
        settings.Saves.Dir = target;
        settings.Saves.BackupDir = Path.Combine(Program.Root, "backups");
        if (!LauncherSettingsStore.Save(settings) || McpSaveTools.ActiveRoot(McpSaveTools.ReadSettings()) != target)
            throw new Exception("Unexpected active root");
        bool accept = false;
        int prompts = 0;
        var session = new McpFileSession(McpFileAccessMode.Ask, approveSave: (preview, _) =>
        {
            prompts++;
            File.WriteAllText(Path.Combine(Root, "preview.json"), JsonSerializer.Serialize(preview));
            return ValueTask.FromResult(accept);
        });
        var request = new JsonObject { ["sourceRoot"] = folder, ["slotIds"] = new JsonArray(slot), ["conflictMode"] = "replace" };
        if (!McpToolHelpers.TryValidateDirectoryPath(target, "savesDir", out var normalized, out var error) || normalized != target)
            throw new Exception("Target validation " + error);
        if (!LauncherSaves.IsValidSaveTarget(target, settings)) throw new Exception("Invalid save layout");
        var scan = McpSaveTools.Scan(new JsonObject { ["path"] = folder }, default);
        if (scan.IsError || scan.Payload["roots"]?[0]?["slots"]?[0]?["id"]?.ToString() != slot)
            throw new Exception("Unexpected save scan " + scan.Payload);
        foreach (bool allow in new[] { false, true })
        {
            accept = allow;
            var reply = await McpSaveTools.ImportAsync(request, session, new SaveAccess(Runtime.PortOperation, () => Runtime.Settings), default);
            if (prompts != (allow ? 2 : 1)) throw new Exception("Missing save approval");
            if (reply.IsError == allow || (allow ? reply.Payload["replaced"]?.ToString() != "1" :
                reply.Payload["error"]?.ToString() != "confirmation_required"))
                throw new Exception("Unexpected save consent " + reply.Payload);
            if (File.ReadAllText(Path.Combine(folder, path)) != "incoming" ||
                File.ReadAllText(Path.Combine(target, path)) != (allow ? "incoming" : "existing"))
                throw new Exception("Unexpected save data");
            bool backedUp = Directory.Exists(settings.Saves.BackupDir) &&
                Directory.EnumerateFiles(settings.Saves.BackupDir, "*.zip", SearchOption.AllDirectories).Any();
            if (backedUp != allow) throw new Exception("Unexpected backup");
            var receipt = new AiImportReceipt();
            receipt.Observe("import_saves_from_directory", !reply.IsError, reply.Payload.ToJsonString());
            if (receipt.HasResults != allow || receipt.CheckSaves || (allow && !receipt.SaveSlots.SequenceEqual([0])))
                throw new Exception("Save receipt did not match the committed import");
            Record("PASS save import, receipt and backup " + allow);
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Run()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}

public partial class App : Application
{
    internal static void RecoverWorkshop() => throw new InvalidOperationException("No workshop recovery in the isolated UI host.");
    internal static bool HasUnhandledCrashOccurred => false;
    internal static Exception? StartupResourceError => null;
    internal static bool HandleUnhandledCrash(string source, Exception? error, bool triggerRollbackIfPending) => false;
    private Window? _host;
    internal static nint MainWindowHandle() => Current is App { _host: { } host } ? WinRT.Interop.WindowNative.GetWindowHandle(host) : 0;
    internal App(bool widgetWorker) : this()
    {
        if (widgetWorker) throw new InvalidOperationException("No widget worker in the isolated UI host.");
    }

    public App()
    {
        UnhandledException += (_, e) => Program.Fail(e.Exception);
        InitializeComponent();
    }

    private static AiChatDrawerPane CreateDrawer(WorkshopReceivers receivers, Func<PortWatchSnapshot?>? ranking = null)
    {
        var runtime = Program.Runtime;
        var settings = new WindowSettings(() => runtime.Settings, LauncherSettingsStore.ReloadLive,
            LauncherSettingsStore.TryCommit, LauncherSettingsChanges.PersistSaveSelection,
            () => LauncherSettingsStore.Load(persistMigration: false).DiskRevision);
        var game = new GameDirectoryAccess(runtime.GameExePath, path => LauncherSettingsChanges.SelectGameDirectory(runtime.Settings, path));
        var repositories = new RepositoryAccess(runtime.Repositories,
            new(() => true, _ => Task.FromResult(runtime.Repositories.Current),
                (_, _) => throw new InvalidOperationException("No cloud probes in isolated host.")),
            _ => throw new InvalidOperationException("No remote catalog in the isolated UI host."),
            () => runtime.Catalog, runtime.AdapterFor,
            runtime.RegisterInstalledPort, port => LauncherSettingsStore.SaveInstallation(port),
            new(runtime.UpdateCoordinator.AcquireRepoWriteLockAsync, settings.Read,
                LauncherSettingsStore.InstalledVersionsForUpdate, settings.TryCommit,
                runtime.AdapterFor, runtime.RegisterInstalledPort));
        AiProtocolClient.RenewSession offline = static (_, _) => Task.FromResult(false);
        var pane = new AiChatDrawerPane { DeepSettingsPane = new SettingsPane() };
        pane.AttachServices(settings, ManagedSettings.Create(), runtime.Jobs, runtime.PortOperation,
            repositories, game, ranking ?? (() => null), offline, () => settings);
        pane.DeepSettingsPane.BindPanes(settings, game, repositories, runtime.PortOperation,
            runtime.UpdateCoordinator, runtime.Jobs, offline, new(receivers.Update, settings.Read, repositories.Read, () => throw new InvalidOperationException("offline")), receivers, LauncherSettingsChanges.EditExtras);
        return pane;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try {
            Program.Record(LauncherIntegrity.Describe());
            if (LauncherPaths.DataDir != Path.Combine(Program.Root, "fixture")) throw new Exception("Isolation check");
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_PORT_PROFILES_ONLY") == "1")
            {
                _host = new Window();
                using var lifetime = new ModuleManager(fault => Program.Fail(new InvalidOperationException(fault.ToString())));
                var drawer = CreateDrawer(new(lifetime.Mod, lifetime.Plugin, lifetime.Update, lifetime.Workshop, lifetime.Widgets));
                try { await drawer.DeepSettingsPane!.AiLaunchParams.CheckPortProfilesAsync(_host); }
                finally { _host.Close(); }
                Program.Record("PASS native UI");
                Exit();
                return;
            }
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_THEME_CATALOG_ONLY") == "1")
            {
                _host = new Window();
                try { await WorkshopPane.CheckThemeCatalogAsync(_host); }
                finally { _host.Close(); }
                Program.Record("PASS native UI");
                Exit();
                return;
            }
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_MULTIPLAYER_MEDIA_ONLY") == "1")
            {
                _host = new Window();
                try
                {
                    await MultiplayerMediaChecks.RunAsync(_host);
                    Program.Record("PASS native UI");
                }
                finally { _host.Close(); }
                Exit();
                return;
            }
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_RANKING_ONLY") == "1")
            {
                _host = new Window();
                await CheckRankingAsync();
                Program.Record("PASS native UI");
                _host.Close();
                Exit();
                return;
            }
            bool packMenu = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_MOD_PACK_MENU_ONLY") == "1";
            bool cloud = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_CLOUD_SAVES_ONLY") == "1";
            bool updates = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_UPDATES_ONLY") == "1";
            bool layout = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_SKIN_LAYOUT_ONLY") == "1";
            bool gallery = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_EXTRA_GALLERY_ONLY") == "1";
            bool tasks = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_TITLE_TASKS_ONLY") == "1";
            bool savePicker = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_SAVE_PICKER_ONLY") == "1";
            bool badges = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_VERSION_BADGES_ONLY") == "1";
            if (layout || updates || badges || savePicker || tasks || gallery || cloud || packMenu || Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_PLUGINS_ONLY") == "1")
            {
                _host = new Window();
                if (layout) await new SettingsPane().CheckFirstOverviewLayoutAsync(_host);
                else if (updates) await UpdatePane.CheckPreferencesAsync(_host);
                else if (badges) await LauncherRepositoryPickerPanel.CheckVersionBadgesAsync(_host);
                else if (savePicker) await LauncherSavePickerPanel.CheckAsync(_host);
                else if (tasks) await AiChatDrawerPane.CheckTitleTasksAsync(_host);
                else if (gallery) await AiChatDrawerPane.CheckExtraGalleryAsync(_host);
                else if (cloud) await LauncherRepositoryPane.CheckCloudSavesAsync(_host);
                else if (packMenu) await ModsPane.CheckPackMenuAsync(_host);
                else await PluginsPane.CheckPluginModesAsync(_host);
                Program.Record("PASS native UI");
                _host.Close();
                Exit();
                return;
            }
            LauncherAiSettingsStore.Save(LauncherAiSettings.Defaults with {
                Mode = AiServiceMode.Custom, CustomBaseUrl = "http://127.0.0.1:1",
                CustomModel = "offline", AllowWebsiteMcp = false, AllowLauncherTools = true
            });
            _host = new Window();
            using var modules = new ModuleManager(fault => Program.Fail(new InvalidOperationException(fault.ToString())));
            var pane = CreateDrawer(new(modules.Mod, modules.Plugin, modules.Update, modules.Workshop, modules.Widgets));
            var entry = new Button();
            var root = new Grid { Children = { entry, pane } };
            var state = new HostWindowState();
            LoopingMotion.Register(root, state);
            _host.Content = root;
            _host.AppWindow.IsShownInSwitchers = false;
            _host.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1040, 760));
            _host.AppWindow.Show(false);
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_SESSIONS_ONLY") == "1")
                await pane.CheckSessionsAsync(entry);
            else
            {
                await AiChatDrawerPane.CheckLoopingMotionAsync(root, state);
                await pane.CheckNativeAsync(entry);
            }
            Program.Record("PASS native UI");
            _host.Close();
            Exit();
        } catch (Exception e) { Program.Fail(e); }
    }
}

public sealed partial class AiChatDrawerPane
{
    internal static async Task Until(Func<bool> condition, string name)
    {
        for (int i = 0; i < 120; i++)
        {
            if (condition()) { Program.Record("PASS " + name); return; }
            await Task.Delay(40);
        }
        throw new TimeoutException(name);
    }
    internal static async Task CheckLoopingMotionAsync(Grid root, HostWindowState state)
    {
        var probe = new Border { IsHitTestVisible = false };
        var events = new List<bool>();
        LoopingMotion.Track(probe, events.Add);
        state.SetMinimized(true);
        root.Children.Add(probe);
        await Until(() => events.Count > 0, "motion observer attached");
        state.SetMinimized(false);
        state.SetMinimized(true);
        state.SetMinimized(false);
        if (!events.SequenceEqual(new[] { false, true, false, true }))
            throw new Exception("Motion did not follow initial and changed visibility");
        root.Children.Remove(probe);
        await Until(() => events.Count == 5 && !events[^1], "motion stopped on unload");
        state.SetMinimized(true);
        state.SetMinimized(false);
        if (events.Count != 5) throw new Exception("Detached element retained its motion subscription");
        root.Children.Add(probe);
        await Until(() => events.Count == 6 && events[^1], "motion resumed on reload");
        state.SetMinimized(true);
        state.SetMinimized(false);
        if (events.Count != 8 || !events[^1]) throw new Exception("Duplicate motion subscription");
        root.Children.Remove(probe);
        await Until(() => events.Count == 9 && !events[^1], "motion subscription released");
    }

    internal static void Press(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private async Task CheckSessionDisclosureAsync()
    {
        _settings = _settings with { Mode = AiServiceMode.Official };
        await ResetConversationAsync();
        await Until(() => NoticePage.Visibility == Visibility.Visible && !IsConversationSessionsOpen &&
            SessionRail.Visibility == Visibility.Collapsed && !GetDrawerFocusStops().Contains(InputBox),
            "official notice blocks session list and input");
        // 只模拟已获确认的页面状态，不写入账号、提醒记录或请求官方接口。
        _officialAcknowledged = true;
        SynchronizeOfficialDisclosure();
        await Until(() => IsConversationSessionsOpen && NoticePage.Visibility == Visibility.Collapsed,
            "leaving the notice restores the inline rail");
    }

    internal async Task CheckSessionsAsync(Button entry)
    {
        LauncherOnlineStatus.SetManualOffline(true);
        ApplyLocalization(new LauncherText(CultureInfo.GetCultureInfo("zh-CN"), "zh-CN"));
        Width = 860;
        Open(entry, false);
        if (!_reduceMotion && (IntroMask.Visibility != Visibility.Visible || IsConversationSessionsOpen ||
            _activeStoryboard?.Children.Count != 5)) throw new InvalidOperationException("Unexpected opening sequence.");
        await Until(() => _drawerSettled && IntroMask.Visibility == Visibility.Collapsed && IsConversationSessionsOpen &&
            _sessionsAnimation == null && SessionRail.ActualWidth > 240 && PaneSurface.ActualWidth > _paneWidth + 240 &&
            SessionsDismissLayer.Visibility == Visibility.Collapsed && GetDrawerFocusStops().Contains(InputBox) &&
            GetDrawerFocusStops().Contains(NewChatButton), "stars finish before the inline rail and keyboard can reach both columns");
        Press(NewChatButton);
        await Until(() => IsConversationSessionsOpen && !_isResettingConversation, "new chat keeps the inline rail");
        Press(CollapseSessionsButton);
        await Until(() => !IsConversationSessionsOpen && SessionRail.Visibility == Visibility.Collapsed &&
            _windowSettings.Current.Ui.AiSessionsCollapsed && LauncherSettingsStore.Load(persistMigration: false).Ui.AiSessionsCollapsed,
            "explicit collapse persisted");
        Dismiss();
        await Until(() => !IsOpen, "drawer closes to its anchor");
        Open(entry, true);
        await Until(() => _drawerSettled && !IsConversationSessionsOpen && ConversationSessionsButton.IsLoaded,
            "reopen respects collapsed preference with reduced motion");
        Press(ConversationSessionsButton);
        await Until(() => IsConversationSessionsOpen && !LauncherSettingsStore.Load(persistMigration: false).Ui.AiSessionsCollapsed,
            "expansion persisted");
        Width = 420;
        await Until(() => !_sessionsBeside && !IsConversationSessionsOpen && InputBox.IsEnabled,
            "narrow mode keeps the composer clear");
        Press(ConversationSessionsButton);
        await Until(() => IsConversationSessionsOpen && SessionsDismissLayer.Visibility == Visibility.Visible &&
            !GetDrawerFocusStops().Contains(InputBox), "narrow user-initiated overlay");
        ReturnToChat();
        Width = 860;
        await Until(() => IsConversationSessionsOpen && _sessionsBeside, "narrow mode does not overwrite desktop preference");
        await CheckSessionDisclosureAsync();
        Dismiss();
        await Until(() => !IsOpen && !IsConversationSessionsOpen, "dismiss cleans up both columns");
    }

    internal async Task CheckNativeAsync(Button entry)
    {
        var dispatched = new List<string?>();
        BindProtocolDispatch(req => dispatched.Add(req.Target));
        ApplyLocalization(new LauncherText(CultureInfo.GetCultureInfo("zh-CN"), "zh-CN"));
        Open(entry, true, false);
        await Until(() => IsLoaded && InputBox.IsEnabled && !_isResettingConversation && _isOpen, "native drawer open");
        bool issueOnly = Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_ISSUE_ONLY") == "1";
        if (!issueOnly)
        {
            foreach (var chip in new[] { QuickPrompt2, QuickPrompt3 })
            {
                int count = _orchestrator.History.Count;
                Press(chip);
                await Until(() => !IsBusy && _orchestrator.History.Count == count + 2, "native quick action " + chip.Name);
                var history = _orchestrator.History;
                if (history[^2].Content != chip.Content.ToString() || history[^1].Role != "assistant" ||
                    !history[^1].Content.Contains("[[launcher-actions]]") || history[^1].Content.Contains(Program.Root))
                    throw new Exception("Unexpected local response");
            }
            Press(QuickPrompt4);
            await Until(() => dispatched.LastOrDefault() == "settings/directories" && !IsBusy, "directory navigation");
            await CheckImportReceiptsAsync((Panel)entry.Parent, dispatched);
        }
        var draft = ShowIssueDraftAsync("### 测试问题\n界面复现步骤和实际结果");
        await Until(() => _visibleAiDialog is { IsLoaded:true }, "issue dialog visible");
        var dialog = _visibleAiDialog!;
        if (AutomationProperties.GetAutomationId(dialog) != "AiIssueDraft" || dialog.DefaultButton != ContentDialogButton.Close)
            throw new Exception("Unsafe issue default");
        var fields = ((StackPanel)((ScrollViewer)dialog.Content).Content).Children.OfType<TextBox>().ToArray();
        var title = fields[0];
        var body = fields[1];
        await Until(() => !body.IsReadOnly && !title.IsReadOnly, "offline draft permits manual entry");
        if (title.Text.Length != 0 || body.Text.Trim() != AiIssueDraft.VersionHeader(LauncherBuildInfo.DisplayVersion) ||
            dialog.IsPrimaryButtonEnabled || dialog.IsSecondaryButtonEnabled)
            throw new Exception("Offline draft exposed chat or enabled submission");
        title.Text = "手动标题";
        body.Text = "手动描述";
        await Until(() => dialog.IsPrimaryButtonEnabled && dialog.IsSecondaryButtonEnabled, "manual draft can be reviewed");
        await ClickDialogAsync(dialog, false);
        await draft;
        await Until(() => !_issueDialogOpen && _visibleAiDialog is null, "issue cancelled");
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_TEST_EVIDENCE_ONLY") == "1")
        {
            await CheckEvidenceAsync();
            CheckAppearanceBackup();
            return;
        }
        if (issueOnly) return;
        await CheckConsentAsync();
    }

    private void CheckAppearanceBackup()
    {
        const string variable = "LAUNCHER_APPEARANCE_DIR";
        string fixture = Path.Combine(Program.Root, "fixture");
        string live = LauncherSettingsPaths.Current("appearance.json");
        string backup = LauncherSettingsPaths.Backup("appearance.json");
        if (live != Path.Combine(fixture, "appearance.json") || Environment.GetEnvironmentVariable(variable) != fixture ||
            File.Exists(live) || File.Exists(backup)) throw new Exception("Expected a fresh appearance fixture");
        string source = Path.Combine(fixture, new string('图', 180), new string('景', 180),
            new string('画', 180), new string('面', 180) + ".png");
        var original = LauncherAppearanceSettings.Defaults with
        {
            Theme = AppearanceTheme.Light, WallpaperMode = "custom", WallpaperKind = "image", WallpaperSource = source
        };
        if (!LauncherAppearanceFile.Save(original) || new FileInfo(live).Length <= 4096)
            throw new Exception("Expected a valid large appearance document");
        File.Copy(live, backup);
        if (!LauncherAppearanceFile.Save(original with { Theme = AppearanceTheme.Dark }))
            throw new Exception("Appearance fixture change");
        try
        {
            // Only the consolidated path has rolling backups. Both files already exist in the fixture.
            Environment.SetEnvironmentVariable(variable, null);
            _ = JsonSerializer.SerializeToNode(_windowSettings.Current, WebMaxDepth32Json);
            var plan = ReadManagedBackup("appearance");
            if (plan is null || plan.Changes.Count != 1 || plan.Changes["theme"]?.ToString() != "Light" ||
                !RestoreManagedBackup(plan) || LauncherAppearanceFile.Load().WallpaperSource != source ||
                ReadUndoSettings(true, false)["theme"]?.ToString() != "Light" ||
                ReadUndoSettings(true, true)["theme"]?.ToString() != "Dark")
                throw new Exception("Appearance restore or undo verification");
            File.WriteAllText(backup, "{}" + new string(' ', LauncherAppearanceFile.MaximumBytes));
            if (ReadManagedBackup("appearance") is not null) throw new Exception("Oversize backup accepted");
            Program.Record("PASS appearance rollback after settings serialization, preserved wallpaper and bounded undo");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, fixture);
        }
    }

    private async Task CheckImportReceiptsAsync(Panel host, List<string?> dispatched)
    {
        const string saveTool = "import_saves_from_directory";
        const string modTool = "import_local_mods";
        const string saved = """{"ok":true,"imported":1,"mappings":[{"targetSlot":4,"verified":true,"action":"added"}]}""";
        const string installed = """{"ok":true,"status":"completed","imported":["m1"]}""";
        const string aliases = """[[launcher-actions]]{"actions":[{"type":"page","target":"settings/saves"},{"type":"page","target":"settings/mods"},{"type":"page","target":"settings/saves"},{"type":"page","target":"settings/mods"}]}[[/launcher-actions]]""";
        var actions = new StackPanel();
        host.Children.Add(actions);
        try
        {
            await Until(() => actions.IsLoaded, "native receipt panel loaded");
            var receipt = new AiImportReceipt();
            receipt.Observe(saveTool, true, saved);
            receipt.Observe(modTool, true, installed);
            int before = dispatched.Count;
            foreach (string message in new[] { "", "已经导入。\n" + aliases })
            {
                string cleaned = CleanAssistantTextAndRenderActions(message, actions, imports: receipt);
                if (cleaned.Trim() != (message.Length == 0 ? "" : "已经导入。"))
                    throw new Exception("Unexpected import reply text");
                var buttons = VisualDescendants<Button>(actions).ToArray();
                if (buttons.Length != 2)
                    throw new Exception("Expected two unique import receipt buttons");
                var slots = VisualDescendants<TextBlock>(actions)
                    .Single(b => AutomationProperties.GetAutomationId(b) == "AiImportedSlots");
                if (!slots.Text.Contains('4') || dispatched.Count != before)
                    throw new Exception("Missing slot 4 or unexpected navigation while rendering");
                foreach (string page in new[] { "saves", "mods" })
                {
                    var button = buttons.Single(b => AutomationProperties.GetAutomationId(b) == "AiSuggestedAction_Page_" + page);
                    Press(button);
                    await Until(() => dispatched.Count == before + 1 && dispatched[^1] == page,
                        "native receipt navigation " + page);
                    before++;
                }
            }

            var denied = new AiImportReceipt();
            denied.Observe(saveTool, false, saved);
            denied.Observe(modTool, false, installed);
            var skipped = new AiImportReceipt();
            skipped.Observe(saveTool, true, """{"ok":true,"imported":0,"skipped":1,"mappings":[{"targetSlot":4,"action":"skipped"}]}""");
            skipped.Observe(modTool, true, """{"ok":true,"status":"completed","imported":[],"skipped":["m1"]}""");
            foreach (var noImport in new[] { denied, skipped })
            {
                CleanAssistantTextAndRenderActions("", actions, imports: noImport);
                if (VisualDescendants<Button>(actions).Any() ||
                    VisualDescendants<TextBlock>(actions).Any(b => AutomationProperties.GetAutomationId(b) == "AiImportedSlots") ||
                    dispatched.Count != before)
                    throw new Exception("Denied or skipped import produced a receipt");
            }
            Program.Record("PASS native import receipts");
        }
        finally
        {
            host.Children.Remove(actions);
        }
    }

    internal static IEnumerable<T> VisualDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var descendant in VisualDescendants<T>(child))
                yield return descendant;
        }
    }

    internal static Button? FindButton(DependencyObject parent, string name)
    {
        if (parent is Button b && b.Name == name) return b;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindButton(VisualTreeHelper.GetChild(parent, i), name) is { } child) return child;
        return null;
    }

    private async Task CheckConsentAsync()
    {
        using var turn = new CancellationTokenSource();
        _turnCts = turn;
        _turnDrawerGeneration = _animationGeneration;
        // The isolated .NET process captured this exact preview via the production
        // import callback. The apphost on a low-integrity volume can show dialogs
        // but Windows does not permit it to exercise normal directory changes.
        var request = JsonSerializer.Deserialize<McpSaveApprovalRequest>(
            File.ReadAllText(Path.Combine(Program.Root, "preview.json")))!;
        if (LauncherIntegrity.IsLow)
        {
            var session = new McpFileSession(McpFileAccessMode.Ask, approveSave: RequestSaveApprovalAsync);
            var blocked = await McpSaveTools.ChangeDirectoryAsync(new JsonObject {
                ["directories"] = new JsonObject { ["savesDir"] = request.SourceRoot }
            }, session, _managed.Save, turn.Token);
            if (blocked.Payload["error"]?.ToString() != "low_integrity" || _visibleAiDialog != null)
                throw new Exception("Unexpected low-integrity result");
            Program.Record("PASS low-integrity explanation without prompt");
        }
        foreach (bool allow in new[] { false, true })
        {
            var approval = RequestSaveApprovalAsync(request, turn.Token);
            await Until(() => _visibleAiDialog is { IsLoaded: true }, "native save consent");
            var dialog = _visibleAiDialog!;
            if (dialog.DefaultButton != ContentDialogButton.Close || dialog.Content is not ScrollViewer
                { Content: TextBlock block } || !block.Text.Contains(request.SourceRoot) || !block.Text.Contains(request.TargetRoot))
                throw new Exception("Save consent lacks target or safe default");
            await ClickDialogAsync(dialog, allow);
            if (await approval != allow) throw new Exception("Unexpected save consent");
            await Until(() => _visibleAiDialog == null && !_managedActionBusy, "save consent " + allow);
        }
        await CheckModsAsync(turn.Token);
        await CheckProfileAsync(turn.Token);
        _turnCts = null;
    }

    private async Task CheckEvidenceAsync()
    {
        await CheckLocalOverviewAsync();
        using var turn = new CancellationTokenSource();
        _turnCts = turn;
        _turnDrawerGeneration = _animationGeneration;
        await CheckProfileAsync(turn.Token);
        var inspected = await RequestSettingVerificationAsync("inspect_effective_settings", new(), turn.Token);
        var options = JsonNode.Parse(inspected.Item2)?["data"]?["options"] as JsonArray;
        if (!inspected.Item1 || options?.Any(x => (string?)x?["key"] == "perfOverlay" &&
            (string?)x?["readBack"] == "true") != true) throw new Exception("Current profile value missing");
        var retest = await RequestSettingVerificationAsync("verify_setting_effect", new(), turn.Token);
        var data = JsonNode.Parse(retest.Item2)?["data"];
        if (!retest.Item1 || (bool?)data?["matchesSavedValue"] != true ||
            (string?)data["runtimeEffect"] != "unconfirmed" || (bool?)data["fixConfirmed"] != false ||
            data["retest"] != null) throw new Exception("Unverified retest presented as a confirmed result");
        Program.Record("PASS confirmed value read from disk without a gameplay claim");
        var wrong = await RequestSettingVerificationAsync("verify_setting_effect", new() { ["version"] = "2" }, turn.Token);
        if (wrong.Item1 || !wrong.Item2.Contains("target_mismatch")) throw new Exception("Wrong build accepted");
        Program.Record("PASS other build excluded");
        _turnCts = null;
        LauncherAiSettingsStore.Save(_settings with { AllowLauncherTools = false });
        await Until(() => !_settings.AllowLauncherTools, "tool permission revoked");
        var request = ShowIssueDraftAsync("Offline evidence test");
        await Until(() => _visibleAiDialog is { IsLoaded: true }, "issue dialog after revocation");
        var dialog = _visibleAiDialog!;
        var controls = ((StackPanel)((ScrollViewer)dialog.Content).Content).Children;
        await Until(() => controls.OfType<TextBox>().All(t => !t.IsReadOnly), "manual draft after revocation");
        if (controls.OfType<CheckBox>().Single().IsEnabled ||
            controls.OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "AiIssueRedraftWithEvidence" && b.IsEnabled))
            throw new Exception("Disabled local evidence can still be requested");
        await ClickDialogAsync(dialog, false);
        await request;
        Program.Record("PASS no local evidence option after revocation");
    }

    private async Task CheckLocalOverviewAsync()
    {
        // A legacy document would be migrated by a normal load. Reading an AI overview
        // must neither persist that migration nor publish an unrelated draft.
        const string legacy = """{"ui":{"selectedRepo":"disk/repo"},"updates":{"independentMode":false}}""";
        var path = LauncherPaths.SettingsFile;
        var live = _windowSettings.Current;
        string previous = live.Ui.SelectedRepo;
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            live.Ui.SelectedRepo = "draft/repo";
            File.WriteAllText(path, legacy);
            var overview = await BuildLocalOverviewAsync(shaders: false, CancellationToken.None);
            if (!overview.Contains("disk/repo") || overview.Contains("draft/repo") || File.ReadAllText(path) != legacy ||
                !ReferenceEquals(_windowSettings.Current, live) || live.Ui.SelectedRepo != "draft/repo")
                throw new Exception("Local overview changed settings or exposed an unpublished draft");
            Program.Record("PASS local overview reads disk without migration or draft leakage");
        }
        finally
        {
            live.Ui.SelectedRepo = previous;
            if (original is null) File.Delete(path);
            else File.WriteAllBytes(path, original);
        }
    }

    private async Task CheckProfileAsync(CancellationToken ct)
    {
        const string repo = "skuza-oss/vodka";
        var dir = Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, "ports", "vodka")).FullName;
        File.WriteAllText(Path.Combine(dir, "vodka.exe"), "fixture only");
        var settings = _windowSettings.Current;
        settings.Ui.SelectedRepo = repo;
        settings.Ui.SelectedVersion = "1";
        settings.MarkInstalled(new InstalledPort { Repo = repo, Version = "1", PortDir = dir, Exe = "vodka.exe" });
        if (!LauncherSettingsStore.Save(settings)) throw new Exception("Fixture settings");
        var initial = File.ReadAllBytes(LauncherPaths.SettingsFile);
        foreach (bool allow in new[] { false, true })
        {
            var result = RequestDeepSettingsAsync(new() { ["kind"] = "fps_display", ["value"] = "on" }, ct);
            await Until(() => _visibleAiDialog is { IsLoaded: true } || result.IsCompleted, "FPS display request");
            if (result.IsCompleted) throw new Exception("Unexpected profile response " + (await result).Item2);
            var dialog = _visibleAiDialog!;
            if (dialog.DefaultButton != ContentDialogButton.Close || dialog.Content is not ScrollViewer
                { Content: TextBlock block } || !block.Text.Contains(repo) || !block.Text.Contains("perfOverlay"))
                throw new Exception("Missing profile change information");
            await ClickDialogAsync(dialog, allow);
            var (ok, payload, _) = await result;
            if (ok != allow || !payload.Contains(allow ? "saved" : "cancelled")) throw new Exception("Profile " + payload);
            if (allow)
            {
                var data = JsonNode.Parse(payload)?["data"];
                if ((string?)data?["readBack"] != "true" || (bool?)data["receiptSaved"] != true ||
                    (string?)data["storageScope"] != "repository" || (bool?)data["fixConfirmed"] != false)
                    throw new Exception("Saved change requires a verified readback and a separate retest");
            }
            if (!allow && !initial.SequenceEqual(File.ReadAllBytes(LauncherPaths.SettingsFile)))
                throw new Exception("Cancelled profile change modified settings");
            if (allow && (!initial.SequenceEqual(File.ReadAllBytes(LauncherSettingsPaths.Backup("settings.json"))) ||
                !LauncherSettingsStore.Load(persistMigration: false).PortProfileValuesFor(repo).TryGetValue("perfOverlay", out var value) ||
                value != "true")) throw new Exception("Profile save or backup");
            Program.Record("PASS profile change " + allow);
        }
    }

    internal static async Task ClickDialogAsync(ContentDialog dialog, bool allow)
    {
        string name = allow ? "PrimaryButton" : "CloseButton";
        await Until(() => FindButton(dialog, name) is { IsEnabled: true }, name + " available");
        Press(FindButton(dialog, name)!);
    }

    private async Task CheckModsAsync(CancellationToken ct)
    {
        var oldLauncher = Path.Combine(Program.Root, "旧启动器");
        var folder = Directory.CreateDirectory(Path.Combine(oldLauncher, "mods")).FullName;
        var nestedFolder = Directory.CreateDirectory(Path.Combine(oldLauncher, "larp", "mods")).FullName;
        var source = Path.Combine(folder, "example.dll");
        var rootMod = Path.Combine(oldLauncher, "root.dll");
        var nestedMod = Path.Combine(nestedFolder, "only.dll");
        var build = Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, "ports", "larp")).FullName;
        var destination = Path.Combine(build, "mods", "example.dll");
        File.WriteAllText(source, "fixture only");
        File.WriteAllText(rootMod, "root fixture");
        File.WriteAllText(nestedMod, "nested fixture");
        File.WriteAllText(Path.Combine(build, "test.exe"), "fixture only");
        File.WriteAllText(LauncherInstalledBuilds.StoreFile, JsonSerializer.Serialize(new[] {
            new InstalledBuild { Repo = "test/larp", Version = "1", BuildId = "abc", Directory = build, FileName = "test.exe" }
        }));
        foreach (bool allow in new[] { false, true })
        {
            var result = RequestLocalModAsync("scan_local_mods",
                new() { ["path"] = oldLauncher, ["targetRepo"] = "test/larp" }, ct);
            await Until(() => _visibleAiDialog is { IsLoaded: true } || result.IsCompleted, "old launcher consent");
            if (result.IsCompleted) throw new Exception("Old launcher scan completed before consent");
            var consent = _visibleAiDialog!;
            if (consent.DefaultButton != ContentDialogButton.Close || consent.Content is not ScrollViewer
                { Content: TextBlock detail } || !detail.Text.Contains(oldLauncher) || !detail.Text.Contains("test/larp"))
                throw new Exception("Missing old launcher consent information");
            await Until(() => FindButton(consent, "SecondaryButton") is { IsEnabled: true }, "find mods available");
            Press(FindButton(consent, "SecondaryButton")!);

            await Until(() => (_visibleAiDialog is { IsLoaded: true } next && next != consent) ||
                result.IsCompleted, "nested mod directory selection");
            if (result.IsCompleted) throw new Exception("Old launcher scan completed before directory selection");
            var selection = _visibleAiDialog!;
            if (selection.Content is not ScrollViewer { Content: StackPanel choices })
                throw new Exception("Missing nested mod directory choices");
            var picker = choices.Children.OfType<ComboBox>().Single();
            if (picker.ItemsSource is not string[] paths || !paths.Contains(folder) ||
                !paths.Contains(nestedFolder) || picker.SelectedIndex != -1 ||
                selection.IsPrimaryButtonEnabled)
                throw new Exception("Unexpected nested mod directory choices");
            if (allow)
            {
                picker.SelectedIndex = Array.IndexOf(paths, nestedFolder);
                await Until(() => selection.IsPrimaryButtonEnabled, "selected mod directory can be confirmed");
            }
            await ClickDialogAsync(selection, allow);
            var (ok, payload, _) = await result;
            var parsed = JsonNode.Parse(payload)!.AsObject();
            if (ok != allow || parsed.ToJsonString().Contains(JsonSerializer.Serialize(oldLauncher)[1..^1],
                StringComparison.OrdinalIgnoreCase) ||
                payload.Contains("root.dll") || payload.Contains("example.dll"))
                throw new Exception("Unexpected nested mod scan response");
            if (allow)
            {
                if (parsed["scanId"] is null || parsed["items"] is not JsonArray { Count: 1 } items ||
                    items[0]?["name"]?.GetValue<string>() != "only.dll")
                    throw new Exception("Nested mod scan did not return the selected directory's only DLL");
            }
            else if (parsed["error"]?.ToString() != "cancelled" || parsed["scanId"] is not null ||
                parsed["items"] is not null || _modPreview is not null)
                throw new Exception("Cancelling directory selection produced a mod scan");
            if (Directory.Exists(Path.Combine(build, "mods")) ||
                File.ReadAllText(source) != "fixture only" || File.ReadAllText(rootMod) != "root fixture" ||
                File.ReadAllText(nestedMod) != "nested fixture")
                throw new Exception("Nested mod preview modified the fixture");
            Program.Record("PASS nested Mod directory selection " + allow);
        }

        async Task<JsonObject> RunAction(string tool, JsonObject args, bool allow)
        {
            var result = RequestLocalModAsync(tool, args, ct);
            await Until(() => _visibleAiDialog is { IsLoaded: true } || result.IsCompleted, tool + " started");
            if (result.IsCompleted) throw new Exception(tool + " unexpected early result " + (await result).Item2);
            var dialog = _visibleAiDialog!;
            if (dialog.DefaultButton != ContentDialogButton.Close || dialog.Content is not ScrollViewer
                { Content: TextBlock block } || !block.Text.Contains(folder) || !block.Text.Contains("test/larp") ||
                (tool == "import_local_mods" && (!block.Text.Contains("SHA256") || !block.Text.Contains(build))))
                throw new Exception("Missing mod consent information");
            await ClickDialogAsync(dialog, allow);
            var (ok, payload, _) = await result;
            var parsed = JsonNode.Parse(payload)!.AsObject();
            if (allow != ok || (!allow && parsed["error"]?.ToString() != "cancelled") || payload.Contains(Program.Root))
                throw new Exception("Mod response mismatch " + parsed["error"]);
            return parsed;
        }
        foreach (bool allow in new[] { false, true })
        {
            var scan = await RunAction("scan_local_mods", new() { ["path"] = folder, ["targetRepo"] = "test/larp" }, true);
            if (File.Exists(destination)) throw new Exception("Preview modified target");
            var args = new JsonObject { ["scanId"] = scan["scanId"]!.ToString(),
                ["itemIds"] = new JsonArray(scan["items"]![0]!["itemId"]!.ToString()) };
            var outcome = await RunAction("import_local_mods", args, allow);
            var receipt = new AiImportReceipt();
            receipt.Observe("import_local_mods", allow, outcome.ToJsonString());
            var registered = LauncherWorkshopRegistry.Default().Load()
                .Where(r => r.TargetRepo == "test/larp" && r.TargetVersion == "1").ToArray();
            if (receipt.Mods != allow || (allow ? registered is not [{ Enabled: true }] : registered.Length != 0))
                throw new Exception("Mod receipt or fresh registry readback mismatch");
            Program.Record("PASS Mod receipt and registry readback " + allow);
            if (File.ReadAllText(source) != "fixture only" || File.Exists(destination) != allow ||
                (allow && File.ReadAllText(destination) != "fixture only")) throw new Exception("Mod file mismatch");
            var retry = await RequestLocalModAsync("import_local_mods", args, ct);
            if (retry.Item1 || !retry.Item2.Contains("scan_required")) throw new Exception("Replayed consent");
            Program.Record("PASS Mod import " + allow + " and replay rejected");
        }
    }
}
