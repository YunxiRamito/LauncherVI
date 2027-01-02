#if MODULE_FAULT_TESTS
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OverlayMount = LauncherVI.MainWindow.OverlayMount;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ProbeDanmakuReloadAsync()
    {
        var host = _pluginHost!;
        var token = _modules.Widgets.Token;
        async Task WaitFor(Func<bool> condition, string step)
        {
            for (int i = 0; i < 240 && !condition(); i++) await Task.Delay(100, token);
            if (!condition()) throw new InvalidOperationException(step);
            LauncherLog.Write("modules", $"Danmaku reload: {step}");
        }
        bool Visible() => host.DanmakuWidget is { Worker: null, Instance: null, Enabled: true,
            OverlayProvider: LauncherV.Danmaku.DanmakuComponent { ToggleButton: { } button } } &&
            ReferenceEquals(DanmakuButtonHost.Content, button) && button is
                { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible, ActualWidth: > 0, Opacity: > 0 } &&
            DanmakuButtonHost is { IsHitTestVisible: true, Opacity: > 0 } &&
            DanmakuSeparator.Visibility == Visibility.Visible && HomeDanmakuHost.Children.Count == 1;
        static void Click(Button button) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
        async Task ExerciseAsync()
        {
            await WaitFor(Visible, "native button");
            var button = (Button)DanmakuButtonHost.Content;
            var box = OverlayLayoutBounds(button);
            var account = OverlayLayoutBounds(GreetingAvatarButton);
            LauncherLog.Write("modules", $"Danmaku dock scale={button.XamlRoot.RasterizationScale}, {box}, account {account}");
            if (box.Width < 30 || box.Height < 30 || box.Left < 0 || box.Bottom > ScaledContent.ActualHeight ||
                box.Right > account.Left || Math.Abs(box.Top + box.Height / 2 - account.Top - account.Height / 2) > 2)
                throw new InvalidOperationException("Native dock outside account row");
            Click(button);
            await WaitFor(() => FindOverlayFocusTarget(HomeDanmakuHost, "DanmakuSendInput") is TextBox { ActualWidth: > 0 },
                "native editor");
            Click(button);
            await WaitFor(() => FindOverlayFocusTarget(HomeDanmakuHost, "DanmakuSendInput") is null, "editor closed");
        }
        const string preference = "plugin:com.launcher.danmaku:enabled";
        await ExerciseAsync();
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_BADGE_CPU") == "1")
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            await Task.Delay(5000, token);
            UpdateGreetingProfile("Offline", 1);
            NicknameText.Text = "Offline";
            foreach (bool reduceMotion in new[] { true, false, true })
            {
                GreetingRankBadge.DataContext = new LauncherRankBadgeData("owner", "站长", null, false, reduceMotion);
                FitGreetingBadge();
                await Task.Delay(1500, token);
                if (GreetingRankBadge.ActualWidth == 0 || GreetingRankBadge.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Missing test badge");
                var start = process.TotalProcessorTime;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(5500, token);
                double cores = (process.TotalProcessorTime - start).TotalSeconds / clock.Elapsed.TotalSeconds;
                LauncherLog.Write("modules", $"Badge CPU motion={!reduceMotion} cores={cores:F3}");
            }
            GreetingRankBadge.DataContext = null;
            UpdateGreetingProfile(null, null);
            FitGreetingBadge();
        }
        PreferencesPane.RefreshWidgetsPage();
        var toggle = (ToggleSwitch)PreferencesPane.FindName("WidgetDanmakuToggle");
        void Toggle(bool enabled)
        {
            if (!toggle.IsEnabled || toggle.IsOn == enabled) throw new InvalidOperationException("Unexpected switch state");
            toggle.IsOn = enabled;
            if (host.DanmakuWidget?.Enabled != enabled) throw new InvalidOperationException("Toggle failed");
        }
        for (int i = 0; i < 2; i++)
        {
            var old = (Button)DanmakuButtonHost.Content;
            Toggle(false);
            await WaitFor(() => !old.IsLoaded && DanmakuButtonHost.Content == null &&
                HomeDanmakuHost.Children.Count == 0 && DanmakuSeparator.Visibility == Visibility.Collapsed &&
                !host.GetPreference(preference, true), "native widget detached");
            _overlayPanelsOpen = true;
            ApplyOverlayVisibility();
            Toggle(true);
            await Task.Delay(100, token);
            if (DanmakuButtonHost.IsHitTestVisible || !host.GetPreference(preference, false))
                throw new InvalidOperationException("Widget enabled behind settings");
            _overlayPanelsOpen = false;
            ApplyOverlayVisibility();
            await ExerciseAsync();
            if (ReferenceEquals(old, DanmakuButtonHost.Content)) throw new InvalidOperationException("Stale button");
        }
        LauncherLog.Write("modules", "Danmaku reload passed");
    }
}

