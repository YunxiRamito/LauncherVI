#if MODULE_FAULT_TESTS
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ReplayLaunchPlan()
    {
        const string repo = "fixture/planner";
        var directory = Directory.CreateTempSubdirectory().FullName;
        var port = new InstalledPort { Repo = repo, Version = "1", PortDir = directory, Exe = "fixture.exe" };
        var owner = new LauncherSettings { ShaderRoot = directory };
        owner.Installed[repo] = port;
        var access = _settingsSession with { Read = () => owner, TryCommit = (_, _) => throw new InvalidOperationException("Trial wrote settings") };
        var job = new LauncherJob("launch", repo, repo);
        var trial = new LaunchTrial(repo, "1", LaunchTrial.Classic, new Dictionary<string, string> { ["fps"] = "120" })
            { ExpectedDirectory = directory };
        var adapter = new LauncherAdapter { Launch = new() { Exe = port.Exe }, Params = [new() { Key = "fps", Type = "number", Max = 60 }] };
        PlanFailure failure = default;
        PreparedLaunch? Prepare(LauncherAdapter source, LaunchTrial? input) =>
            GameLaunchPlanner.Prepare(job, port.Repo, owner, port, source, null, null, input, null, access, out failure, out _);
        if (Prepare(new(), trial) != null || failure != PlanFailure.Contract ||
            Prepare(adapter, trial with { Version = "2" }) != null || failure != PlanFailure.SelectionChanged ||
            Prepare(adapter, trial) != null || failure != PlanFailure.Missing)
            throw new InvalidOperationException("Launch failure classification " + failure);
        var path = Path.Combine(directory, port.Exe);
        File.WriteAllText(path, "fixture");
        var initial = owner.Params.Fps;
        var prepared = Prepare(adapter, trial);
        if (prepared == null || prepared.Settings.EffectiveParamsFor(repo).Fps != 60 || owner.Params.Fps != initial)
            throw new InvalidOperationException("Trial isolation " + failure);
        port.Repo = "kodachromez/nerr-kodachrome";
        port.Version = "7.1";
        if (Prepare(new() { Launch = adapter.Launch }, null) != null || failure != PlanFailure.Contract)
            throw new InvalidOperationException("Native launch accepted legacy fallback");
        LauncherLog.Write("modules", "launch plan verified");
    }

    private void ReplaySettingsWrites()
    {
        const string page = "fixture-page", repo = "fixture/selection", version = "v2";
        var live = _settingsSession.Current;
        var before = (live.Ui.SelectedRepo, live.Ui.SelectedVersion, live.Ui.Language, _text.Language);
        string language = _text.Language == "en" ? "ja" : "en";
        RepositoryPickerPanel.AdoptSelection(repo, version);
        using (File.Open(LauncherPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            MarkWelcomePageSeen(page);
            PersistSelectedRepository();
            LanguageChangeRequested(language);
        }
        if (live.WelcomeSeen.Contains(page) ||
            before != (live.Ui.SelectedRepo, live.Ui.SelectedVersion, live.Ui.Language, _text.Language))
            throw new InvalidOperationException("Rejected settings were published");
        MarkWelcomePageSeen(page);
        PersistSelectedRepository();
        LanguageChangeRequested(language);
        var disk = LauncherSettingsStore.Load(false);
        if (!live.WelcomeSeen.Contains(page) || !disk.WelcomeSeen.Contains(page) ||
            (live.Ui.SelectedRepo, live.Ui.SelectedVersion, live.Ui.Language, _text.Language) != (repo, version, language, language) ||
            (disk.Ui.SelectedRepo, disk.Ui.SelectedVersion, disk.Ui.Language) != (repo, version, language))
            throw new InvalidOperationException("Window settings retry failed");
        const string profile = "fixture/profile";
        if (live.LaunchProfileFor(profile).GetValueOrDefault("draft") != "pending" ||
            disk.LaunchProfileFor(profile).ContainsKey("draft") ||
            disk.LaunchProfileFor(profile).GetValueOrDefault(LauncherLarpLaunch.DisableUpscalerProfileKey) != "true")
            throw new InvalidOperationException("Window writes leaked draft or lost preference");
        LauncherLog.Write("modules", "window settings lock and retry verified");
    }

    private async Task ReplayInfoHostAsync(CancellationToken token)
    {
        const string repo = "fixture/info-host";
        var options = new NotificationSettings { Enabled = false, AvoidFullscreen = false, Volume = 0 };
        using var client = new LauncherInfoWindowClient(() => options);
        client.Attach(DispatcherQueue, _text, NoticeStyle, () => 0);
        int queued = 0, visible = 0;
        void Send(string version)
        {
            var result = new UpdateCheckResult { Updates = [new() { Repo = repo, LatestVersion = version }] };
            PortUpdateNotice.Refresh(_settingsSession, result, false, client.ClearPendingSnapshot,
                (id, summary, receipt) =>
                {
                    queued++;
                    client.Enqueue(id, _text.Get("portUpdateList"), summary.FormatSummary(_text.Get), () =>
                    {
                        visible++;
                        receipt();
                    });
                }, token);
        }
        string? Seen() => _settingsSession.Current.Updates.NotifiedRepoVersions.GetValueOrDefault(repo);
        Send("disabled");
        if (client.ClearPendingSnapshot("ports.available") || Seen() != null)
            throw new InvalidOperationException("Disabled notice accepted");
        options.Enabled = true;
        Send("old");
        Send("new");
        if (Seen() != null) throw new InvalidOperationException("Premature receipt");
        for (int i = 0; i < 400 && visible == 0; i++) await Task.Delay(30, token);
        if (client.VisibleHostPid is not int pid || pid == Environment.ProcessId || visible != 1 ||
            Seen() != "new" || LauncherSettingsStore.Load(false).Updates.NotifiedRepoVersions.GetValueOrDefault(repo) != "new")
            throw new InvalidOperationException($"Missing InfoHost receipt count={visible} seen={Seen()}");
        Send("new");
        if (queued != 3) throw new InvalidOperationException("Duplicate InfoHost notification");
        LauncherLog.Write("modules", $"InfoHost receipt verified pid={pid}");
    }

    private void ReplayUpdateNotice()
    {
        const string repo = "fixture/notice";
        var candidate = new UpdateCandidate { Repo = repo, LatestVersion = "1" };
        var result = new UpdateCheckResult { Updates = [candidate] };
        Action? Capture(bool pending = false, CancellationToken token = default)
        {
            Action? visible = null;
            PortUpdateNotice.Refresh(_settingsSession, result, pending, _ => false,
                (_, _, callback) => visible = callback, token);
            return visible;
        }
        string? Seen() => _settingsSession.Current.Updates.NotifiedRepoVersions.GetValueOrDefault(repo);
        if (Capture(true) != null) throw new InvalidOperationException("Created duplicate notice");
        var first = Capture()!;
        candidate.LatestVersion = "2";
        var second = Capture()!;
        candidate.LatestVersion = "3";
        using var stop = new CancellationTokenSource();
        var closed = Capture(token: stop.Token)!;
        stop.Cancel();
        closed();
        using (File.Open(LauncherPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None)) second();
        if (Seen() != null) throw new InvalidOperationException("Invalid notice commit");
        second();
        first();
        if (Seen() != "2" || LauncherSettingsStore.Load(false).Updates.NotifiedRepoVersions.GetValueOrDefault(repo) != "2")
            throw new InvalidOperationException("Stale notification changed saved version");
        LauncherLog.Write("modules", "notice receipts verified");
    }

    private async Task ReplayProtocolScanAsync(CancellationToken token)
    {
        var requests = new ProtocolRequests();
        bool replaced = false, advanced = false;
        var old = requests.RunAsync(token, _ => { }, async generation =>
        {
            var scan = PreferencesPane.RequestRepositoryUninstallAsync("fixture/" + Guid.NewGuid().ToString("N"),
                requests.TokenFor(generation));
            if (scan.IsCompleted) throw new InvalidOperationException("Missing scan wait");
            try { await scan; }
            catch (OperationCanceledException) when (requests.TokenFor(generation).IsCancellationRequested)
            {
                replaced = true;
            }
        });
        var next = requests.RunAsync(token, _ => { }, _ =>
        {
            advanced = replaced;
            return Task.CompletedTask;
        });
        await Task.WhenAll(old, next).WaitAsync(TimeSpan.FromSeconds(3), token);
        if (!advanced) throw new InvalidOperationException("Superseded scan delayed navigation");
    }

    private static async Task ReplaySummaryAsync()
    {
        using var modules = new ModuleManager(_ => { });
        static ScoutSnapshot Sample(int day, bool cached) =>
            new(System.Text.Json.JsonSerializer.SerializeToElement(new { totals = new { updatedAt =
                new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero) } }), cached);
        int requests = 0, renders = 0;
        bool closed = false;
        var pending = new TaskCompletionSource<ScoutSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var summary = new ScoutSummarySession(modules.Account, _ => ++requests switch
        {
            1 => Task.FromResult<ScoutSnapshot?>(Sample(2, false)),
            2 => Task.FromResult<ScoutSnapshot?>(Sample(1, true)),
            3 => Task.FromResult<ScoutSnapshot?>(Sample(3, true)),
            _ => pending.Task
        }, () => closed, () => throw new IOException(), _ => renders++);
        summary.Refresh();
        summary.Refresh();
        if (requests != 1 || summary.Loading || summary.Data?.UpdatedAt?.Day != 2)
            throw new InvalidOperationException("Summary refresh throttle");
        summary.Refresh(true);
        if (!summary.Failed || summary.Data?.UpdatedAt?.Day != 2)
            throw new InvalidOperationException("Stale cache won");
        summary.Reconnected(true);
        if (summary.Failed || summary.Data?.UpdatedAt?.Day != 3)
            throw new InvalidOperationException("Reconnect retry");
        summary.Refresh(true);
        summary.Refresh(true);
        closed = true;
        pending.SetResult(Sample(4, false));
        for (int i = 0; summary.Loading && i < 50; i++) await Task.Delay(20);
        if (requests != 4 || renders != 3 || summary.Loading || summary.Data?.UpdatedAt?.Day != 3)
            throw new InvalidOperationException("Late summary published");
    }

    private static async Task ReplayServersAsync()
    {
        List<string> faults = [];
        using var modules = new ModuleManager(f => faults.Add(f.Operation));
        var delayed = new TaskCompletionSource<ScoutOnlineSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0, renders = 0;
        bool visible = false;
        CancellationToken previous = default;
        var session = new ScoutServerSession(modules.Connection, () => visible,
            () => throw new InvalidOperationException("Status probe"), () => renders++,
            ct =>
            {
                if (++loads == 1) { previous = ct; return delayed.Task; }
                if (loads == 3) throw new IOException();
                return Task.FromResult<ScoutOnlineSnapshot?>(new(42, DateTimeOffset.UtcNow, []));
            },
            _ => loads == 2 ? throw new IOException() :
                Task.FromResult(new Dictionary<string, ScoutServerMetrics> { ["main"] =
                    new(DateTimeOffset.UtcNow, 1, null, null, null, null, null, null, null, null, null) }));
        session.Show(true);
        if (loads != 0) throw new InvalidOperationException("Hidden poll");
        visible = true;
        session.Show(true, true);
        session.Show(true);
        if (loads != 1 || !session.Loading) throw new InvalidOperationException("Duplicate poll");
        session.Show(true, true);
        delayed.SetResult(new(99, DateTimeOffset.UtcNow, []));
        await Task.Yield();
        if (!previous.IsCancellationRequested || session.Online?.Total != 42 || session.Loading ||
            !session.Checked || renders != 1 || session.Metrics.Count != 0)
            throw new InvalidOperationException("Stale server data");
        session.Show(true, true);
        if (session.Online is not { Total: 42, FromCache: true } || renders != 2 ||
            !session.Metrics.ContainsKey("main") || !faults.Contains("servers.online") ||
            !faults.Contains("servers.metrics") || !faults.Contains("servers.status"))
            throw new InvalidOperationException("Server peer isolation");
        session.Show(false);
    }

    private async Task ReplayConsentAsync()
    {
        using var modules = new ModuleManager(_ => { });
        var telemetry = new TelemetrySettings { ConsentState = "declined" };
        int commits = 0, prompts = 0;
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ScoutSettingsWrites(() => ScoutChoiceSave.Saved,
            (accept, _, _) => { commits++; return accept ? ScoutChoiceSave.Failed : ScoutChoiceSave.Saved; },
            (_, _) => throw new InvalidOperationException(), (_, _, _, _) => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException());
        var session = new ScoutConsentSession(modules.Account, writes, _identity, () => telemetry, () => 0,
            () => false, _ => throw new InvalidOperationException("Display probe"), () => { }, () => { },
            (_, _, _) => { prompts++; return waiting.Task; });
        var grant = session.ChooseAsync(true, false);
        await session.ChooseAsync(false, false);
        waiting.SetResult(true);
        await grant;
        if (commits != 2 || prompts != 1 || session.Epoch != 2)
            throw new InvalidOperationException("Stale consent retry");
    }

    private async Task ReplayScoutSyncAsync()
    {
        foreach (string scenario in new[] { "withdraw", "relogin", "close", "success" })
        {
            using var modules = new ModuleManager(_ => { });
            var login = new LauncherSessionState.Snapshot(11, "fixture", null);
            var user = new LauncherAccount("fixture", "", "", []) { Uid = 11 };
            var identity = new WindowAccount(() => login, s => s.Token, (_, _, _) => false,
                (_, _, _) => throw new InvalidOperationException(), TimeSpan.Zero);
            if (!identity.Bind(user, login)) throw new InvalidOperationException("Scout fixture login");
            var choice = new TelemetrySettings { ConsentState = "accepted", StarScoutSyncUid = 11, StarScoutChoicePending = true };
            var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int uploads = 0, receipts = 0, requests = 0;
            using var permit = new ManualResetEventSlim(scenario != "withdraw");
            var ui = DispatcherQueue;
            CancellationToken grant = default;
            var writes = new ScoutSettingsWrites(() => ScoutChoiceSave.Saved,
                (_, _, _) => { choice = choice with { ConsentState = "declined" }; return ScoutChoiceSave.Saved; },
                (t, edit) => { receipts++; edit(t); return true; },
                (accept, _, _, ct) =>
                {
                    requests++;
                    if (!accept) return Task.FromResult(true);
                    grant = ct;
                    return response.Task;
                },
                () => ui.HasThreadAccess || !permit.Wait(TimeSpan.FromSeconds(3))
                    ? throw new InvalidOperationException("Hardware probe") : new HardwareTelemetryPayload(),
                (_, _) => { uploads++; return Task.FromResult(true); });
            var session = new ScoutConsentSession(modules.Account, writes, identity, () => choice, () => 11, () => false,
                _ => { }, () => { }, () => { }, (_, _, _) => Task.FromResult(false));
            var advice = scenario == "withdraw" ? session.AdviceAsync("fixture/repo") : null;
            var active = session.SyncAsync();
            var queued = scenario == "success" ? Task.CompletedTask : session.SyncAsync();
            Task withdrawal = Task.CompletedTask;
            if (scenario == "withdraw") withdrawal = session.ChooseAsync(false, false);
            if (scenario == "relogin")
            {
                login = new(11, "replacement", null);
                identity.Bind(user, login);
            }
            if (scenario == "close")
            {
                modules.Dispose();
                await modules.Cancellation.WaitAsync(TimeSpan.FromSeconds(3));
            }
            permit.Set();
            response.SetResult(true);
            await Task.WhenAll(active, withdrawal);
            if (advice != null && await advice != null) throw new InvalidOperationException("Stale advice");
            try { await queued; }
            catch (OperationCanceledException) when (scenario == "close") { }
            if (requests != (scenario == "withdraw" ? 2 : 1) ||
                receipts != (scenario == "success" ? 2 : scenario == "withdraw" ? 1 : 0) ||
                uploads != (scenario == "success" ? 1 : 0) ||
                (scenario is "withdraw" or "close") && !grant.IsCancellationRequested)
                throw new InvalidOperationException($"Scout sync {scenario} {requests}/{receipts}/{uploads}");
        }
    }

    private async Task ReplayMemoryAsync(CancellationToken token)
    {
        var job = new LauncherJob("launch", "fixture", "fixture");
        const ulong gb = 1UL << 30;
        var healthy = new SystemMemoryHeadroom(16 * gb, 8 * gb, 32 * gb, 9 * gb);
        var low = healthy with { AvailablePhysicalBytes = LauncherMemoryCleanup.LowPhysicalBytes - 1 };
        var critical = healthy with { AvailablePageFileBytes = LauncherMemoryCleanup.CriticalCommitBytes - 1 };
        async Task VerifyAsync(SystemMemoryHeadroom sample, MemoryHeadroomLevel expected)
        {
            var notices = new List<string>();
            var launch = new LaunchMemory(job, _text, (_, _) => Task.CompletedTask, notices.Add, () => sample);
            await launch.CheckBeforeCompileAsync(token);
            await launch.BeforeGameAsync("", token);
            var key = expected == MemoryHeadroomLevel.Critical ? "memoryLowCriticalFormat" : "memoryLowWarningFormat";
            if (expected == MemoryHeadroomLevel.Healthy ? notices.Count != 0 :
                notices.Count != 1 || notices[0] != string.Format(_text.Get(key),
                    LauncherMemoryCleanup.FormatGiB(sample.AvailablePhysicalBytes),
                    LauncherMemoryCleanup.FormatGiB(sample.AvailablePageFileBytes)))
                throw new InvalidOperationException("Incorrect memory warning " + expected);
        }
        var edge = healthy with { AvailablePhysicalBytes = LauncherMemoryCleanup.LowPhysicalBytes,
            AvailablePageFileBytes = LauncherMemoryCleanup.LowCommitBytes };
        await VerifyAsync(edge, MemoryHeadroomLevel.Healthy);
        await VerifyAsync(low, MemoryHeadroomLevel.Low);
        await VerifyAsync(edge with { AvailablePageFileBytes = edge.AvailablePageFileBytes - 1 }, MemoryHeadroomLevel.Low);
        var severe = healthy with { AvailablePhysicalBytes = LauncherMemoryCleanup.CriticalPhysicalBytes,
            AvailablePageFileBytes = LauncherMemoryCleanup.CriticalCommitBytes };
        await VerifyAsync(severe, MemoryHeadroomLevel.Low);
        await VerifyAsync(severe with { AvailablePhysicalBytes = severe.AvailablePhysicalBytes - 1 }, MemoryHeadroomLevel.Critical);
        await VerifyAsync(critical, MemoryHeadroomLevel.Critical);
        var actual = LauncherMemoryCleanup.ReadMemoryHeadroom() ?? throw new InvalidOperationException("Missing memory sample");
        var level = LauncherMemoryCleanup.EvaluateMemoryHeadroom(actual);
        await VerifyAsync(actual, level);
        LauncherLog.Write("modules", $"memory thresholds verified, actual={level}");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int cleaned = 0, reads = 0, warnings = 0;
        var memory = new LaunchMemory(job, _text, (ct, _) => { cleaned++; return release.Task.WaitAsync(ct); },
            _ => warnings++, () => ++reads == 1 ? healthy : low);
        await memory.CheckBeforeCompileAsync(token);
        if (cleaned != 0 || reads != 1) throw new InvalidOperationException("Precompile must only inspect memory");
        var first = memory.BeforeGameAsync("", token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = memory.BeforeGameAsync("", cancelled.Token);
        cancelled.Cancel();
        try { await pending; throw new InvalidOperationException("Cancelled waiter continued"); }
        catch (OperationCanceledException) when (pending.IsCanceled) { }
        var next = memory.BeforeGameAsync("", token);
        release.SetResult();
        await Task.WhenAll(first, next);
        await memory.BeforeGameAsync("", token);
        if (cleaned != 1 || reads != 2 || warnings != 1)
            throw new InvalidOperationException("Duplicate memory preparation");

        foreach (bool inCleanup in new[] { true, false })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var session = new LaunchMemory(job, _text,
                (_, _) => { if (inCleanup) stop.Cancel(); return Task.CompletedTask; },
                _ => warnings++, () => { if (!inCleanup) stop.Cancel(); return critical; });
            int before = warnings;
            try { await session.BeforeGameAsync("", stop.Token); throw new InvalidOperationException("Late warning"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (warnings != before) throw new InvalidOperationException("Warning after cancellation");
            await session.BeforeGameAsync("", token);
            if (warnings != before + 1) throw new InvalidOperationException("Lost recovery warning");
        }
    }

    private async Task ReplayTransferAsync(CancellationToken token)
    {
        const string repo = "fixture/transfer";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var folder = Directory.CreateTempSubdirectory();
        var port = new InstalledPort { Repo = repo, Version = "1", PortDir = folder.FullName };
        var settings = new LauncherSettings();
        var values = new Dictionary<string, string>();
        var choices = new LaunchExtraChoices((_, edit) => { edit(values); return true; });
        var updates = new LauncherUpdateCoordinator(() => 1);
        var downloads = new LaunchExtraDownloads(updates, choices, _text, () => settings, () => true);
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        foreach (bool cancel in new[] { true, false })
        {
            string id = cancel ? "first" : "second";
            byte[] payload = Guid.NewGuid().ToByteArray();
            var file = new RepositoryExtraFile
            {
                Url = $"http://{server.LocalEndpoint}/{id}.bin",
                Name = id + ".bin",
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload))
            };
            var extra = new RepositoryExtra { Id = id, Source = new RepositoryExtraSource { Kind = "files", Files = [file] } };
            var transfer = downloads.InstallAsync(new LauncherJob("launch", repo, repo), repo, port, "",
                [(extra, port.PortDir, id)], new Dictionary<string, string>(), ct);
            using var client = await server.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            if (cancel)
            {
                if (!updates.Cancel(updates.GetSnapshots().Single(item => item.IsActive).Id))
                    throw new InvalidOperationException("Transfer cancellation rejected");
            }
            else
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                await stream.WriteAsync(payload, ct);
            }
            string path = Path.Combine(port.PortDir, file.Name);
            string? expectedHint = cancel ? _text.Get("consoleStateCancelled") : null;
            if (await transfer.WaitAsync(ct) != expectedHint || updates.GetSnapshots().Any(item => item.IsActive) ||
                values.ContainsKey(choices.ExtraStateKey(id)) == cancel ||
                (cancel ? File.Exists(path) : !File.ReadAllBytes(path).SequenceEqual(payload)))
                throw new InvalidOperationException($"Transfer mismatch {id}");
        }
        folder.Delete(true);
    }

    private async Task ReplayExtraDialogsAsync(InstalledPort port, RepositoryVersion version, CancellationToken token)
    {
        static Button? Find(DependencyObject node, string name)
        {
            if (node is Button button && button.Name == name) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); ++i)
                if (Find(VisualTreeHelper.GetChild(node, i), name) is { } child) return child;
            return null;
        }
        async Task<ContentDialog> VisibleAsync(string control = "PrimaryButton")
        {
            for (int i = 0; i < 150; ++i)
            {
                var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault();
                if (dialog is { IsLoaded: true } && Find(dialog, control) is { IsEnabled: true })
                    return dialog;
                await Task.Delay(30, token);
            }
            throw new InvalidOperationException("Missing extras dialog");
        }
        static void Press(ContentDialog dialog, string name)
        {
            var button = Find(dialog, name) ?? throw new InvalidOperationException(name);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
        }

        if (!File.Exists(LauncherPaths.SettingsFile) && !_settingsSession.TryCommit(_ => true, (_, _) => { }))
            throw new InvalidOperationException("Missing initial settings");
        int applied = 0, notified = 0;
        bool current = true;
        async Task SimulateAsync(bool stale, bool cancel)
        {
            current = true;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                await NvidiaLaunchProfile.ReviewAsync(_ =>
                {
                    current = !stale;
                    if (cancel) source.Cancel();
                    return Task.FromResult(NvidiaLaunchProfile.Choice.Apply);
                }, () => current, () =>
                {
                    applied++;
                    return Task.FromResult(new NvidiaProfileApplyResult(true, false, ""));
                }, () => throw new InvalidOperationException(), (notice, _) =>
                {
                    if (notice == NvidiaLaunchProfile.Notice.Applied) notified++;
                }, null, source.Token);
                if (cancel) throw new InvalidOperationException("Ignored cancellation");
            }
            catch (OperationCanceledException) when (cancel && !token.IsCancellationRequested) { }
        }
        await SimulateAsync(true, false);
        await SimulateAsync(false, true);
        if (applied != 0 || notified != 0) throw new InvalidOperationException("Obsolete driver request");
        await SimulateAsync(false, false);
        if (applied != 1 || notified != 1) throw new InvalidOperationException("Driver approval lost");
        async Task DismissAsync()
        {
            var settingsOwner = _settingsSession.Current;
            var prompt = NvidiaLaunchProfile.ReviewAsync(ShowNvidiaProfilePromptAsync, () => !_closed,
                () => throw new InvalidOperationException("Unexpected apply"),
                () => _settingsSession.DismissNvidiaPrompt(settingsOwner), ShowNvidiaNotice, null, token);
            Press(await VisibleAsync("CloseButton"), "CloseButton");
            await prompt.WaitAsync(token);
        }
        var owner = _settingsSession.Current;
        const string target = "fixture/correction";
        var adapter = new LauncherAdapter { Params = [new() { Key = "fps", Type = "number", Max = 60 }] };
        var projected = owner.WithIsolatedParameters(target);
        var original = owner.EffectiveParamsFor(target).Fps;
        LauncherLaunch.ReconcileParams(adapter, projected.EffectiveParamsFor(target));
        using (File.Open(LauncherPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await DismissAsync();
            if (GameLaunchPlanner.SaveCorrections(_settingsSession, owner, adapter, target) ||
                projected.EffectiveParamsFor(target).Fps != 60 || original <= 60 ||
                owner.EffectiveParamsFor(target).Fps != original || owner.Launch.DismissNvidiaProfilePrompt)
                throw new InvalidOperationException("Failed launch settings published");
        }
        await DismissAsync();
        if (!GameLaunchPlanner.SaveCorrections(_settingsSession, owner, adapter, target))
            throw new InvalidOperationException("Launch corrections retry failed");
        var stored = LauncherSettingsStore.Load(false);
        if (!stored.Launch.DismissNvidiaProfilePrompt || !owner.Launch.DismissNvidiaProfilePrompt ||
            stored.EffectiveParamsFor(target).Fps != 60 || owner.EffectiveParamsFor(target).Fps != 60)
            throw new InvalidOperationException("Missing launch preferences");
        LauncherLog.Write("modules", "launch preferences verified");
        ReplayUpdateNotice();
        await ReplayInfoHostAsync(token);
        const string repo = "fixture/rdna4";
        const string control = "ApplyUpscalerFix";
        var crash = ShowGameCrashDialogAsync("fixture", 1, "fixture", decoys: false,
            rdna4UpscalerFix: new Rdna4UpscalerCrashFix(repo, null));
        var popup = await VisibleAsync(control);
        var apply = Find(popup, control)!;
        var status = ((StackPanel)apply.Parent).Children.OfType<TextBlock>().Last();
        async Task ClickAsync(string key)
        {
            Press(popup, control);
            for (int i = 0; i < 100 && status.Text != _text.Get(key); ++i) await Task.Delay(30, token);
            if (status.Visibility != Visibility.Visible || status.Text != _text.Get(key))
                throw new InvalidOperationException("Wrong upscaler feedback " + key);
        }
        using (File.Open(LauncherPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            await ClickAsync("updatePreferenceSaveFailed");
        if (!apply.IsEnabled || _settingsSession.Current.Launch.Rdna4DisableUpscalerRepos.Contains(repo))
            throw new InvalidOperationException("Failed fix was published");
        await ClickAsync("rdna4UpscalerCrashAppliedNotice");
        if (apply.IsEnabled || !_settingsSession.Current.Launch.Rdna4DisableUpscalerRepos.Contains(repo) ||
            !LauncherSettingsStore.Load(false).Launch.Rdna4DisableUpscalerRepos.Contains(repo))
            throw new InvalidOperationException("Missing saved fix");
        popup.Hide();
        await crash.WaitAsync(token);
        LauncherLog.Write("modules", "upscaler lock and retry verified");

        const string profiled = "fixture/profile";
        const string option = LauncherLarpLaunch.DisableUpscalerProfileKey;
        var profile = new PortLaunchProfile
        {
            Pages = [new() { Sections = [new() { Options = [new() { Key = option }] }] }]
        };
        crash = ShowGameCrashDialogAsync("fixture", 1, "fixture", decoys: false,
            rdna4UpscalerFix: new Rdna4UpscalerCrashFix(profiled, profile));
        popup = await VisibleAsync(control);
        apply = Find(popup, control)!;
        status = ((StackPanel)apply.Parent).Children.OfType<TextBlock>().Last();
        var profileDraft = new Dictionary<string, string> { [option] = "false", ["draft"] = "pending" };
        _settingsSession.Current.Ui.LaunchProfiles[profiled] = profileDraft;
        await ClickAsync("updatePreferenceSaveFailed");
        if (!apply.IsEnabled || profileDraft[option] != "false" ||
            LauncherSettingsStore.Load(false).LaunchProfileFor(profiled).ContainsKey(option))
            throw new InvalidOperationException("Overwrote pending upscaler edit");
        profileDraft.Remove(option);
        await ClickAsync("rdna4UpscalerCrashAppliedNotice");
        var persisted = LauncherSettingsStore.Load(false);
        if (apply.IsEnabled || profileDraft[option] != "true" || profileDraft["draft"] != "pending" ||
            persisted.LaunchProfileFor(profiled).GetValueOrDefault(option) != "true" ||
            persisted.LaunchProfileFor(profiled).ContainsKey("draft") ||
            persisted.Launch.Rdna4DisableUpscalerRepos.Contains(profiled) ||
            !persisted.Launch.Rdna4DisableUpscalerRepos.Contains(repo))
            throw new InvalidOperationException("Profile save mixed unrelated preferences");
        popup.Hide();
        await crash.WaitAsync(token);
        LauncherLog.Write("modules", "upscaler profile isolation verified");

        var install = AskRequiredExtraAsync("runtime", RequiredExtraPrompt.Install, token, false);
        var first = await VisibleAsync();
        using (var queued = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var adopted = AskAdoptedMissingExtrasAsync("runtime", queued.Token);
            var optional = ChooseExtrasAsync(new LaunchExtraPrompt("fixture",
                [new(new RepositoryExtra { Id = "optional" }, port.PortDir, false, "optional", "fixture", 0)], []), queued.Token);
            if (adopted.IsCompleted || optional.IsCompleted) throw new InvalidOperationException("Dialog queue bypassed");
            queued.Cancel();
            foreach (Task pending in new Task[] { adopted, optional })
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(2), token); }
                catch (OperationCanceledException) when (pending.IsCanceled) { continue; }
                throw new InvalidOperationException("Queued cancellation lost");
            }
        }
        if (install.IsCompleted || first != await VisibleAsync()) throw new InvalidOperationException("Peer dismissed");
        Press(first, "PrimaryButton");
        if (await install != RequiredExtraChoice.Install) throw new InvalidOperationException("Install mapping");
        foreach (var (prompt, name, expected) in new[]
        {
            (RequiredExtraPrompt.Retry, "SecondaryButton", RequiredExtraChoice.ContinueOnce),
            (RequiredExtraPrompt.Retry, "PrimaryButton", RequiredExtraChoice.Install),
            (RequiredExtraPrompt.Integrity, "CloseButton", RequiredExtraChoice.Cancel)
        })
        {
            var request = AskRequiredExtraAsync("runtime", prompt, token, true);
            var dialog = await VisibleAsync();
            if (prompt == RequiredExtraPrompt.Integrity && !string.IsNullOrEmpty(dialog.SecondaryButtonText))
                throw new InvalidOperationException("Integrity bypass");
            Press(dialog, name);
            if (await request != expected) throw new InvalidOperationException("Prompt mapping " + name);
        }

        port.Source = "adopt";
        var required = new LaunchRequiredExtras(new LauncherUpdateCoordinator(() => 1),
            new LaunchExtraChoices((_, _) => throw new InvalidOperationException()), () => new LauncherSettings(),
            _text, Localized, () => false, (_, _) => throw new InvalidOperationException(),
            AskAdoptedMissingExtrasAsync, AskRequiredExtraAsync, _ => throw new InvalidOperationException(),
            _ => { }, () => { });
        var confirm = required.EnsureAsync(new LauncherJob("launch", port.Repo, port.Repo), port, port.Repo,
            new RequiredExtraPolicy(), token, version, new VersionContractContext { InstallDir = port.PortDir },
            false, (_, _) => throw new InvalidOperationException());
        Press(await VisibleAsync(), "PrimaryButton");
        if (!await confirm || Directory.EnumerateFileSystemEntries(port.PortDir).Any())
            throw new InvalidOperationException("Adoption changed files");
    }

    private async Task ReplayExtrasAsync(CancellationToken token)
    {
        const string repo = "fixture/extras";
        var settings = new LauncherSettings();
        var port = new InstalledPort { Repo = repo, Version = "1" };
        settings.Installed[repo] = port;
        var current = LaunchTarget.Watch(port, () => settings);
        var updates = new LauncherUpdateCoordinator(() => 1);
        int writes = 0;
        var choices = new LaunchExtraChoices((_, _) => { writes++; return false; });
        var downloads = new LaunchExtraDownloads(updates, choices, _text, () => settings, current);
        Task<string?> pending;
        using (await updates.AcquireSlotAsync(token))
        {
            pending = downloads.InstallAsync(new LauncherJob("launch", repo, repo), repo, port, "",
                [(new RepositoryExtra { Id = "a" }, "", "A"), (new RepositoryExtra { Id = "b" }, "", "B")],
                new Dictionary<string, string>(), token);
            if (pending.IsCompleted || updates.GetSnapshots().Count != 2)
                throw new InvalidOperationException("Downloads did not queue");
            port.Version = "2";
        }
        if (await pending.WaitAsync(TimeSpan.FromSeconds(5), token) != null || writes != 0 ||
            updates.GetSnapshots().Any(item => item.IsActive || !item.IsCancelled))
            throw new InvalidOperationException("Obsolete download published");
        using (await updates.AcquireSlotAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token)) { }

        port.PortDir = Directory.CreateTempSubdirectory().FullName;
        var version = RepositoryCatalog.Parse("""
            [{"repo":"fixture/extras","versions":[{"name":"v","executable":{"assetId":"a","fileName":"a.zip","sizeBytes":1},
              "extras":[{"id":"runtime","target":"{installDir}","required":true,"source":{"kind":"files","files":[
              {"url":"https://example.invalid/run.dll","sha256":"0000000000000000000000000000000000000000000000000000000000000000"}]}}]}]}]
            """).Find(repo)!.Versions.Single();
        int stopped = 0;
        var required = new LaunchRequiredExtras(updates, choices, () => settings, _text, (_, id) => id,
            () => false, (_, _) => throw new InvalidOperationException(), (_, _) => Task.FromResult(false),
            (_, _, _, _) => Task.FromResult(RequiredExtraChoice.Install),
            _ => throw new InvalidOperationException("stage probe"), _ => { }, () => stopped++);
        try
        {
            await required.EnsureAsync(new LauncherJob("launch", repo, repo), port, repo, new RequiredExtraPolicy(),
                token, version, new VersionContractContext { InstallDir = port.PortDir }, false, (_, _) => Task.FromResult(true));
            throw new InvalidOperationException("Stage failure missing");
        }
        catch (InvalidOperationException ex) when (ex.Message == "stage probe" && stopped == 1)
        {
            await ReplayExtraDialogsAsync(port, version, token);
        }
        finally { Directory.Delete(port.PortDir); }
    }

    private async Task ReplayWarmupAsync(CancellationToken token)
    {
        bool previousScreen = _launchLoadingScreenOpen;
        var previousVisibility = ThemePlayback.Visibility;
        bool previousTabStop = ThemePlayback.IsTabStop;
        try
        {
            foreach (bool theme in new[] { false, true })
            {
                _launchLoadingScreenOpen = theme;
                var button = theme ? ThemeSkipShaderButton : SkipShaderButton;
                var other = theme ? SkipShaderButton : ThemeSkipShaderButton;
                using var stage = new ShaderCancellation(token, default, required: false);
                ShowShaderSkip(stage.Skip);
                if (button.Visibility != Visibility.Visible || !button.IsEnabled ||
                    other.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Wrong precompile skip surface");
                if (theme)
                {
                    ThemePlayback.Visibility = Visibility.Visible;
                    ThemePlayback.IsTabStop = true;
                    Root.UpdateLayout();
                    if (!ThemePlayback.Focus(FocusState.Programmatic) || !TryCycleShaderFocus() ||
                        button.FocusState == FocusState.Unfocused || !TryCycleShaderFocus() ||
                        ThemePlayback.FocusState == FocusState.Unfocused)
                        throw new InvalidOperationException("Skipped the theme button in keyboard navigation");
                    using (EnterPreLaunchDialogScope())
                        if (TryCycleShaderFocus()) throw new InvalidOperationException("Stole focus from a dialog");
                }
                SkipShader_Click(button, new RoutedEventArgs());
                ShowShaderSkip(null);
                if (!stage.CanContinue || button.Visibility != Visibility.Collapsed || _skipShader != null || TryCycleShaderFocus())
                    throw new InvalidOperationException("Skip action outlived its compiler");
            }
        }
        finally
        {
            ShowShaderSkip(null);
            ThemePlayback.IsTabStop = previousTabStop;
            ThemePlayback.Visibility = previousVisibility;
            _launchLoadingScreenOpen = previousScreen;
        }
        const string repo = "fixture/darner";
        var settings = new LauncherSettings { ShaderRoot = Directory.CreateTempSubdirectory().FullName };
        settings.Precompile.OnLaunch = true;
        var port = new InstalledPort { Repo = repo, Version = "1" };
        settings.Installed[repo] = port;
        var job = new LauncherJob("launch", repo, repo);
        settings.Precompile.CacheMode = "perPort";
        var access = _settingsSession with { Read = () => settings };
        var contract = new RepositoryVersion { Name = port.Version, ShaderCache = new() { Supported = true, Precompile = new() } };
        settings.MarkPrecompileUnsupported(repo, port.Version);
        var refused = _launchWrites with { SetPrecompileUnsupported = (_, _, _, _) => false };
        var updated = new ShaderPreflight((_, _) => contract, (_, _, _, _) => false);
        var retry = updated.BeforeExtras(job, settings, port, null, access, refused);
        if (!settings.IsPrecompileUnsupported(repo, port.Version) || !retry.Supported || retry.Translated || !retry.Pending)
            throw new InvalidOperationException("Stale unsupported mark hid required shader translation");
        settings.Precompile.Unsupported.Clear();
        settings.Precompile.SetSkipOnLaunch(repo, true);
        var optedOut = updated.BeforeExtras(job, settings, port, null, access, refused);
        if (!optedOut.Supported || optedOut.Pending || updated.AfterExtras(optedOut, job, settings, port, refused)
            || settings.IsShaderCompiled(repo, port.Version) || settings.IsPrecompileUnsupported(repo, port.Version))
            throw new InvalidOperationException("Per-repository opt-out changed shader capability or completion");
        var required = new RepositoryVersion
        {
            Name = "2", ShaderCache = new() { Supported = true, Precompile = new() { RequireBeforeLaunch = true } }
        };
        if (!ShaderPreflight.AutoEnabled(settings, repo, "2", required) ||
            !ShaderPreflight.AutoEnabled(settings, "other/port", "1", contract))
            throw new InvalidOperationException("Opt-out affected a required version or another port");
        settings.Precompile.SetSkipOnLaunch(repo, false);
        settings.Precompile.OnLaunch = false;
        if (updated.BeforeExtras(job, settings, port, null, access, refused) is { Auto: true } or { Pending: true })
            throw new InvalidOperationException("Global opt-out started automatic precompilation");
        settings.Precompile.OnLaunch = true;
        int writes = 0;
        bool allow = false;
        var probe = new ShaderPreflight((_, _) => null, (owner, id, version, path) =>
        {
            writes++;
            if (allow) owner.MarkPipelineWarmed(id, version, path);
            return allow;
        });
        var dirs = probe.PrecompileDirectories(settings, repo);
        Directory.CreateDirectory(dirs.Pipelines);
        string index = Path.Combine(dirs.Pipelines, LauncherPipelineWarmup.IndexFile);
        File.WriteAllText(index, "first");
        File.WriteAllText(Path.Combine(dirs.Pipelines, LauncherPipelineWarmup.DoneFile), "done");
        bool Pending() => probe.PipelineWarmupPending(job, settings, repo, port.Version);
        if (Pending() || settings.IsPipelineWarm(repo, port.Version, dirs.Pipelines) || writes != 1)
            throw new InvalidOperationException("Rejected warmup marker was published");
        allow = true;
        if (Pending() || Pending() || writes != 2) throw new InvalidOperationException("Warm cache not reused");
        LauncherPipelineWarmup.MarkIncomplete(dirs.Cache, false, true);
        if (!Pending()) throw new InvalidOperationException("Interrupted warmup ignored");
        LauncherPipelineWarmup.ClearIncomplete(dirs.Cache);
        foreach (bool translated in new[] { true, false })
        {
            var stages = new LaunchStages(false, false, false, "");
            if (translated) settings.MarkShaderCompiled(repo, port.Version);
            else settings.Precompile.Compiled.Clear();
            var adapter = new LauncherAdapter { Preload = new() { Exe = "fixture.exe" } };
            var before = probe.BeforeExtras(job, settings, port, adapter, access, _launchWrites);
            if (!before.Supported || before.Translated != translated || before.Pending == translated)
                throw new InvalidOperationException("Unexpected pre-extras decision");
            var step = await stages.PrepareAsync(() => false, _ => Task.FromResult(true), _ => Task.FromResult(true),
                () => throw new InvalidOperationException(), () => Task.FromResult(true), () =>
                {
                    File.AppendAllText(index, "added");
                    return Task.FromResult(true);
                }, () =>
                {
                    if (!probe.AfterExtras(before, job, settings, port, _launchWrites) || writes != 2)
                        throw new InvalidOperationException("Stale completion hid new pipelines");
                    return Task.FromResult((PrecompileOutcome.Succeeded, translated));
                }, token);
            if (step != (translated ? LaunchStep.Ready : LaunchStep.Compiled))
                throw new InvalidOperationException("Incorrect manual precompile step");
        }
    }

    private async Task ReplayDeploymentAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_modules.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        var ui = _settingsSession.Current.Ui;
        var saved = (ui.SelectedRepo, ui.SelectedVersion);
        var revision = _settingsSession.ReadDiskRevision();
        foreach (var (repo, peer) in new[] { ("probe-a", "probe-b"), ("probe-b", "probe-a") })
        {
            var guard = new LaunchSelectionGuard(() => new(repo, "1"), saved);
            var job = new LauncherJob("launch", repo, repo);
            int starts = 0;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<InstalledPort?> Install(bool current) => EnsureInstalledAsync(job, repo, "1",
                new RequiredExtraPolicy(), cancel.Token, () => starts++, () => current, guard);
            if (await Install(false) != null || starts != 0)
                throw new InvalidOperationException("Obsolete deployment started");
            using (await _updateCoordinator.AcquireRepoWriteLockAsync(repo, token))
            {
                var pending = Install(true);
                try
                {
                    if (pending.IsCompleted || starts != 1)
                        throw new InvalidOperationException("Deployment did not wait for lock");
                    using var other = await _updateCoordinator.AcquireRepoWriteLockAsync(peer, token);
                }
                finally { cancel.Cancel(); }
                try
                {
                    await pending.WaitAsync(token);
                    throw new InvalidOperationException("Cancelled deployment completed");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && pending.IsCanceled) { }
            }
            using var again = await _updateCoordinator.AcquireRepoWriteLockAsync(repo, token);
            var current = _settingsSession.Current.Ui;
            if ((current.SelectedRepo, current.SelectedVersion) != saved || revision != _settingsSession.ReadDiskRevision())
                throw new InvalidOperationException("Cancelled deployment changed settings");
        }
        var settings = new LauncherSettings();
        bool Needs(string? repo, string version = "", bool? required = null) =>
            LaunchAvailability.NeedsDirectory(settings, repo, version, (_, _) => required);
        var probeDirectory = Directory.CreateTempSubdirectory();
        try
        {
            settings.Ui.CustomRepositoryExecutable = System.IO.Path.Combine(probeDirectory.FullName, "larp.exe");
            var local = LaunchAvailability.Local.Capture(settings);
            var checks = new LaunchAvailability.LocalChecks();
            checks.Refresh(LauncherLocalRepository.Id);
            var pendingCheck = new TaskCompletionSource<(bool, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var click = checks.CheckAsync(true, () => local, default, (_, _) => pendingCheck.Task);
            if (await checks.CheckAsync(true, () => local, default) != null)
                throw new InvalidOperationException("Repeated click accepted");
            checks.Refresh("different");
            checks.Refresh(LauncherLocalRepository.Id);
            pendingCheck.SetResult((true, false));
            if (await click != null || await checks.CheckAsync(true, () => local, default) is null ||
                await checks.CheckAsync(true, () => local, new CancellationToken(true)) != null)
                throw new InvalidOperationException("Stale local click or failed retry");
            if ((await local.ProbeAsync(default)).Exists) throw new InvalidOperationException("Missing local port");
            File.WriteAllText(local.Path, "");
            File.WriteAllText(System.IO.Path.Combine(probeDirectory.FullName, "shader_tune_table.json"), "{}");
            if (await local.ProbeAsync(default) != (true, true)) throw new InvalidOperationException("Standalone detection");
            settings.Ui.CustomRepositoryArguments = ["--help"];
            var manual = LaunchAvailability.Local.Capture(settings);
            if (manual == local || await manual.ProbeAsync(default) != (true, false))
                throw new InvalidOperationException("Explicit local arguments");
            settings.Ui.CustomRepositoryExecutable = "";
            if (manual == LaunchAvailability.Local.Capture(settings)) throw new InvalidOperationException("Changed local path");
            try
            {
                await manual.ProbeAsync(new CancellationToken(true));
                throw new InvalidOperationException("Cancelled local probe");
            }
            catch (OperationCanceledException) { }
        }
        finally { probeDirectory.Delete(true); }
        settings.Ui.CustomRepositoryArguments = ["--help"];
        if (!Needs(null) || Needs(LauncherLocalRepository.Id))
            throw new InvalidOperationException("Custom launch directory policy");
        settings.DeployRoot = System.IO.Path.GetTempPath();
        if (Needs("probe", "new")) throw new InvalidOperationException("Standalone deployment blocked");
        var blocked = new RepositoryVersion { Name = "old", Requirement = new("99", "", false) };
        var catalog = new RepositoryCatalog { Repositories = [
            new RepositoryRecord { Repo = "probe", Versions = [blocked, new RepositoryVersion { Name = "new" }] }
        ] };
        RepositoryVersion? Blocked(string version) => LaunchAvailability.BlockedVersion(settings, catalog, "probe", version);
        if (Blocked("") != null || Blocked("OLD") != blocked) throw new InvalidOperationException("Catalog fallback");
        settings.Installed["probe"] = new InstalledPort { Repo = "probe", Version = "old" };
        if (Blocked("") != blocked || Blocked("new") != null || !Needs("probe") || Needs("probe", "", false))
            throw new InvalidOperationException("Installed launch policy");
        try
        {
            foreach (bool generated in new[] { true, false })
            {
                var metrics = GameRunReporting.ConvertSample(new BenchmarkTelemetryPayload
                {
                    RunId = Guid.NewGuid(), LauncherVersion = "fixture", CaptureStatus = "ok",
                    PresentedAvgFps = generated ? 120 : null, AvgFps = 60, Low1Fps = 48, EarlyAvgFps = 58,
                    LateAvgFps = 62, Resolution = "1920x1080", FrameGenType = "unknown", Upscaler = "a/b"
                });
                if (metrics.Resolution != "1920x1080" || metrics.FrameGeneration != null || metrics.Upscaler != null ||
                    (generated ? metrics is not { Presented: 120, Fps: null, Low: null, Early: null, Late: null }
                               : metrics is not { Presented: null, Fps: 60, Low: 48, Early: 58, Late: 62 }))
                    throw new InvalidOperationException("Invalid report conversion");
            }
            await ReplayProtocolScanAsync(token);
            await ReplaySummaryAsync();
            await ReplayServersAsync();
            await ReplayConsentAsync();
            await ReplayScoutSyncAsync();
            await ReplayMemoryAsync(token);
            await ReplayExtrasAsync(token);
            await ReplayTransferAsync(token);
            await ReplayWarmupAsync(token);
            ReplayLaunchPlan();
            ReplaySettingsWrites();
        }
        catch (InvalidOperationException error)
        {
            LauncherLog.Write("modules", $"Warmup replay failed: {error.Message}");
            throw;
        }
        LauncherLog.Write("modules", "Warmup replay passed");
        await PortBatchReplay.RunAsync(token);
    }
}

