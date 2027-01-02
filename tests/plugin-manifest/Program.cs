using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherVI.PluginManifestChecks;

/// <summary>
/// 插件清单与契约门禁的回归检查。
///
/// 只覆盖纯逻辑：清单能不能加载、为什么不能。真正"坏插件不影响启动"的执行路径在
/// LauncherPluginHost（依赖 WinUI，无法在控制台里跑），但那条路径的每个拒绝点都先经过
/// 这里的判定 —— 判定错了，启动器就会去加载一个本该被拒的插件。
/// </summary>
internal static class Program
{
    private static int _pass;
    private static int _fail;

    private static void Check(string name, bool condition, string? detail = null)
    {
        if (condition)
        {
            _pass++;
            Console.WriteLine($"PASS  {name}");
            return;
        }
        _fail++;
        Console.WriteLine($"FAIL  {name}{(detail is null ? "" : $"  ({detail})")}");
    }

    private static int Main(string[] args)
    {
        if (args is ["--startup-policy"])
        {
            StartupPolicyChecks();
            DeclarativePluginIsLoadable();
            DanmakuManifestSettingsAreRenderable();
            HotReplaceChecks();
            Console.WriteLine($"{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }
        if (args is ["--launch-contract"])
        {
            FutureContractIsRejected();
            CapabilitiesAreClassified();
            HandoffChecks().GetAwaiter().GetResult();
            Console.WriteLine($"{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }
        if (args is ["--danmaku-migration", string archive, string temporaryRoot])
        {
            DanmakuMigrationChecks.Run(archive, temporaryRoot, (name, ok) => Check(name, ok));
            Console.WriteLine($"{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }
        GoodManifestLoads();
        MissingFieldsAreRejected();
        FutureContractIsRejected();
        JsonRoundTrip();
        MalformedJsonDoesNotThrow();
        DefaultOffIsOptIn();
        SettingsSectionIsOptional();
        SettingsFieldsAreTolerant();
        SettingsLabelsFollowLanguage();
        SettingsDefaultsAreStrings();
        DanmakuManifestSettingsAreRenderable();
        ModsRoundTrip();
        CapabilitiesAreClassified();
        CapabilityPolicyChecks();
        CapabilitySessionAndWriteChecks();
        TonesMapToPaletteKeys();
        DeclarativePluginIsLoadable();
        ContractV10Checks();
        HandoffChecks().GetAwaiter().GetResult();
        AvatarSourceChecks().GetAwaiter().GetResult();
        ModCacheAndMatrixChecks();
        HotReplaceChecks();

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? $"ALL PASS  ({_pass})" : $"FAILED: {_fail} / {_pass + _fail}");
        return _fail == 0 ? 0 : 1;
    }

    private sealed class Observer(Func<CancellationToken, Task<bool>> release) : ILaunchHandoffObserver
    {
        public Task<bool> PrepareForGameLaunchAsync(CancellationToken cancellation) => release(cancellation);
        public void OnGameLaunching(LaunchSessionInfo session) { }
        public void OnGameStarted(LaunchSessionInfo session) { }
        public void OnGameExited(GameExitInfo session) { }
    }

    private static void StartupPolicyChecks()
    {
        var code = new PluginManifest { Id = "example", EntryAssembly = "example.dll", EntryType = "Example.Plugin" };
        var widget = new PluginManifest { Id = "widget", Widgets = [new DeclarativeWidget { Id = "clock" }] };
        var consent = Directory.CreateTempSubdirectory("plugin-consent-");
        try
        {
            string dir = consent.FullName;
            string identity = new('A', 64);
            var early = new PluginStartupPolicy.Compatibility(dir);
            var writer = new PluginStartupPolicy.Compatibility(dir);
            Check("新授权只写入下次启动", writer.Set(identity, true) && !writer.Allowed(identity));
            Check("旧会话首次热加载拒绝其他会话刚授予的身份", !early.Allowed(identity));
            var restarted = new PluginStartupPolicy.Compatibility(dir);
            Check("重启授权仅适用原身份", restarted.Allowed(identity) && !restarted.Allowed(new string('B', 64)));
            Check("撤销重授仍需重启", writer.Set(identity, false) && writer.Set(identity, true) &&
                !restarted.Allowed(identity));
            var normal = new PluginStartupPolicy.Session(false, false);
            var forced = new PluginStartupPolicy.Session(true, false);
            var failed = new PluginStartupPolicy.Session(false, true);
            Check("普通模式允许进入隔离加载流程", normal.AllowsEntry(code) && normal.AllowsEntry(widget));
            Check("显式纯声明模式禁止 DLL", !forced.AllowsEntry(code) && forced.AllowsEntry(widget));
            Check("偏好读取失败禁止 DLL", !failed.AllowsEntry(code) && failed.AllowsEntry(widget));
            Check("不完整入口不能当作声明式组件", !forced.AllowsEntry(new PluginManifest { Id = "bad", EntryType = "Entry" }));
            Check("禁用列表漏项不能抹掉显式关闭", PluginStartupPolicy.ShouldDisable(
                code, "example", false, false, false, false, false));
            Check("普通插件保留禁用列表和首次禁用规则", PluginStartupPolicy.ShouldDisable(
                code, "example", false, false, true, true, false) && PluginStartupPolicy.ShouldDisable(
                code, "example", false, true, false, null, false));
            var danmaku = new PluginManifest
            {
                Id = PluginStartupPolicy.DanmakuId, Name = "原生弹幕", Version = "1.2.0",
                EntryAssembly = "LauncherV.Danmaku.dll", EntryType = "LauncherV.Danmaku.DanmakuPlugin",
                Overlay = true, DefaultEnabled = true
            };
            Check("内置原生弹幕保留默认启用并尊重显式关闭",
                !PluginStartupPolicy.ShouldDisable(danmaku, PluginStartupPolicy.DanmakuId, true, true, true, null, false) &&
                PluginStartupPolicy.ShouldDisable(danmaku, PluginStartupPolicy.DanmakuId, true, false, false, false, false) &&
                PluginStartupPolicy.ShouldDisable(danmaku, PluginStartupPolicy.DanmakuId, true, false, false, null, true));

            string disabled = Path.Combine(dir, "plugins-disabled.json");
            List<string>? ReadList() => PluginStartupPolicy.ReadSettings<List<string>>(disabled, JsonSerializerOptions.Default);
            Check("首次运行没有禁用列表", ReadList() is null);
            File.WriteAllText(disabled, "[\"example\"]");
            Check("读取正常禁用列表", ReadList() is ["example"]);
            File.WriteAllText(disabled, "null");
            bool malformed = false;
            try { ReadList(); }
            catch (JsonException) { malformed = true; }
            Check("损坏的禁用列表不能当作首轮扫描", malformed);
            File.Delete(disabled);
            Directory.CreateDirectory(disabled);
            bool denied = false;
            try { ReadList(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { denied = true; }
            Check("无法读取禁用列表不能误判为文件缺失", denied);
        }
        finally { consent.Delete(true); }
    }

    private static async Task HandoffChecks()
    {
        StartupPolicyChecks();
        var handoff = new PluginLaunchHandoff();
        var ready = new Observer(_ => Task.FromResult(true));
        Check("交接成功", await handoff.ReleaseAsync([ready]));
        Check("任一插件失败就不报告交接成功", !await handoff.ReleaseAsync(
            [ready, new Observer(_ => Task.FromResult(false))]));
        Check("交接异常隔离", !await handoff.ReleaseAsync(
            [new Observer(_ => throw new InvalidOperationException())]));
        using (var cancel = new CancellationTokenSource())
        {
            var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            var slow = new Observer(token =>
            {
                Interlocked.Increment(ref calls);
                token.Register(() =>
                {
                    cancelling.TrySetResult();
                    resume.Task.GetAwaiter().GetResult();
                });
                joined.TrySetResult();
                return resume.Task;
            });
            try
            {
                var pending = handoff.ReleaseAsync([slow], 30000, cancel.Token);
                await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancel.Cancel();
                try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); Check("停止后仍交接成功", false); }
                catch (OperationCanceledException ex) { Check("停止交接保留调用方令牌", ex.CancellationToken == cancel.Token); }
                await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check("阻塞取消期间独立插件仍可交接", await handoff.ReleaseAsync([ready]));
                Check("阻塞插件不会重入", !await handoff.ReleaseAsync([slow]) && calls == 1);
                try { await handoff.ReleaseAsync([ready], cancellation: cancel.Token); Check("预取消未生效", false); }
                catch (OperationCanceledException) { Check("预取消终止交接", true); }
            }
            finally { resume.TrySetResult(true); }
        }
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stuckCalls = 0, healthyCalls = 0;
        var stuck = new Observer(_ =>
        {
            Interlocked.Increment(ref stuckCalls);
            entered.TrySetResult();
            return blocked.Task;
        });
        var healthy = new Observer(_ => { Interlocked.Increment(ref healthyCalls); return Task.FromResult(true); });
        try
        {
            var first = handoff.ReleaseAsync([stuck, healthy], 500);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check("忽略取消的插件不会阻塞启动", !await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Check("重试跳过未结束的插件，不阻止其他插件交接",
                !await handoff.ReleaseAsync([healthy, stuck]) && healthyCalls == 2 && stuckCalls == 1);
        }
        finally { blocked.TrySetResult(true); }

        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostile = new Observer(token =>
        {
            token.Register(() =>
            {
                callback.TrySetResult();
                unblock.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException();
            });
            return unblock.Task;
        });
        try
        {
            var peerCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var peer = new Observer(token =>
            {
                token.Register(() => peerCanceled.TrySetResult(true));
                return peerCanceled.Task;
            });
            var response = handoff.ReleaseAsync([peer, hostile], 500);
            await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check("阻塞取消回调不影响其他插件收到取消", await peerCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Check("取消回调阻塞时交接仍按时结束", !await response.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { unblock.TrySetResult(true); }
    }

    private static void GoodManifestLoads()
    {
        var manifest = new PluginManifest
        {
            Id = "com.example.clock",
            Name = "Clock",
            EntryAssembly = "Example.dll",
            EntryType = "Example.ClockPlugin",
        };
        Check("完整清单可加载", manifest.IsLoadable(out string reason), reason);
        Check("完整清单无拒绝原因", reason.Length == 0, reason);
    }

    private static void MissingFieldsAreRejected()
    {
        var noId = new PluginManifest { EntryAssembly = "a.dll", EntryType = "A.B" };
        Check("缺少 id 被拒", !noId.IsLoadable(out string r1), r1);
        Check("缺 id 的原因可读", r1.Length > 0, r1);

        var noAssembly = new PluginManifest { Id = "com.example.a", EntryType = "A.B" };
        Check("缺少入口程序集被拒", !noAssembly.IsLoadable(out string r2), r2);

        var noType = new PluginManifest { Id = "com.example.a", EntryAssembly = "a.dll" };
        Check("缺少入口类型被拒", !noType.IsLoadable(out string r3), r3);

        var blank = new PluginManifest { Id = "   ", EntryAssembly = "a.dll", EntryType = "A.B" };
        Check("空白 id 被拒", !blank.IsLoadable(out string r4), r4);
    }

    private static void FutureContractIsRejected()
    {
        var future = new PluginManifest
        {
            Id = "com.example.future",
            EntryAssembly = "f.dll",
            EntryType = "F.Plugin",
            ContractVersion = PluginContract.Version + 1,
        };
        Check("更高契约版本被拒", !future.IsLoadable(out string reason), reason);

        var current = new PluginManifest
        {
            Id = "com.example.current",
            EntryAssembly = "c.dll",
            EntryType = "C.Plugin",
            ContractVersion = PluginContract.Version,
        };
        Check("当前契约版本可加载", current.IsLoadable(out string ok), ok);

        var older = new PluginManifest
        {
            Id = "com.example.older",
            EntryAssembly = "o.dll",
            EntryType = "O.Plugin",
            ContractVersion = 0,
        };
        Check("更低契约版本可加载（向后兼容）", older.IsLoadable(out string ok2), ok2);
    }

    private static void JsonRoundTrip()
    {
        const string json = """
        {
          "id": "com.test.roundtrip",
          "name": "往返",
          "version": "2.1.0",
          "author": "someone",
          "description": "desc",
          "contractVersion": 1,
          "entryAssembly": "Rt.dll",
          "entryType": "Rt.Plugin"
        }
        """;

        PluginManifest? manifest = null;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException error)
        {
            Check("合法 plugin.json 可解析", false, error.Message);
            return;
        }

        Check("合法 plugin.json 可解析", manifest is not null);
        Check("id 正确", manifest?.Id == "com.test.roundtrip", manifest?.Id);
        Check("entryAssembly 正确", manifest?.EntryAssembly == "Rt.dll", manifest?.EntryAssembly);
        if (manifest is null)
        {
            Check("可加载", false, "manifest 为 null");
            return;
        }
        Check("可加载", manifest.IsLoadable(out string reason), reason);
    }

    /// <summary>Session binding, non-inherited extra capabilities, and actual restart protection.</summary>
    private static void CapabilitySessionAndWriteChecks()
    {
        static PluginManifest M(string id, params string[] capabilities) => new()
        {
            Id = id,
            EntryAssembly = "x.dll",
            EntryType = "X.Plugin",
            Capabilities = [.. capabilities],
        };

        var allOn = new CapabilityGrants(true, true, true);
        var a = M("com.test.session.a", PluginCapabilities.ModsLaunch, PluginCapabilities.ThemeOverride, PluginCapabilities.StorageWrite);
        var b = M("com.test.session.b", PluginCapabilities.ModsLaunch, PluginCapabilities.ThemeOverride, PluginCapabilities.StorageWrite);
        const string identity1 = "session-identity-v1";
        const string identity2 = "session-identity-v2";
        const string identityB = "session-identity-b";
        var state = new PluginCapabilityPolicyState();
        state.Migrate();
        state.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity1);

        var grown = M(a.Id, PluginCapabilities.ModsLaunch, PluginCapabilities.ThemeOverride, PluginCapabilities.StorageWrite);
        Check("同身份新增能力不自动继承", !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ThemeOverride, allOn, state, identity1, out _) &&
              !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.StorageWrite, allOn, state, identity1, out _));
        state.SetGrant(a.Id, PluginCapabilities.ThemeOverride, true, identity1);
        Check("只授予本次新增能力，另一新增能力仍拒绝",
            PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ModsLaunch, allOn, state, identity1, out _) &&
            PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ThemeOverride, allOn, state, identity1, out _) &&
            !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.StorageWrite, allOn, state, identity1, out _));

        state.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity2);
        Check("换身份后只授予本次能力，不继承旧身份能力",
            PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ModsLaunch, allOn, state, identity2, out _) &&
            !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ThemeOverride, allOn, state, identity2, out _) &&
            !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.StorageWrite, allOn, state, identity2, out _));
        Check("换身份后旧身份不能继续用旧授权", !PluginCapabilityPolicy.Decide(grown, PluginCapabilities.ModsLaunch, allOn, state, identity1, out _) &&
              state.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identity1) == PluginCapabilityConsentState.IdentityMismatch);

        var shrink = new PluginCapabilityPolicyState();
        shrink.Migrate();
        shrink.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity1);
        shrink.SetGrant(a.Id, PluginCapabilities.StorageWrite, true, identity1);
        shrink.SetGrant(b.Id, PluginCapabilities.ModsLaunch, true, identityB);
        Check("清单收缩移除未声明能力授权",
            shrink.PruneUndeclaredCapabilities(a.Id, identity1, [PluginCapabilities.ModsLaunch]));
        var reAdded = M(a.Id, PluginCapabilities.ModsLaunch, PluginCapabilities.StorageWrite);
        Check("被移除能力重新声明后不复活",
            !PluginCapabilityPolicy.Decide(reAdded, PluginCapabilities.StorageWrite, allOn, shrink, identity1, out _) &&
            shrink.GetConsentState(a.Id, PluginCapabilities.StorageWrite, identity1) == PluginCapabilityConsentState.Unset);
        Check("收缩不删除仍声明能力", PluginCapabilityPolicy.Decide(reAdded, PluginCapabilities.ModsLaunch, allOn, shrink, identity1, out _));
        Check("收缩不影响其他插件", PluginCapabilityPolicy.Decide(b, PluginCapabilities.ModsLaunch, allOn, shrink, identityB, out _));
        Check("身份失配不误删旧身份记录",
            !shrink.PruneUndeclaredCapabilities(a.Id, identity2, [PluginCapabilities.ModsLaunch]) &&
            shrink.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identity1) == PluginCapabilityConsentState.Granted);

        var missingIdentity = new PluginCapabilityPolicyState();
        missingIdentity.Migrate();
        Check("空身份不授予受控能力",
            !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, missingIdentity, "", out string noIdentity) &&
            noIdentity.Contains("尚未获得", StringComparison.Ordinal));
        missingIdentity.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity1);
        Check("空当前身份不借用已有授权",
            !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, missingIdentity, "", out string emptyIdentity) &&
            emptyIdentity.Contains("身份证据", StringComparison.Ordinal));

        var sessions = new PluginCapabilitySessionRegistry();
        object first = new(), second = new();
        sessions.Activate(first, identity1);
        Check("会话激活只接受本身份", sessions.IsActive(first, identity1) && !sessions.IsActive(first, identity2));
        sessions.Activate(second, identity1);
        Check("同身份重载后旧会话失效", !sessions.IsActive(first, identity1) && sessions.IsActive(second, identity1));
        sessions.Deactivate(second);
        Check("停用后新会话同样失效", !sessions.IsActive(second, identity1));
        object noIdentitySession = new();
        sessions.Activate(noIdentitySession, "");
        Check("缺身份会话不能授权受控能力",
            sessions.IsActive(noIdentitySession, "") &&
            !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, missingIdentity, "", out _));

        string root = Path.Combine(Path.GetTempPath(), "plugin-policy-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Main write blocked, fail-closed marker writable: restart is actually protected.
            string protectedPath = Path.Combine(root, "protected.json");
            string protectedMarker = Path.Combine(root, "protected.fail-closed");
            var protectedStore = new PluginCapabilityPolicyStore(protectedPath, protectedMarker);
            protectedStore.Load();
            Check("保护夹具迁移成功", protectedStore.Migrate());
            Check("基线授权写入为 Saved",
                protectedStore.SetGrantWithResult(a.Id, PluginCapabilities.ModsLaunch, true, identity1).Protection ==
                PluginCapabilityWriteProtection.Saved);
            using (var hold = new FileStream(protectedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = protectedStore.SetGrantWithResult(a.Id, PluginCapabilities.ModsLaunch, false, identity1);
                Check("主文件失败但标记成功返回 FailClosedPersisted",
                    !result.Saved && result.RestartProtected &&
                    result.Protection == PluginCapabilityWriteProtection.FailClosedPersisted);
                Check("标记保护下本次撤销立即生效",
                    !protectedStore.Decide(grown, PluginCapabilities.ModsLaunch, allOn, identity1, out _) &&
                    protectedStore.FailClosedOnLoad);
            }
            var protectedReload = new PluginCapabilityPolicyStore(protectedPath, protectedMarker);
            protectedReload.Load();
            Check("标记保护下重启不复活", protectedReload.FailClosedOnLoad &&
                  !protectedReload.Decide(grown, PluginCapabilities.ModsLaunch, allOn, identity1, out _));

            // Both the main write and marker write fail: revocation is memory-only.
            string unprotectedPath = Path.Combine(root, "unprotected.json");
            string blockedParent = Path.Combine(root, "blocked-parent");
            File.WriteAllText(blockedParent, "fixture");
            string unprotectedMarker = Path.Combine(blockedParent, "unprotected.fail-closed");
            var unprotectedStore = new PluginCapabilityPolicyStore(unprotectedPath, unprotectedMarker);
            unprotectedStore.Load();
            Check("无保护夹具迁移成功", unprotectedStore.Migrate());
            Check("无保护夹具基线授权成功", unprotectedStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity1));
            using (var hold = new FileStream(unprotectedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = unprotectedStore.SetGrantWithResult(a.Id, PluginCapabilities.ModsLaunch, false, identity1);
                Check("主文件与标记都失败返回 Unprotected",
                    !result.Saved && !result.RestartProtected &&
                    result.Protection == PluginCapabilityWriteProtection.Unprotected);
                Check("无保护时撤销只在当前内存生效",
                    !unprotectedStore.Decide(grown, PluginCapabilities.ModsLaunch, allOn, identity1, out _) &&
                    !unprotectedStore.FailClosedOnLoad);
            }
            var resurrected = new PluginCapabilityPolicyStore(unprotectedPath, unprotectedMarker);
            resurrected.Load();
            Check("无重启保护时旧授权确实可能复活，不能声称安全",
                !resurrected.FailClosedOnLoad &&
                resurrected.Decide(grown, PluginCapabilities.ModsLaunch, allOn, identity1, out _));

            // Pruning dormant choices is persisted across restart.
            string prunePath = Path.Combine(root, "prune.json");
            string pruneMarker = Path.Combine(root, "prune.fail-closed");
            var pruneStore = new PluginCapabilityPolicyStore(prunePath, pruneMarker);
            pruneStore.Load();
            pruneStore.Migrate();
            Check("收缩夹具授权写入成功",
                pruneStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identity1) &&
                pruneStore.SetGrant(a.Id, PluginCapabilities.StorageWrite, true, identity1));
            Check("收缩授权持久化成功",
                pruneStore.PruneUndeclaredCapabilities(a.Id, identity1, [PluginCapabilities.ModsLaunch]).Saved);
            var pruneReload = new PluginCapabilityPolicyStore(prunePath, pruneMarker);
            pruneReload.Load();
            Check("重启后被移除能力不复活且仍声明能力保留",
                !pruneReload.Decide(grown, PluginCapabilities.StorageWrite, allOn, identity1, out _) &&
                pruneReload.GetConsentState(a.Id, PluginCapabilities.StorageWrite, identity1) == PluginCapabilityConsentState.Unset &&
                pruneReload.Decide(grown, PluginCapabilities.ModsLaunch, allOn, identity1, out _));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 契约 v2 的 mods 段：清单里能把 mod 描述清楚，设置页才能在插件关着的时候也列出它。
    /// </summary>
    private static void ModsRoundTrip()
    {
        const string json = """
        {
          "id": "com.test.mods",
          "name": "Mods",
          "contractVersion": 2,
          "entryAssembly": "M.dll",
          "entryType": "M.Plugin",
          "capabilities": ["theme.override", "mods.launch"],
          "mods": [
            {
              "id": "fastloader",
              "name": "Fast loader",
              "version": "1.2.0",
              "description": "shorter load screens",
              "repositoryId": "victory",
              "enabledByDefault": true
            }
          ]
        }
        """;

        PluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException error)
        {
            Check("带 mods 的清单可解析", false, error.Message);
            return;
        }

        Check("带 mods 的清单可解析", manifest is not null);
        if (manifest is null)
            return;

        Check("mods 数量正确", manifest.Mods.Count == 1, manifest.Mods.Count.ToString());
        Check("mod 字段正确", manifest.Mods[0].Id == "fastloader", manifest.Mods[0].Id);
        Check("mod 目标仓库正确", manifest.Mods[0].RepositoryId == "victory");
        Check("mod 默认启用", manifest.Mods[0].EnabledByDefault);
        Check("带 mods 的清单可加载", manifest.IsLoadable(out string reason), reason);
    }

    /// <summary>能力声明是"没写就等于拒绝"的判据，认错一个就会放行一个越权插件。</summary>
    /// <summary>
    /// tone 词表与画笔键在契约里只有一份：渲染器用它决定颜色，宿主只负责把契约键解析成画刷。
    /// 在这之前 tone 是隐式的、danger 指向了一个两边表里都没有的键。
    /// </summary>
    private static void TonesMapToPaletteKeys()
    {
        Check("tone 词表 6 项", UiNodeTones.All.Length == 6, UiNodeTones.All.Length.ToString());
        foreach (string tone in UiNodeTones.All)
        {
            string key = UiNodeTones.PaletteKey(tone);
            Check($"tone {tone} 映射到契约画笔键", ThemeBrushKeys.All.Contains(key), key);
        }
        Check("未知 tone 回落到文本色", UiNodeTones.PaletteKey("bogus") == ThemeBrushKeys.Text);
        Check("空 tone 回落到文本色", UiNodeTones.PaletteKey(null) == ThemeBrushKeys.Text);
        Check("Danger 在画笔键表里", ThemeBrushKeys.All.Contains(ThemeBrushKeys.Danger));
        Check("画笔键表 9 项", ThemeBrushKeys.All.Length == 9, ThemeBrushKeys.All.Length.ToString());
    }

    private static void CapabilitiesAreClassified()
    {
        var manifest = new PluginManifest
        {
            Id = "com.test.caps",
            EntryAssembly = "C.dll",
            EntryType = "C.Plugin",
            Capabilities = ["mods.launch", "net:https://example.com", "made.up"],
        };

        Check("声明过的能力可查到", manifest.HasCapability(PluginCapabilities.ModsLaunch));
        Check("能力名不区分大小写", manifest.HasCapability("MODS.LAUNCH"));
        Check("未声明的能力被拒", !manifest.HasCapability(PluginCapabilities.ThemeOverride));

        var unknown = manifest.UnknownCapabilities();
        Check("未知能力被识别出来", unknown.Count == 1 && unknown[0] == "made.up",
            string.Join(",", unknown));
        Check("网络能力前缀被认作已知", PluginCapabilities.IsKnown("net:https://example.com"));
        Check("契约版本为 11", PluginContract.Version == 11, PluginContract.Version.ToString());
        Check("v11 可选逐进程观察", PluginContract.History.Any(entry => entry.Version == 11
            && entry.Added.Contains(nameof(IGameProcessObserver))));

        // 版本历史是单一真相：只 bump Version 不写 History 的改动必须在这里失败。
        Check("契约版本历史非空", PluginContract.History.Length > 0);
        Check("契约版本历史递增",
            PluginContract.History.Zip(PluginContract.History.Skip(1))
                .All(pair => pair.First.Version < pair.Second.Version));
        Check("v10 记录参数化命令与扩展服务",
            PluginContract.History.Any(entry => entry.Version == 10
                && entry.Added.Contains("ICommandProviderV10")
                && entry.Added.Contains("IModBridgeService")
                && entry.Added.Contains("IPluginDialogService")));
        Check("v9 注册通知服务", PluginContract.History.Any(entry => entry.Version == 9 && entry.Added.Contains("IPluginNotifications")));
        Check("v8 引入了核心接口",
            PluginContract.History.Any(entry => entry.Version == 8 && entry.Added.Contains("IPluginHostV8")),
            "History 里应有 v8 的 IPluginHostV8 条目");
        Check("v7 引入了服务分发",
            PluginContract.History.Any(entry => entry.Version == 7 && entry.Added.Contains("Services")),
            "History 里应有 v7 的 Services 条目");
        Check("契约版本历史终点与 Version 一致",
            PluginContract.History[^1].Version == PluginContract.Version,
            $"history={PluginContract.History[^1].Version} version={PluginContract.Version}");
        Check("契约版本历史每条都有说明",
            PluginContract.History.All(entry => !string.IsNullOrWhiteSpace(entry.Added)));

        // 双向版本边界：太低 / 太高 / 自相矛盾都必须被拒。
        // 每个用例都带上入口信息，确保被拒的原因是版本而不是"清单缺入口"。
        PluginManifest Plumbing(int contractVersion, int minimumContractVersion) => new()
        {
            Id = "x",
            Name = "x",
            EntryAssembly = "x.dll",
            EntryType = "X.Plugin",
            ContractVersion = contractVersion,
            MinimumContractVersion = minimumContractVersion,
        };

        Check("旧版启动观察者仍能加载", Plumbing(4, 4).IsLoadable(out _) && Plumbing(10, 10).IsLoadable(out _));
        Check("逐进程插件声明最低 v11", Plumbing(11, 11).IsLoadable(out _));
        Check("契约版本过高被拒", !Plumbing(PluginContract.Version + 1, 0).IsLoadable(out _));
        Check("最低契约高于宿主被拒", !Plumbing(0, PluginContract.Version + 1).IsLoadable(out _));
        Check("清单自相矛盾被拒", !Plumbing(3, 5).IsLoadable(out _));
        Check("未声明 contractVersion 仍可加载",
            Plumbing(0, 0).IsLoadable(out string undeclaredReason), undeclaredReason);
        Check("contractVersion 缺省为 0（不再默认成宿主版本）", new PluginManifest().ContractVersion == 0);
        Check("未声明版本但声明了最低版本，仍按最低版本放行",
            Plumbing(0, PluginContract.Version).IsLoadable(out string minOnlyReason), minOnlyReason);
        // 能力判定单点化之后，「免费能力」与「绑定玩家开关」这两个语义必须可从契约读到：
        // 宿主侧 PluginCapabilityPolicy 只做组合，不再自己维护第二张表。
        Check("theme.read 是免费能力", PluginCapabilities.IsFree(PluginCapabilities.ThemeRead));
        Check("window.notify 是免费能力", PluginCapabilities.IsFree(PluginCapabilities.WindowNotify));
        Check("theme.override 不是免费能力", !PluginCapabilities.IsFree(PluginCapabilities.ThemeOverride));
        Check("mods.launch 绑定玩家开关", PluginCapabilities.PlayerSwitchFor(PluginCapabilities.ModsLaunch) is not null);
        Check("storage.write 绑定玩家开关", PluginCapabilities.PlayerSwitchFor(PluginCapabilities.StorageWrite) is not null);
        Check("theme.read 没有玩家开关", PluginCapabilities.PlayerSwitchFor(PluginCapabilities.ThemeRead) is null);
        Check("net: 能力没有玩家开关",
            PluginCapabilities.PlayerSwitchFor(PluginCapabilities.NetworkPrefix + "https://example.com") is null);

    }

    /// <summary>
    /// Per-plugin capability policy: explicit consent, read-only status, failed-grant
    /// rollback, revocation protection, failed-save restart, and concurrent writes.
    /// </summary>
    private static void CapabilityPolicyChecks()
    {
        static PluginManifest M(string id, params string[] capabilities) => new()
        {
            Id = id,
            EntryAssembly = "x.dll",
            EntryType = "X.Plugin",
            Capabilities = [.. capabilities],
        };

        var allOn = new CapabilityGrants(true, true, true);
        var a = M("com.test.policy.a", PluginCapabilities.ThemeOverride, PluginCapabilities.ModsLaunch, PluginCapabilities.StorageWrite);
        var b = M("com.test.policy.b", PluginCapabilities.ThemeOverride, PluginCapabilities.ModsLaunch, PluginCapabilities.StorageWrite);
        const string identityA = "identity-a-v1";
        const string identityA2 = "identity-a-v2";
        const string identityB = "identity-b";

        var legacy = new PluginCapabilityPolicyState();
        Check("未建立策略时不授予受控能力", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out _));
        Check("未建立策略时状态为 Unset 而非身份失配", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);
        legacy.Migrate();
        Check("迁移只建策略不自动授权已有插件", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out _));
        Check("迁移不自动授权新插件", !PluginCapabilityPolicy.Decide(b, PluginCapabilities.ModsLaunch, allOn, legacy, identityB, out _));
        Check("新插件状态为 Unset 而非身份失配", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);
        Check("缺失记录不以身份失配解释", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out string missingReason) &&
              missingReason.Contains("尚未获得", StringComparison.Ordinal) && !missingReason.Contains("不一致", StringComparison.Ordinal));

        legacy.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identityA);
        Check("迁移后显式授权可用", PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out _));
        Check("显式授权状态为 Granted", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Granted);
        Check("未授权能力状态为 Unset", legacy.GetConsentState(a.Id, PluginCapabilities.StorageWrite, identityA) == PluginCapabilityConsentState.Unset);

        var themeOff = new CapabilityGrants(false, true, true);
        Check("全局主题否决压过插件授权", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ThemeOverride, themeOff, legacy, identityA, out _));
        Check("全局主题否决不影响 Mod 决策", PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, themeOff, legacy, identityA, out _));

        legacy.SetGrant(a.Id, PluginCapabilities.ModsLaunch, false, identityA);
        Check("撤销 A 的 Mod 授权立即拒绝", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out _));
        Check("撤销状态为 Revoked", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Revoked);
        Check("撤销 A 不污染 B", !PluginCapabilityPolicy.Decide(b, PluginCapabilities.ModsLaunch, allOn, legacy, identityB, out _));

        Check("同 ID 不同身份返回 IdentityMismatch", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA2) == PluginCapabilityConsentState.IdentityMismatch);
        Check("同 ID 不同身份不继承授权", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA2, out _));
        legacy.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identityA2);
        Check("同 ID 新身份显式授权只对新身份生效", PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA2, out _));
        Check("同 ID 新身份授权状态为 Granted", legacy.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA2) == PluginCapabilityConsentState.Granted);
        Check("同 ID 替换后旧身份授权失效", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, legacy, identityA, out _));
        Check("同 ID 新身份不会带走旧匹配能力", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.StorageWrite, allOn, legacy, identityA2, out _));

        var unverified = new PluginCapabilityPolicyState();
        unverified.Migrate();
        unverified.Plugins[a.Id] = new PluginCapabilityRecord
        {
            Identity = string.Empty,
            Grants = { [PluginCapabilities.ModsLaunch] = true },
        };
        Check("缺少身份证据不推断为身份失配", unverified.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);
        Check("缺少身份证据不授予能力", !PluginCapabilityPolicy.Decide(a, PluginCapabilities.ModsLaunch, allOn, unverified, identityA, out string missingEvidence) &&
              missingEvidence.Contains("身份证据", StringComparison.Ordinal));

        var missingDeclaration = M("com.test.policy.b", PluginCapabilities.ModsLaunch, PluginCapabilities.StorageWrite);
        legacy.SetGrant(b.Id, PluginCapabilities.ThemeOverride, true, identityB);
        Check("未声明能力即使显式授权仍拒绝", !PluginCapabilityPolicy.Decide(missingDeclaration, PluginCapabilities.ThemeOverride, allOn, legacy, identityB, out _));
        Check("未知能力始终拒绝", !PluginCapabilityPolicy.Decide(missingDeclaration, "made.up", allOn, legacy, identityB, out _));
        Check("免费能力不受全局开关影响", PluginCapabilityPolicy.Decide(missingDeclaration, PluginCapabilities.ThemeRead, new CapabilityGrants(false, false, false), legacy, identityB, out _));

        var upgraded = M(a.Id, PluginCapabilities.ThemeOverride, PluginCapabilities.ModsLaunch, PluginCapabilities.StorageWrite);
        legacy.SetGrant(a.Id, PluginCapabilities.ThemeOverride, true, identityA2);
        Check("升级新增能力未授权仍拒绝", !PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.StorageWrite, allOn, legacy, identityA2, out _));
        Check("升级前已授权能力保留", PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.ThemeOverride, allOn, legacy, identityA2, out _));
        legacy.SetGrant(a.Id, PluginCapabilities.StorageWrite, true, identityA2);
        Check("显式授权后升级新增能力可用", PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.StorageWrite, allOn, legacy, identityA2, out _));
        legacy.SetGrant(a.Id, PluginCapabilities.StorageWrite, false, identityA2);
        Check("新增能力撤销立即拒绝", !PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.StorageWrite, allOn, legacy, identityA2, out _));

        var roundTrip = PluginCapabilityPolicyState.FromJson(legacy.ToJson());
        Check("授权状态序列化往返保留身份绑定", !PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.StorageWrite, allOn, roundTrip, identityA2, out _) &&
              PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.ThemeOverride, allOn, roundTrip, identityA2, out _) &&
              !PluginCapabilityPolicy.Decide(upgraded, PluginCapabilities.ThemeOverride, allOn, roundTrip, identityA, out _));

        string root = Path.Combine(Path.GetTempPath(), "plugin-policy-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string statusPath = Path.Combine(root, "status.json");
            string statusMarker = Path.Combine(root, "status.fail-closed");
            var statusStore = new PluginCapabilityPolicyStore(statusPath, statusMarker);
            statusStore.Load();
            Check("首次加载未迁移不推断状态", !statusStore.Migrated && !statusStore.MigratedThisSession && !statusStore.FailClosedOnLoad);
            Check("未迁移同意状态为 Unset", statusStore.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);
            Check("首次迁移写入成功", statusStore.Migrate());
            Check("首次迁移只在本会话标记", statusStore.Migrated && statusStore.MigratedThisSession && !statusStore.FailClosedOnLoad);
            Check("迁移后状态仍为 Unset", statusStore.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);
            var restarted = new PluginCapabilityPolicyStore(statusPath, statusMarker);
            restarted.Load();
            Check("重启后不误报首次迁移", restarted.Migrated && !restarted.MigratedThisSession && !restarted.FailClosedOnLoad);
            Check("重启后未授权仍为 Unset", restarted.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);

            // A failed grant must not become effective in memory, and a restart must fail closed.
            string grantPath = Path.Combine(root, "grant-fail.json");
            string grantMarker = Path.Combine(root, "grant-fail.fail-closed");
            var grantStore = new PluginCapabilityPolicyStore(grantPath, grantMarker);
            grantStore.Load();
            Check("授权失败夹具迁移成功", grantStore.Migrate());
            Check("已授权基线写入成功", grantStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identityA));
            File.Delete(grantPath);
            Directory.CreateDirectory(grantPath);
            Check("新增授权保存失败返回 false", !grantStore.SetGrant(a.Id, PluginCapabilities.StorageWrite, true, identityA));
            Check("保存失败的新增授权本次运行不生效", !grantStore.Decide(a, PluginCapabilities.StorageWrite, allOn, identityA, out _));
            Check("保存失败的新增授权状态为 Unset", grantStore.GetConsentState(a.Id, PluginCapabilities.StorageWrite, identityA) == PluginCapabilityConsentState.Unset);
            Check("新增授权失败不回滚既有授权", grantStore.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _));
            Check("新增授权失败标记 fail-closed", grantStore.FailClosedOnLoad && File.Exists(grantMarker));
            var grantReload = new PluginCapabilityPolicyStore(grantPath, grantMarker);
            grantReload.Load();
            Check("新增授权失败重启 fail-closed", grantReload.FailClosedOnLoad && !grantReload.Decide(a, PluginCapabilities.StorageWrite, allOn, identityA, out _) &&
                  !grantReload.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _));

            // A failed revocation must keep the denial in force in memory and across restart.
            string revokePath = Path.Combine(root, "revoke-fail.json");
            string revokeMarker = Path.Combine(root, "revoke-fail.fail-closed");
            var revokeStore = new PluginCapabilityPolicyStore(revokePath, revokeMarker);
            revokeStore.Load();
            Check("撤销失败夹具迁移成功", revokeStore.Migrate());
            Check("撤销前授权写入成功", revokeStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identityA));
            File.Delete(revokePath);
            Directory.CreateDirectory(revokePath);
            Check("撤销保存失败返回 false", !revokeStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, false, identityA));
            Check("撤销保存失败本次运行仍拒绝", !revokeStore.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _));
            Check("撤销保存失败状态为 Revoked", revokeStore.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Revoked);
            Check("撤销保存失败标记 fail-closed", revokeStore.FailClosedOnLoad && File.Exists(revokeMarker));
            var revokeReload = new PluginCapabilityPolicyStore(revokePath, revokeMarker);
            revokeReload.Load();
            Check("撤销保存失败重启不复活", revokeReload.FailClosedOnLoad && !revokeReload.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _));

            // Successful save clears fail-closed and persists the explicit grant.
            string recoverPath = Path.Combine(root, "recover.json");
            string recoverMarker = Path.Combine(root, "recover.fail-closed");
            File.WriteAllText(recoverMarker, "fail-closed\n");
            var recoverStore = new PluginCapabilityPolicyStore(recoverPath, recoverMarker);
            recoverStore.Load();
            Check("fail-closed 启动状态为真", recoverStore.FailClosedOnLoad);
            Check("fail-closed 后授权写入成功", recoverStore.SetGrant(a.Id, PluginCapabilities.ModsLaunch, true, identityA));
            Check("成功保存清除 fail-closed 标志", !recoverStore.FailClosedOnLoad && !File.Exists(recoverMarker));
            Check("成功保存后授权生效且状态 Granted", recoverStore.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _) &&
                  recoverStore.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Granted);

            string corruptPath = Path.Combine(root, "corrupt.json");
            string corruptMarker = Path.Combine(root, "corrupt.fail-closed");
            File.WriteAllText(corruptPath, "{not-json");
            var corrupt = new PluginCapabilityPolicyStore(corruptPath, corruptMarker);
            corrupt.Load();
            Check("损坏配置重启 fail-closed 且不复活", corrupt.FailClosedOnLoad && !corrupt.Decide(a, PluginCapabilities.ModsLaunch, allOn, identityA, out _));
            Check("损坏配置不推断撤销或身份失配", corrupt.GetConsentState(a.Id, PluginCapabilities.ModsLaunch, identityA) == PluginCapabilityConsentState.Unset);

            // Concurrent writes retain both explicit grants.
            string concurrentPath = Path.Combine(root, "concurrent.json");
            string concurrentMarker = Path.Combine(root, "concurrent.fail-closed");
            var concurrentStore = new PluginCapabilityPolicyStore(concurrentPath, concurrentMarker);
            concurrentStore.Load();
            concurrentStore.Migrate();
            Parallel.Invoke(
                () => concurrentStore.SetGrant(a.Id, PluginCapabilities.ThemeOverride, true, identityA),
                () => concurrentStore.SetGrant(a.Id, PluginCapabilities.StorageWrite, true, identityA));
            var concurrentReload = new PluginCapabilityPolicyStore(concurrentPath, concurrentMarker);
            concurrentReload.Load();
            Check("两个并发写操作不丢更新",
                concurrentReload.Decide(a, PluginCapabilities.ThemeOverride, allOn, identityA, out _) &&
                concurrentReload.Decide(a, PluginCapabilities.StorageWrite, allOn, identityA, out _));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    /// <summary>
    /// 只写 JSON 的声明式插件：没有入口程序集时，只要带了 widgets 就必须能加载。
    /// 这条规则曾被 IsLoadable 的「必须有 entryAssembly」判据挡住，导致 README 承诺的
    /// 「一个 plugin.json 就能用」实际装不上。
    /// </summary>
    private static void DeclarativePluginIsLoadable()
    {
        var withWidget = new PluginManifest
        {
            Id = "com.test.declarative",
            Name = "Declarative",
            ContractVersion = PluginContract.Version,
            Widgets =
            [
                new DeclarativeWidget { Id = "hello", Title = "Hi" },
            ],
        };
        Check("声明式插件（无入口程序集）可加载", withWidget.IsLoadable(out string reason1), reason1);

        var empty = new PluginManifest
        {
            Id = "com.test.empty",
            Name = "Empty",
        };
        Check("既无入口也无 widgets 的清单被拒", !empty.IsLoadable(out string reason2), reason2);

        var halfWritten = new PluginManifest
        {
            Id = "com.test.half",
            Name = "Half",
            EntryAssembly = "Half.dll",
        };
        Check("只写 entryAssembly 的清单被拒", !halfWritten.IsLoadable(out string reason3), reason3);

        var typesOnly = new PluginManifest
        {
            Id = "com.test.types",
            Name = "Types",
            EntryType = "X.Y",
        };
        Check("只写 entryType 的清单被拒", !typesOnly.IsLoadable(out string reason4), reason4);
    }

    private static void MalformedJsonDoesNotThrow()
    {
        const string broken = "{ this is not json";
        bool threw = false;
        try
        {
            JsonSerializer.Deserialize<PluginManifest>(broken,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            threw = true;
        }
        // 解析失败本身是会抛的；宿主在调用点捕获并跳过该插件。这里只确认异常类型可预期，
        // 不会变成 StackOverflow / OutOfMemory 这类抓不住的东西。
        Check("坏 JSON 抛的是 JsonException", threw);

        var empty = new PluginManifest();
        bool emptyLoadable = empty.IsLoadable(out string emptyReason);
        Check("空清单被拒（不会尝试加载）", !emptyLoadable, emptyReason);
    }

    /// <summary>
    /// 清单多了 defaultEnabled 之后，"装进去先关着"必须仍然是可判定的：宿主拿这个
    /// 字段决定要不要记进禁用列表，解析错了就会有一个联网插件自己亮起来。
    /// </summary>
    private static void DefaultOffIsOptIn()
    {
        Check("缺省 defaultEnabled = 开始启用", new PluginManifest().DefaultEnabled);

        const string json = """
        {
          "id": "com.test.off",
          "entryAssembly": "Off.dll",
          "entryType": "Off.Plugin",
          "defaultEnabled": false
        }
        """;

        PluginManifest? manifest = JsonSerializer.Deserialize<PluginManifest>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Check("defaultEnabled:false 可解析", manifest is { DefaultEnabled: false });
        string reason = "清单为 null";
        bool loadable = manifest is not null && manifest.IsLoadable(out reason);
        Check("默认关闭的清单仍可加载", loadable, reason);

        var required = new PluginManifest
        {
            Id = "com.test.net",
            EntryAssembly = "Net.dll",
            EntryType = "Net.Plugin",
            DefaultEnabled = false,
        };
        Check("默认关闭不影响可加载性", required.IsLoadable(out string requiredReason), requiredReason);
    }

    // —— 清单的 settings 段（插件「⋯」菜单的表单） ——

    /// <summary>没有 settings 段的清单（画布插件就是这样）必须照旧可用。</summary>
    private static void SettingsSectionIsOptional()
    {
        var manifest = new PluginManifest
        {
            Id = "com.test.nosettings",
            EntryAssembly = "N.dll",
            EntryType = "N.Plugin",
        };
        Check("没有 settings 段时 Settings 为 null", manifest.Settings is null);
        Check("没有 settings 段仍可加载", manifest.IsLoadable(out string reason), reason);
        Check("没有 settings 段时表单为空", (manifest.Settings?.UsableFields().Count ?? 0) == 0);
    }

    /// <summary>坏字段只丢自己：未知类型回落 string，枚举没选项 / 缺 key / 重名都被过滤。</summary>
    private static void SettingsFieldsAreTolerant()
    {
        const string json = """
        {
          "id": "com.test.settings",
          "entryAssembly": "S.dll",
          "entryType": "S.Plugin",
          "settings": {
            "title": "外观",
            "fields": [
              { "key": "size", "type": "number", "default": 120, "min": 50, "max": 200 },
              { "key": "weird", "type": "colour-picker", "default": "x" },
              { "key": "mode", "type": "enum", "options": [] },
              { "key": "  ", "type": "string" },
              { "key": "size", "type": "number", "default": 999 },
              { "key": "on", "type": "bool", "default": true },
              { "key": "mode2", "type": "enum", "options": [ { "value": "a", "label": "A" } ] }
            ]
          }
        }
        """;

        PluginManifest? manifest = JsonSerializer.Deserialize<PluginManifest>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Check("带 settings 的清单可解析", manifest?.Settings is not null);
        var section = manifest?.Settings;
        if (section is null)
            return;

        var usable = section.UsableFields();
        Check("坏字段被过滤（7 个声明只留 4 个）", usable.Count == 4, usable.Count.ToString());
        Check("重名 key 只留第一个", usable.Count(field => field.Key == "size") == 1);
        Check("保序：先声明的排前面", usable[0].Key == "size" && usable[1].Key == "weird" && usable[2].Key == "on");
        Check("未知类型回落 string", usable.All(field => field.NormalizedType != "colour-picker"));
        Check("未知类型按 string 处理", usable.Single(field => field.Key == "weird").NormalizedType == PluginSettingTypes.String);
        Check("bool 字段类型正确", usable.Single(field => field.Key == "on").NormalizedType == PluginSettingTypes.Bool);
        Check("重名时保留先声明的默认值", usable[0].DefaultText() == "120", usable[0].DefaultText());
        Check("number 上下限可读", usable[0].Min == 50 && usable[0].Max == 200);
        Check("枚举字段的选项可读", usable.Single(field => field.Key == "mode2").Options.Count == 1);
        Check("坏清单不影响可加载性", manifest!.IsLoadable(out string reason), reason);
    }

    private static void SettingsLabelsFollowLanguage()
    {
        const string json = """
        {
          "id": "com.test.labels",
          "entryAssembly": "L.dll",
          "entryType": "L.Plugin",
          "settings": {
            "titles": { "zh-CN": "外观", "en": "Appearance" },
            "fields": [
              { "key": "onlyzh", "type": "string", "label": "只有中文", "labels": { "zh-CN": "只有中文" } },
              { "key": "plain", "type": "string", "label": "纯文本标签" },
              { "key": "nohint", "type": "string", "hints": { "en": "English hint" } },
              { "key": "enum", "type": "enum",
                "options": [ { "value": "a", "labels": { "en": "Choice A", "zh-CN": "选项 A" } }, { "value": "b" } ] }
            ]
          }
        }
        """;

        var section = JsonSerializer.Deserialize<PluginManifest>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Settings!;

        Check("标题按语言取", section.TitleFor("zh-CN") == "外观" && section.TitleFor("en") == "Appearance");
        Check("标题缺语言时回落到第一个非空", section.TitleFor("ja").Length > 0, section.TitleFor("ja"));

        var fields = section.UsableFields();
        Check("标签按语言取", fields[0].LabelFor("zh-CN") == "只有中文");
        Check("标签缺当前语言时回落到已有语言", fields[0].LabelFor("en") == "只有中文", fields[0].LabelFor("en"));
        Check("没有 labels 时用单语言 label", fields[1].LabelFor("ja") == "纯文本标签", fields[1].LabelFor("ja"));
        Check("没有标签时退到 key", fields[2].LabelFor("en") == "nohint", fields[2].LabelFor("en"));
        Check("提示按语言取", fields[2].HintFor("en") == "English hint", fields[2].HintFor("en"));
        Check("选项标签按语言取", fields[3].Options[0].LabelFor("en") == "Choice A");
        Check("选项缺当前语言时回落到已有语言", fields[3].Options[0].LabelFor("ja") == "Choice A", fields[3].Options[0].LabelFor("ja"));
        Check("选项完全没有标签时退到 value", fields[3].Options[1].LabelFor("ja") == "b", fields[3].Options[1].LabelFor("ja"));
        Check("zh-Hant 缺条目时回落到简体同语族", fields[0].LabelFor("zh-Hant") == "只有中文");
    }

    /// <summary>默认值要能变成 settings.json 里的那个字符串——数字、布尔、字符串三种写法都要认。</summary>
    private static void SettingsDefaultsAreStrings()
    {
        const string json = """
        {
          "id": "com.test.defaults",
          "entryAssembly": "D.dll",
          "entryType": "D.Plugin",
          "settings": {
            "fields": [
              { "key": "n", "type": "number", "default": 0.72 },
              { "key": "i", "type": "number", "default": 12 },
              { "key": "b", "type": "bool", "default": false },
              { "key": "s", "type": "string", "default": "https://example.test/events" },
              { "key": "none", "type": "string" }
            ]
          }
        }
        """;

        var section = JsonSerializer.Deserialize<PluginManifest>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Settings!;
        var fields = section.UsableFields().ToDictionary(field => field.Key);

        Check("小数默认值", fields["n"].DefaultText() == "0.72", fields["n"].DefaultText());
        Check("整数默认值", fields["i"].DefaultText() == "12", fields["i"].DefaultText());
        Check("布尔默认值", fields["b"].DefaultText() == "false", fields["b"].DefaultText());
        Check("字符串默认值", fields["s"].DefaultText() == "https://example.test/events");
        Check("没有默认值时为空串", fields["none"].DefaultText().Length == 0);
    }

    /// <summary>
    /// 内置弹幕沿用原设置键。嵌入的设置描述必须能渲染，且不能作为磁盘插件执行。
    /// </summary>
    private static void DanmakuManifestSettingsAreRenderable()
    {
        string? root = FindRepositoryRoot();
        if (root is null)
        {
            Console.WriteLine("SKIP  com.launcher.danmaku 清单检查（找不到仓库根目录）");
            return;
        }

        string path = Path.Combine(root, "plugins", "com.launcher.danmaku", "plugin.json");
        if (!File.Exists(path))
        {
            Check("com.launcher.danmaku 清单存在", false, path);
            return;
        }

        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        Check("com.launcher.danmaku 清单可解析", manifest is not null);
        if (manifest is null)
            return;

        Check("弹幕设置描述没有插件入口，不能被独立加载",
            PluginStartupPolicy.IsDeclarative(manifest) && !manifest.IsLoadable(out _));
        Check("内置弹幕设置沿用保留 ID", manifest.Id == PluginStartupPolicy.DanmakuId &&
            PluginStartupPolicy.IsBundledDanmaku(manifest, manifest.Id, true));
        Check("同名磁盘清单无法占用内置弹幕 ID",
            !DanmakuWidgetPackage.MayLoad(manifest, Path.GetDirectoryName(path)!, root, true) &&
            !DanmakuWidgetPackage.MayLoad(manifest, Path.GetDirectoryName(path)!, root, false));
        DanmakuStartupChecks(manifest);
        Check("com.launcher.danmaku 声明了 settings", manifest.Settings is not null);
        var fields = manifest.Settings?.UsableFields() ?? [];
        Check("内置弹幕的 15 个配置项全部可渲染", fields.Count == 15, fields.Count.ToString());
        Check("每个配置项都有四语言标签",
            fields.All(field => (field.Labels?.Count ?? 0) >= 4),
            string.Join(',', fields.Where(field => (field.Labels?.Count ?? 0) < 4).Select(field => field.Key)));
        Check("每个配置项的 key 与弹幕读取的键对得上", fields.All(field =>
            field.Key is "fontScale" or "opacity" or "lanes" or "speed" or "motion" or "effects" or "showGuests"
                or "blockedWords" or "streamUrl" or "allowSend" or "useAccount" or "groupTag"
                or "showAvatars" or "showBadges" or "showLikes"));
        Check("数值项都写了上下限", fields.Where(field => field.NormalizedType == PluginSettingTypes.Number)
            .All(field => field.Min is not null && field.Max is not null));
    }

    private static void DanmakuStartupChecks(PluginManifest manifest)
    {
        bool Disabled(bool first = false, bool listed = false, bool? choice = null,
            bool failed = false, bool builtIn = true, string folder = "com.launcher.danmaku") =>
            PluginStartupPolicy.ShouldDisable(manifest, folder, builtIn, first, listed, choice, failed);

        Check("内置弹幕全新安装默认开启", manifest.DefaultEnabled && !Disabled(first: true) && !Disabled(choice: true));
        Check("旧欢迎屏取消勾选后重启仍关闭", Disabled(choice: false));
        Check("旧版自动禁用弹幕的记录可恢复", !Disabled(listed: true) && !Disabled());
        Check("弹幕手动关闭后重启仍关闭", Disabled(listed: true, choice: false));
        Check("禁用列表丢失也保留弹幕手动关闭", Disabled(first: true, choice: false));
        Check("弹幕手动开启优先于旧禁用列表", !Disabled(listed: true, choice: true));
        Check("插件设置读取失败时不自动启用弹幕", Disabled(failed: true) && Disabled(listed: true, failed: true));
        Check("同名用户插件不套用内置弹幕规则", Disabled(first: true, builtIn: false) && Disabled(listed: true, builtIn: false));
        Check("其他目录不套用内置弹幕规则", Disabled(first: true, folder: "other"));
        Check("其他插件仍遵循首次禁用规则",
            PluginStartupPolicy.ShouldDisable(new PluginManifest { Id = "other" }, "other", true, true, false, null, false));
        manifest.DefaultEnabled = false;
        Check("回退到旧清单时未操作开关的弹幕保持关闭", Disabled() && !Disabled(choice: true));
        manifest.DefaultEnabled = true;
    }

    private static void ContractV10Checks()
    {
        Check("UiNodeKindName 覆盖 12 种节点", UiNodeKindName.All.Length == 12, UiNodeKindName.All.Length.ToString());
        foreach (string kind in new[] { "row", "avatar", "badge", "menu-button", "select" })
            Check($"UiNodeKindName 包含 {kind}", UiNodeKindName.All.Contains(kind));

        Check("UiBadgeVariants 覆盖 8 种变体", UiBadgeVariants.All.Length == 8, UiBadgeVariants.All.Length.ToString());
        foreach (string variant in new[] { "vip-cvip", "vip-svip", "vip-package", "vip-expired", "accent", "muted", "subtle", "hotkey" })
            Check($"UiBadgeVariants 包含 {variant}", UiBadgeVariants.All.Contains(variant));
        Check("UiButtonVariants 包含 accent 与 subtle",
            UiButtonVariants.All.Contains(UiButtonVariants.Accent) && UiButtonVariants.All.Contains(UiButtonVariants.Subtle));

        const string nodeJson = """
        {
          "kind": "stack",
          "orientation": "vertical",
          "spacing": 8,
          "children": [
            {
              "kind": "row",
              "children": [
                { "kind": "avatar", "width": 36, "height": 36, "imageSource": "https://p1.music.126.net/test.jpg", "fallbackText": "BR" },
                { "kind": "badge", "text": "VIP·陆", "variant": "vip-cvip", "imageSource": "https://p5.music.126.net/obj/test.png", "command": "pick-hotkey", "argument": "F3", "tooltip": "点击修改快捷键", "automationId": "BetterRadio.Hotkey" }
              ]
            },
            {
              "kind": "menu-button",
              "automationId": "BetterRadio.AccountMenu",
              "menuItems": [
                { "text": "账号列表", "isGroupHeader": true },
                {
                  "text": "Alice",
                  "detail": "2027-03-15 到期",
                  "badgeText": "VIP·陆",
                  "badgeVariant": "vip-cvip",
                  "badgeImageSource": "https://p5.music.126.net/obj/vip6.png",
                  "imageSource": "https://p1.music.126.net/a.jpg",
                  "fallbackText": "A",
                  "command": "switch-account",
                  "argument": "10001",
                  "secondaryCommand": "delete-account",
                  "secondaryArgument": "10001",
                  "secondaryGlyph": "\uE74D",
                  "secondaryTooltip": "删除账号",
                  "isChecked": true
                },
                { "isDivider": true },
                { "text": "添加账号", "glyph": "\uE710", "command": "add-account" }
              ]
            },
            {
              "kind": "select",
              "glyph": "\uE8D6",
              "text": "我喜欢的音乐",
              "detail": "128 首",
              "menuItems": [
                { "text": "快捷", "isGroupHeader": true },
                { "text": "我喜欢的音乐", "command": "select-playlist", "argument": "liked", "isChecked": true }
              ]
            },
            { "kind": "button", "text": "扫码登录", "glyph": "\uED14", "variant": "accent", "command": "login", "argument": "qr", "disabled": false, "tooltip": "扫码" }
          ]
        }
        """;

        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        UiNode? parsed = JsonSerializer.Deserialize<UiNode>(nodeJson, opts);
        Check("v10 UiNode 树可反序列化", parsed is not null && parsed.Children.Count == 4);
        if (parsed is { Children.Count: 4 })
        {
            var row = parsed.Children[0];
            Check("row 子节点含 avatar 与 badge", row.Kind == UiNodeKindName.Row && row.Children.Count == 2);
            Check("avatar 尺寸与回退文案正确", row.Children[0].Width == 36 && row.Children[0].FallbackText == "BR");
            Check("badge 参数化命令与变体正确",
                row.Children[1].Variant == UiBadgeVariants.VipCvip
                && row.Children[1].Argument == "F3"
                && row.Children[1].AutomationId == "BetterRadio.Hotkey");

            var menu = parsed.Children[1];
            Check("menu-button 菜单项解析完整", menu.MenuItems.Count == 4
                && menu.MenuItems[0].IsGroupHeader
                && menu.MenuItems[1].SecondaryCommand == "delete-account"
                && menu.MenuItems[1].SecondaryArgument == "10001"
                && menu.MenuItems[1].BadgeImageSource.Contains("music.126.net", StringComparison.Ordinal)
                && menu.MenuItems[1].IsChecked
                && menu.MenuItems[2].IsDivider);

            var select = parsed.Children[2];
            Check("select 节点解析完整", select.Kind == UiNodeKindName.Select && select.Detail == "128 首" && select.MenuItems.Count == 2);

            var btn = parsed.Children[3];
            Check("button v10 字段解析完整", btn.Variant == UiButtonVariants.Accent && btn.Argument == "qr" && btn.Glyph == "\uED14");
        }

        var snap = new ModBridgeSnapshot
        {
            ModId = "community.better-radio",
            SelectedRepository = "vodka",
            InstalledInSelectedRepo = true,
            EnabledInSelectedRepo = true,
            InstalledAnywhere = true,
            InstalledVersion = "2.0.0",
            SelectedBuildDirectory = @"G:\Games\GTAVI",
            IsGameRunning = false,
            ActiveBuildCount = 1,
            HealthStatus = "ready",
            InstalledFilesCount = 4,
        };
        Check("ModBridgeSnapshot 字段完整",
            snap.ModId == "community.better-radio"
            && snap.InstalledInSelectedRepo
            && snap.ActiveBuildCount == 1
            && snap.HealthStatus == "ready"
            && snap.InstalledFilesCount == 4);
        Check("ModBridgeSnapshot 默认健康态为 not-installed", new ModBridgeSnapshot().HealthStatus == "not-installed");
        var repairResult = new ModBridgeActionResult(true, "repaired");
        Check("ModBridgeActionResult 字段正确", repairResult.Ok && repairResult.Message == "repaired");

        // Pure-C# ISO/IEC 18004 QR encoder checks
        Check("QR 编码拒绝空字符串", PluginQrEncoder.TryEncode("") is null);
        Check("QR 编码拒绝超长负载", PluginQrEncoder.TryEncode(new string('A', 500)) is null);
        Check("QR 格式信息 BCH(15,5) M+mask0 等于 0x5412", PluginQrEncoder.ComputeFormatBitsForM(0) == 0x5412);

        var v1 = PluginQrEncoder.TryEncode("hello");
        Check("短负载生成 V1 (21x21)", v1 is { Version: 1, Size: 21 });

        var netease = PluginQrEncoder.TryEncode("https://music.163.com/login?codekey=550e8400-e29b-41d4-a716-446655440000");
        Check("网易云扫码链接生成有效 QR 矩阵", netease is { Version: >= 4 and <= 6, Size: >= 33 });
        if (netease is { } nm)
            VerifyQrStructure("网易云 URL", nm);

        var v8 = PluginQrEncoder.TryEncode("https://music.163.com/login?codekey=" + new string('x', 110));
        Check("长负载自动升档至 V7+（含版本信息块）", v8 is { Version: >= 7 });
        if (v8 is { } longMatrix)
            VerifyQrStructure("V7+ 长负载", longMatrix);
    }

    private static void HotReplaceChecks()
    {
        var temp = Directory.CreateTempSubdirectory("plugin-load-");
        try
        {
            string source = typeof(Program).Assembly.Location;
            string path = Path.Combine(temp.FullName, Path.GetFileName(source));
            File.Copy(source, path);
            var context = new PluginLoadContext(path, candidate => candidate == path);
            var oldAssembly = context.LoadManaged(path);
            bool refused = false;
            try { context.LoadManaged(source); }
            catch (FileLoadException) { refused = true; }
            Check("热替换拒绝插件目录外的程序集", refused);
            context.Unload();
            File.Copy(source, path, overwrite: true);
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Check("旧组件尚持有引用时也能独占替换托管 DLL", oldAssembly.Location.Length == 0 && exclusive.Length > 0);
            GC.KeepAlive(oldAssembly);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void ModCacheAndMatrixChecks()
    {
        var frames = new WorkerFrameCache<string>();
        frames.Prepare(800 * 480 * 4)[0] = 42;
        frames.Accept(1, 800, "idle");
        frames.Prepare(800 * 480 * 4)[0] = 42;
        Check("相同帧复用", frames.Unchanged(1, 800, "idle"));
        Check("交互或几何变化仍更新", !frames.Unchanged(1, 800, "edited") && !frames.Unchanged(2, 800, "idle"));
        long beforeFrames = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            frames.Prepare(800 * 480 * 4)[0] = 42;
            frames.Accept(1, 800, "idle");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeFrames;
        Check($"100 次帧缓冲轮换分配 {allocated} 字节", allocated < 1024);
        frames.Prepare(800 * 480 * 4)[0] = 43;
        Check("未确认画面保留旧基线", !frames.Unchanged(1, 800, "idle"));
        frames.Reset();
        frames.Prepare(800 * 480 * 4)[0] = 42;
        Check("恢复可见后强制刷新", !frames.Unchanged(1, 800, "idle"));

        var workerNetwork = new WorkerNetworkSession();
        var hostNetwork = new WorkerNetworkSession();
        using var childSession = new CancellationTokenSource();
        using var parentSession = new CancellationTokenSource();
        var pair = Guid.NewGuid();
        workerNetwork.Bind(pair, childSession.Token);
        hostNetwork.Bind(pair, parentSession.Token);
        Check("弹幕网络会话跨进程匹配", hostNetwork.Matches(workerNetwork.Identify(childSession.Token), parentSession.Token));
        childSession.Cancel();
        Check("弹幕断线时拒绝取消的令牌", !hostNetwork.Matches(workerNetwork.Identify(childSession.Token), parentSession.Token));
        using var reconnect = new CancellationTokenSource();
        hostNetwork.Bind(Guid.NewGuid(), reconnect.Token);
        Check("弹幕重连拒绝迟到的报告", !hostNetwork.Matches(pair, reconnect.Token) &&
            !hostNetwork.Matches(pair, parentSession.Token));

        var receipts = new DanmakuReceipts();
        var delivered = new List<bool>();
        int receipt = receipts.Register(delivered.Add);
        receipts.Deliver(receipt, true);
        receipts.Deliver(receipt, false);
        receipts.Deliver(receipt, false);
        Check("弹幕保留延迟回执且最终结果只发一次", delivered.SequenceEqual([true, false]));
        int oldest = receipts.Register(delivered.Add);
        int newest = 0;
        for (int i = 0; i < 2048; i++) newest = receipts.Register(delivered.Add);
        receipts.Deliver(oldest, true);
        receipts.Deliver(newest, false);
        Check("弹幕回执按上限淘汰最旧项", delivered.SequenceEqual([true, false, false]));
        int removed = receipts.Register(delivered.Add);
        receipts.Remove(removed);
        receipts.Deliver(removed, true);
        Check("弹幕发送失败移除回执", delivered.Count == 3 && receipts.Register(null) == 0);

        var cache = new PluginModStatusCache();
        int loads = 0;
        ModBridgeSnapshot Load(string id) => new() { ModId = id, GamePid = ++loads };
        cache.Read("mod", Load, 1000);
        Check("Mod 状态 1.5 秒内按 ID 复用", cache.Read("MOD", Load, 2499).GamePid == 1);
        Check("Mod 状态按 ID 隔离", cache.Read("other", Load, 2499).GamePid == 2);
        Check("Mod 状态到期重读", cache.Read("mod", Load, 2500).GamePid == 3);
        cache.Clear();
        Check("Mod 状态变化立即失效", cache.Read("mod", Load, 2501).GamePid == 4);
        cache.Read("slow", id => { cache.Clear(); return Load(id); }, 2600);
        Check("读取期间失效的 Mod 状态不会重新缓存", cache.Read("slow", Load, 2601).GamePid == 6);

        cache.Read("race", id =>
        {
            cache.Read("RACE", _ => new() { GamePid = 12 }, 2700);
            return new() { GamePid = 11 };
        }, 2700);
        Check("同毫秒后发 Mod 查询优先", cache.Read("race", Load, 2701).GamePid == 12);
        try { cache.Read("retry", _ => throw new IOException(), 2800); }
        catch (IOException) { }
        Check("Mod 查询异常后可重试", cache.Read("retry", _ => new() { GamePid = 13 }, 2801).GamePid == 13);

        var sameId = new TaskCompletionSource<ModBridgeSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalRead = cache.ReadAsync("same", (_, _) => sameId.Task, 2900, default);
        var recentRead = cache.ReadAsync("SAME", (_, _) => Task.FromResult(new ModBridgeSnapshot { GamePid = 42 }), 2900, default);
        sameId.SetResult(new() { GamePid = 41 });
        Check("同一 Mod 并发读取互不误报冲突", originalRead.GetAwaiter().GetResult().GamePid == 41 &&
            recentRead.GetAwaiter().GetResult().GamePid == 42 && cache.Read("same", Load, 2901).GamePid == 42);

        var delayed = new TaskCompletionSource<ModBridgeSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingRead = cache.ReadAsync("pending", (_, _) => delayed.Task, 3000, default);
        Check("慢查询期间其他 Mod 可读", !pendingRead.IsCompleted &&
            cache.Read("peer", Load, 3000).GamePid != null);
        cache.Clear();
        delayed.SetResult(new() { GamePid = 123 });
        Check("跨代异步查询拒绝旧进程", pendingRead.GetAwaiter().GetResult() is { Busy: true, GamePid: null });
        using var cancelledRead = new CancellationTokenSource();
        var interrupted = cache.ReadAsync("cancel", (_, _) =>
        {
            cancelledRead.Cancel();
            return Task.FromResult(new ModBridgeSnapshot { GamePid = 123 });
        }, 3100, cancelledRead.Token);
        Check("取消后不缓存旧进程", interrupted.IsCanceled && cache.Read("cancel", Load, 3101).GamePid != 123);

        static string[] Rows(int size)
        {
            var rows = Enumerable.Repeat(new string('0', size), size).ToArray();
            rows[4] = "00001" + new string('0', size - 5);
            return rows;
        }
        var rows = Rows(29);
        var qr = PluginQrEncoder.ParseRows(rows);
        Check("QR 方阵原样保留白边与模块坐标", qr is { Size: 29 } q && q.Modules[4, 4] && !q.Modules[8, 8]);
        Check("QR 方阵接受版本 40", PluginQrEncoder.ParseRows(Rows(185)) is { Version: 40 });
        Check("QR 方阵拒绝越界和非标准尺寸", new[] { 25, 30, 189 }.All(n => PluginQrEncoder.ParseRows(Rows(n)) is null));
        rows[0] = rows[4];
        Check("QR 方阵拒绝污染白边", PluginQrEncoder.ParseRows(rows) is null);
        rows[0] = rows[1];
        rows[5] = rows[4].Replace('1', 'a');
        Check("QR 方阵拒绝非二进制字符", PluginQrEncoder.ParseRows(rows) is null);
        rows[5] = rows[1][1..];
        Check("QR 方阵拒绝不等长行", PluginQrEncoder.ParseRows(rows) is null);
        Check("QR 方阵拒绝空白图片", PluginQrEncoder.ParseRows(Enumerable.Repeat(new string('0', 29), 29).ToArray()) is null);
    }

    private sealed class AvatarHandler(params string[] locations) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var result = new HttpResponseMessage { Content = new ByteArrayContent([1]) };
            if (Requests.Count <= locations.Length)
            {
                result.StatusCode = System.Net.HttpStatusCode.Redirect;
                result.Headers.Location = new Uri(locations[Requests.Count - 1], UriKind.RelativeOrAbsolute);
            }
            return Task.FromResult(result);
        }
    }

    private static async Task AvatarSourceChecks()
    {
        const string src = "https://p1.music.126.net/";
        var blocked = new AvatarHandler("/valid", "https://music.126.net.invalid/a");
        Check("头像请求逐跳拦截白名单外的主机",
            await UiAvatarSource.FetchAsync(src + "blocked", "", () => new HttpClient(blocked)) is null &&
            blocked.Requests.Count == 2 && blocked.Requests[1].AbsolutePath == "/valid");
        var downgraded = new AvatarHandler("http://music.126.net/a");
        Check("头像拒绝 HTTPS 降级", await UiAvatarSource.FetchAsync(src + "downgraded", "", () => new HttpClient(downgraded)) is null &&
            downgraded.Requests.Count == 1);
        var accepted = new AvatarHandler("//p2.music.126.net/icon.png");
        Check("头像接受白名单 CDN 的相对跳转", await UiAvatarSource.FetchAsync(src + "blocked", "", () => new HttpClient(accepted)) is [1] &&
            accepted.Requests.Count == 2 && accepted.Requests[1].Host == "p2.music.126.net");
        var loop = new AvatarHandler(Enumerable.Repeat("/loop", 8).ToArray());
        Check("头像最多跟随四次跳转", await UiAvatarSource.FetchAsync(src + "loop", "", () => new HttpClient(loop)) is null &&
            loop.Requests.Count == 5);
        Check("头像拒绝非默认端口与 URL 身份信息", !UiAvatarSource.IsAllowedAvatarUrl("https://music.126.net:81/a", out _) &&
            !UiAvatarSource.IsAllowedAvatarUrl("https://user@music.126.net/a", out _));

        var temp = Directory.CreateTempSubdirectory("avatars-");
        try
        {
            var plugin = temp.CreateSubdirectory("plug").FullName;
            var local = temp.CreateSubdirectory("local").FullName;
            var other = temp.CreateSubdirectory("plug-other").FullName;
            foreach (var dir in new[] { plugin, local, other })
                File.WriteAllBytes(Path.Combine(dir, "image.png"), [42]);
            byte[]? Read(string dir) => UiAvatarSource.ReadLocal(Path.Combine(dir, "image.png"), plugin, local);
            Check("头像允许本插件及本地应用目录", Read(plugin) is [42] && Read(local) is [42]);
            Check("头像拒绝同名前缀和路径穿越", Read(other) is null && Read(Path.Combine(plugin, "..", "plug-other")) is null);
            Check("头像缓存无法越过插件目录边界", UiAvatarSource.ReadLocal(Path.Combine(plugin, "image.png"), other, local) is null);
            Check("头像拒绝 UNC 和 NTFS 数据流", UiAvatarSource.ReadLocal(@"\\example.invalid\avatar.png", plugin, local) is null &&
                UiAvatarSource.ReadLocal(Path.Combine(plugin, "image.png:stream.png"), plugin, local) is null);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void VerifyQrStructure(string label, PluginQrEncoder.QrMatrix qr)
    {
        int s = qr.Size;
        bool[,] m = qr.Modules;

        // Top-left, top-right, bottom-left 7x7 finder outer rings & 3x3 centers must be dark; 5x5 inner ring light.
        bool CheckFinder(int r0, int c0)
        {
            for (int r = 0; r < 7; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    int dist = Math.Max(Math.Abs(r - 3), Math.Abs(c - 3));
                    bool expected = dist != 2;
                    if (m[r0 + r, c0 + c] != expected)
                        return false;
                }
            }
            return true;
        }

        Check($"QR({label}) 三个定位符完整",
            CheckFinder(0, 0) && CheckFinder(0, s - 7) && CheckFinder(s - 7, 0));

        bool timingOk = true;
        for (int i = 8; i < s - 8; i++)
        {
            bool expected = (i & 1) == 0;
            if (m[6, i] != expected || m[i, 6] != expected)
            {
                timingOk = false;
                break;
            }
        }
        Check($"QR({label}) 时序图案正确", timingOk);
        Check($"QR({label}) 固定暗模块 (size-8, 8) 为真", m[s - 8, 8]);

        // Both format copies must carry identical 15 bits.
        int copy1 = 0;
        for (int i = 0; i <= 5; i++) copy1 = (copy1 << 1) | (m[8, i] ? 1 : 0);
        copy1 = (copy1 << 1) | (m[8, 7] ? 1 : 0);
        copy1 = (copy1 << 1) | (m[8, 8] ? 1 : 0);
        copy1 = (copy1 << 1) | (m[7, 8] ? 1 : 0);
        for (int i = 5; i >= 0; i--) copy1 = (copy1 << 1) | (m[i, 8] ? 1 : 0);

        int copy2 = 0;
        for (int i = 0; i < 7; i++) copy2 = (copy2 << 1) | (m[s - 1 - i, 8] ? 1 : 0);
        for (int i = 0; i < 8; i++) copy2 = (copy2 << 1) | (m[8, s - 8 + i] ? 1 : 0);

        Check($"QR({label}) 两份格式信息一致", copy1 == copy2, $"0x{copy1:X4} vs 0x{copy2:X4}");
    }

    /// <summary>从 bin 目录往上找 LauncherVI.csproj：测试的当前目录取决于怎么跑。</summary>
    private static string? FindRepositoryRoot()
    {
        if (File.Exists(Path.Combine(Environment.CurrentDirectory, "LauncherVI.csproj")))
            return Environment.CurrentDirectory;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && directory is not null; depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LauncherVI.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }
}