internal sealed class OverlayReplay(
    CancellationToken token, LauncherPluginHost plugins, LauncherThemePackStore store, Func<bool> installedTheme, IReadOnlyList<OverlayMount> mounts, Action<OverlayMount> remount,
    Func<bool> restartOverlay,
    Func<object?> content, Func<FrameworkElement> surface, Func<FrameworkElement?> widgets,
    FrameworkElement controls, FrameworkElement greeting, Action refreshSurface)
{
    internal async Task RunAsync()
    {
        try { await ReplayAsync(); }
        catch (InvalidOperationException ex)
        {
            LauncherLog.Write("modules", $"Overlay replay failed {ex.StackTrace}");
            throw;
        }
    }

    private async Task ReplayAsync()
    {
        OverlayMount? Current() => mounts.SingleOrDefault(m => m.Plugin.IsDanmakuWidget);
        async Task<OverlayMount> LoadedAsync()
        {
            for (int i = 0; i < 100; i++)
            {
                if (Current() is { Element.IsLoaded: true } loaded)
                {
                    if (loaded.Plugin.Worker != null || loaded.Plugin.OverlayProvider is not LauncherV.Danmaku.DanmakuComponent)
                        throw new InvalidOperationException("Expected the built-in component");
                    return loaded;
                }
                await Task.Delay(100, token);
            }
            throw new InvalidOperationException("Danmaku did not mount");
        }

        var old = await LoadedAsync();
        remount(old);
        var next = await LoadedAsync();
        old.Context.SetHitTestVisible(!old.WantsHitTest);
        old.Context.SetOverlayVisible(old.HiddenByPlugin);
        bool hit = next.WantsHitTest;
        next.Context.SetHitTestVisible(!hit);
        if (old.Element.IsLoaded || ReferenceEquals(old.Element, next.Element) ||
            old.Context.HitTestRequested != null || old.Context.VisibleRequested != null ||
            old.Context.SoundRequested != null || next.WantsHitTest == hit)
            throw new InvalidOperationException("Overlay remount failed");
        next.Context.SetHitTestVisible(hit);
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_REMOTE") == "1")
        {
            OverlayMount? Remote() => mounts.SingleOrDefault(m => m.Plugin.Manifest.Id == "probe.overlay");
            async Task WaitAsync(Func<bool> ready, [System.Runtime.CompilerServices.CallerArgumentExpression("ready")] string stage = "")
            {
                for (int i = 0; i < 100; i++)
                {
                    if (ready()) return;
                    await Task.Delay(100, token);
                }
                LauncherLog.Write("modules", "overlay timeout " + stage + " " +
                    ((Remote()?.Element as Microsoft.UI.Xaml.Controls.Border)?.Child as Microsoft.UI.Xaml.Controls.Button)?.Content);
                throw new InvalidOperationException("Worker overlay probe timed out");
            }
            await WaitAsync(() => Remote() is { Element.IsLoaded: true, WantsHitTest: true });
            Microsoft.UI.Xaml.Controls.Button? StageButton() =>
                (content() as Microsoft.UI.Xaml.Controls.Border)?.Child as Microsoft.UI.Xaml.Controls.Button;
            await WaitAsync(() => StageButton()?.Content?.ToString() is "initial" or "refreshed");
            if (controls.IsHitTestVisible || greeting.IsHitTestVisible ||
                greeting.RenderTransform is not TranslateTransform { X: 17, Y: 13 })
                throw new InvalidOperationException("Surface edit state");
            var oldStage = surface();
            var previousButton = StageButton();
            refreshSurface();
            await WaitAsync(() => StageButton() is { IsLoaded: true, Content: "refreshed" } current &&
                !ReferenceEquals(previousButton, current));
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(StageButton()!)).Invoke();
            await WaitAsync(() => System.IO.File.Exists(System.IO.Path.Combine(LauncherPaths.DataDir, "shared-command")));
            await Task.Delay(350, token);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(StageButton()!)).Invoke();
            await WaitAsync(() => !oldStage.IsLoaded && widgets() is { IsLoaded: true }
                && ReferenceEquals(content(), widgets()));
            if (!controls.IsHitTestVisible || !greeting.IsHitTestVisible ||
                greeting.RenderTransform is TranslateTransform { X: 17, Y: 13 })
                throw new InvalidOperationException("Surface state leaked");
            async Task ThemeAsync(string step, bool granted, bool installed)
            {
                const string target = "probe.target";
                plugins.SetPluginCapabilityWithResult(target, PluginCapabilities.ThemeOverride, granted);
                plugins.ExecuteCommand(target, "theme-test", step);
                var marker = System.IO.Path.Combine(LauncherPaths.DataDir, $"theme-{step}-{granted}");
                await WaitAsync(() => System.IO.File.Exists(marker) && new System.IO.FileInfo(marker).Length > 0);
                if (System.IO.File.ReadAllText(marker) == Environment.ProcessId.ToString())
                    throw new InvalidOperationException("Expected independent theme worker");
                var root = System.IO.Path.Combine(LauncherPaths.DataDir, "theme-store", "worker-theme");
                if (System.IO.Directory.Exists(root) != installed)
                    throw new InvalidOperationException("Unexpected theme directory after " + step);
                await WaitAsync(() => installedTheme() == installed);
            }
            async Task InterruptAsync(string step)
            {
                const string target = "probe.target";
                plugins.SetPluginCapabilityWithResult(target, PluginCapabilities.ThemeOverride, true);
                var worker = plugins.Plugins.Single(p => p.Manifest.Id == target).Worker!;
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                store.AfterFirstWrite = async ct =>
                {
                    started.SetResult();
                    try { await Task.Delay(8000, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        canceled.SetResult();
                        throw;
                    }
                };
                try
                {
                    plugins.ExecuteCommand(target, "theme-test", step);
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    if (step == "exit")
                        System.IO.File.WriteAllText(System.IO.Path.Combine(LauncherPaths.DataDir, "exit-during-extraction"), "go");
                    else if (step == "global") plugins.SetAllowThemeOverrides(false);
                    else plugins.SetPluginCapabilityWithResult(target, PluginCapabilities.ThemeOverride, false);
                    await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    string root = System.IO.Path.Combine(LauncherPaths.DataDir, "theme-store");
                    await WaitAsync(() => !System.IO.Directory.EnumerateDirectories(root, ".staging-*").Any());
                    if (step == "exit") await WaitAsync(() => worker.Lifetime.IsCancellationRequested);
                    else await WaitAsync(() => System.IO.File.Exists(System.IO.Path.Combine(LauncherPaths.DataDir, $"theme-{step}-False")));
                    if (installedTheme() || System.IO.Directory.Exists(System.IO.Path.Combine(root, "worker-theme")))
                        throw new InvalidOperationException("Interrupted theme published");
                    LauncherLog.Write("modules", "theme extraction canceled and cleaned " + step);
                }
                finally
                {
                    store.AfterFirstWrite = null;
                    if (step == "global") plugins.SetAllowThemeOverrides(true);
                }
            }
            await InterruptAsync("revoke");
            await InterruptAsync("global");
            await ThemeAsync("install", true, true);
            await ThemeAsync("denied", false, true);
            await ThemeAsync("remove", true, false);
            await InterruptAsync("exit");
            LauncherLog.Write("modules", "worker theme install, revoke and removal passed");
            var disabled = new Microsoft.UI.Xaml.Controls.Button { IsEnabled = false };
            using (var shell = new SurfaceShellBinding(new Grid(), new Grid(), disabled))
                shell.SetInteractive(false);
            if (disabled.IsEnabled) throw new InvalidOperationException("Business state overwritten");
            var remote = Remote()!;
            var border = (Microsoft.UI.Xaml.Controls.Border)remote.Element;
            var button = () => border.Child as Microsoft.UI.Xaml.Controls.Button;
            await WaitAsync(() => button()?.Content?.ToString()?.StartsWith("worker:") == true);
            remote.ProbeGeometry = true;
            for (int i = 1; i <= 100; i++)
                remote.Context.UpdateGeometry(i, 200, 1, new Windows.Foundation.Rect(1, 2, 30, 40));
            await WaitAsync(() => button()?.Content?.ToString() == "worker:100:30");
            remote.Context.UpdateGeometry(0, 200, 1);
            await WaitAsync(() => remote.HiddenByPlugin);
            remote.Context.UpdateGeometry(500, 200, 1);
            await WaitAsync(() => !remote.HiddenByPlugin && button()?.Content?.ToString() == "worker:500:0");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button()!)).Invoke();
            await WaitAsync(() => !remote.WantsHitTest && button()?.Content?.ToString() == "clicked");
            foreach (int width in new[] { 601, 602 })
            {
                if (width == 602)
                {
                    if (!restartOverlay()) throw new InvalidOperationException("Overlay restart");
                    await WaitAsync(() => Remote() is { Element.IsLoaded: true, WantsHitTest: true });
                    remote = Remote()!;
                    remote.ProbeGeometry = true;
                }
                if (remote.Plugin.Worker == null) throw new InvalidOperationException("Missing worker");
                remote.Context.UpdateGeometry(width, 201, 1, new Windows.Foundation.Rect(1, 2, 47, 40));
                await WaitAsync(() => Remote() == null && !remote.Element.IsLoaded);
                if (!next.Element.IsLoaded) throw new InvalidOperationException("Overlay peer lost");
            }
        }
        LauncherLog.Write("modules", "overlay remount passed");
    }
}
#endif