internal static class PortBatchReplay
{
    internal static async Task RunAsync(CancellationToken token)
    {
        foreach (bool offline in new[] { true, false })
        foreach (string catalogCase in new[] { "fresh", "late", "cancel" })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var snapshot = new PublishedSnapshot<RepositoryCatalog>();
            var result = new RepositoryCatalog();
            var replacement = new RepositoryCatalog();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int local = 0, remote = 0;
            var source = new LaunchCatalog(() => offline, async _ =>
            {
                local++;
                await gate.Task;
                return result;
            }, async (_, _) =>
            {
                remote++;
                await gate.Task;
                return (new(result, true, false, false, null), new(false, true, false, 0, null));
            });
            var refresh = source.RefreshAsync(snapshot, new LauncherJob("launch", catalogCase), stop.Token, true);
            if (catalogCase == "late") snapshot.Current = replacement;
            if (catalogCase == "cancel") stop.Cancel();
            gate.SetResult();
            try { await refresh.WaitAsync(token); }
            catch (OperationCanceledException) when (catalogCase == "cancel" && !token.IsCancellationRequested) { }
            if (snapshot.Current != (catalogCase == "late" ? replacement : catalogCase == "fresh" ? result : null) ||
                refresh.IsCanceled != (catalogCase == "cancel") || local != (offline ? 1 : 0) || local + remote != 1)
                throw new InvalidOperationException($"Catalog race: {offline} {catalogCase}");
        }
        var ports = new LauncherPortOperation();
        var queue = new LauncherUpdateCoordinator(() => 1);
        bool online = true;
        int accesses = 0;
        Exception Unexpected()
        {
            accesses++;
            return new InvalidOperationException("Unexpected repository access");
        }
        var registration = new LauncherRepositoryRegistration((_, _) => throw Unexpected(),
            () => throw Unexpected(), () => throw Unexpected(), (_, _) => throw Unexpected(),
            _ => throw Unexpected(), (_, _, _, _) => throw Unexpected());
        using var modules = new ModuleManager(_ => accesses++);
        var reports = new OperationReports(modules.Core, () => throw Unexpected(), () => throw Unexpected(),
            () => throw Unexpected());
        var batch = new PortUpdateBatch(reports, ports, queue, new LauncherJobManager(), registration,
            key => key, _ => { }, () => true, () => true, () => online);
        var pending = new UpdateCheckResult { Updates = [new() { Repo = "probe", LatestVersion = "1" }] };
        Task<PortUpdateBatch.Outcome> operation;
        using (await queue.AcquireSlotAsync(token))
        {
            operation = batch.ApplyAsync(["probe", "PROBE"], pending, true, token,
                (_, _, _) => { }, (_, _, _) => throw Unexpected(), (_, _, _, _, _) => throw Unexpected());
            if (!ports.IsBusy || operation.IsCompleted || queue.GetSnapshots() is not [{ IsQueued: true, Subtitle: "1" }])
                throw new InvalidOperationException("Port queue not occupied");
            online = false;
        }
        var outcome = await operation.WaitAsync(TimeSpan.FromSeconds(4), token);
        using var exclusive = ports.TryEnter();
        using var next = await queue.AcquireSlotAsync(token).WaitAsync(TimeSpan.FromSeconds(4), token);
        if (outcome != default || accesses != 0 || exclusive == null || queue.IsRepoUpdating("probe") ||
            queue.GetSnapshots() is not [{ IsCancelled: true, IsActive: false }])
            throw new InvalidOperationException("Port cancellation leaked state");
        LauncherLog.Write("modules", "port batch passed");
    }
}
#endif
