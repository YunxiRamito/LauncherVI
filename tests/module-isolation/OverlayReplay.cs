#if MODULE_FAULT_TESTS
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OverlayMount = LauncherVI.MainWindow.OverlayMount;
using Rect = Windows.Foundation.Rect;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ProbeDanmakuReloadAsync()
    {
        var host = _pluginHost!;
        var token = _modules.Widgets.Token;
        string stall = System.IO.Path.Combine(LauncherPaths.DataDir, "stall-danmaku");
        async Task WaitFor(Func<bool> condition, string step)
        {
            for (int i = 0; i < 240 && !condition(); i++) await Task.Delay(100, token);
            if (!condition()) throw new InvalidOperationException(step);
            LauncherLog.Write("modules", $"Danmaku reload: {step}");
        }
        bool Visible() => _overlayMounts.Any(m => m.Plugin == host.DanmakuWidget &&
            m.Plugin.Worker is { PresentedFrames: > 0 } && m.Element is Border
            { IsLoaded: true, Visibility: Visibility.Visible, Child: Grid grid } &&
            grid.Children[1] is Button { Visibility: Visibility.Visible, ActualWidth: > 0 }) &&
            DanmakuSeparator.Visibility == Visibility.Visible;
        bool Detached() => !_overlayMounts.Any(m => m.Plugin.IsDanmakuWidget) &&
            DanmakuSeparator.Visibility == Visibility.Collapsed;
        const string preference = "plugin:com.launcher.danmaku:enabled";
        await WaitFor(Visible, "first frame");
        PreferencesPane.RefreshWidgetsPage();
        var toggle = (ToggleSwitch)PreferencesPane.FindName("WidgetDanmakuToggle");
        void Toggle(bool enabled)
        {
            if (!toggle.IsEnabled || toggle.IsOn == enabled) throw new InvalidOperationException("Unexpected switch state");
            toggle.IsOn = enabled;
            if (host.DanmakuWidget?.Enabled != enabled) throw new InvalidOperationException("Toggle failed");
        }
        foreach (bool timeout in new[] { false, true })
        {
            var old = host.DanmakuWidget;
            Toggle(false);
            await Task.Delay(1000, token);
            if (!Detached() || old?.Worker != null) throw new InvalidOperationException("Stale worker");
            if (timeout) System.IO.File.WriteAllText(stall, "");
            Toggle(true);
            var started = host.DanmakuWidget;
            await WaitFor(Visible, timeout ? "recovered" : "reopened");
            if (host.DanmakuWidget == old || timeout && (System.IO.File.Exists(stall) || started == host.DanmakuWidget))
                throw new InvalidOperationException("Expected a new session");
        }
        Toggle(false);
        System.IO.File.WriteAllText(stall, "");
        Toggle(true);
        await WaitFor(() => !System.IO.File.Exists(stall), "first stall");
        System.IO.File.WriteAllText(stall, "");
        await WaitFor(() => !System.IO.File.Exists(stall), "retry stalled");
        await WaitFor(() => host.DanmakuWidget is { Enabled: false, UserDisabled: false, Worker: null } &&
            !toggle.IsOn && Detached() && host.GetPreference(preference, false), "retry exhausted");
        await Task.Delay(1500, token);
        Toggle(true);
        await WaitFor(Visible, "manual recovery");

        var running = host.DanmakuWidget!;
        running.Worker!.ProbeDanmakuFault("hang");
        await WaitFor(() => running.Worker == null && host.DanmakuWidget == running && !toggle.IsOn &&
            Detached(), "runtime timeout did not restart");
        Toggle(true);
        await WaitFor(Visible, "manual recovery after runtime timeout");

        Toggle(false);
        System.IO.File.WriteAllText(stall, "");
        Toggle(true);
        await WaitFor(() => !System.IO.File.Exists(stall), "cancel during startup");
        Toggle(false);
        await Task.Delay(1500, token);
        if (host.DanmakuWidget is not { UserDisabled: true, Worker: null } || toggle.IsOn ||
            !Detached() || host.GetPreference(preference, true))
            throw new InvalidOperationException("Disabled widget restarted");
        LauncherLog.Write("modules", "Danmaku reload passed");
    }
}

internal sealed class OverlayReplay(
    CancellationToken token, LauncherPluginHost plugins, LauncherThemePackStore store, Func<bool> installedTheme, IReadOnlyList<OverlayMount> mounts, Action<OverlayMount> remount,
    Action<OverlayMount> syncStyle, Func<bool> panelsOpen, Action<bool> setPanelsOpen, Action syncGeometry,
    Func<string, IPluginSettings> settingsFor, Func<bool> restartDanmaku, Func<bool> restartOverlay,
    Func<object?> content, Func<FrameworkElement> surface, Func<FrameworkElement?> widgets,
    FrameworkElement controls, FrameworkElement greeting, Action refreshSurface)
{
    private async Task CheckAdminAsync(Grid panel, string pid, PluginWorker worker)
    {
        Button? Find(string id) => panel.Children.OfType<Button>().FirstOrDefault(button =>
            button.Visibility == Visibility.Visible &&
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == id);
        async Task Until(Func<bool> condition, string stage)
        {
            for (int i = 0; i < 30 && !condition(); i++) await Task.Delay(100, token);
            LauncherLog.Write("modules", $"Admin {stage} {condition()}");
            if (!condition()) throw new InvalidOperationException(stage);
        }
        static void Click(Button button) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
        const string entry = "DanmakuAdminButton";
        if (!PluginWorker.ProbeAdmin)
        {
            if (Find(entry) != null) throw new InvalidOperationException("Unexpected admin entry");
            return;
        }
        string marker = PluginWorker.StyleFile(pid);
        Click((Button)panel.Children[4]);
        await Until(() => worker.ProbePanelOffset > 20, "history opened");
        await worker.ProbeHistoryAsync(panel, "moderate");
        await Until(() => Find("DanmakuModerationCancel") != null, "history confirmation");
        Click(Find("DanmakuModerationCancel")!);
        await Until(() => Find(entry) != null, "entry");
        Click(Find(entry)!);
        await Until(() => Find("DanmakuAdminTabMutes") != null && System.IO.File.Exists(marker + ".word-review"), "review");
        const string release = "DanmakuAdminRelease";
        await Until(() => Find(release) != null, "release visible");
        object staleRelease = Find(release)!.Tag;
        Click(Find(release)!);
        await Until(() => System.IO.File.Exists(marker + ".release") && Find(release) is { } nextRelease &&
            !Equals(nextRelease.Tag, staleRelease), "released");
        worker.ReplayPanel(staleRelease);
        const string ban = "DanmakuAdminBan", submit = "DanmakuModerationSubmit", dismiss = "DanmakuModerationCancel";
        Click(Find(ban)!);
        await Until(() => Find(dismiss) != null && Find(submit) != null, "ban confirmation");
        NumberBox? Input(string id) => panel.Children.OfType<NumberBox>().FirstOrDefault(box =>
            box.Visibility == Visibility.Visible && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(box) == id);
        const string hours = "DanmakuMuteHoursBox", days = "DanmakuMuteDaysBox";
        Click(Find("DanmakuMuteCustomHours")!);
        await Until(() => Input(hours)?.Value == 24, "hours enabled");
        Input(hours)!.Value = 39;
        Click(Find("DanmakuMuteCustomDays")!);
        await Until(() => Input(days)?.Value == 3 && Input(hours) == null, "days enabled");
        Input(days)!.Value = 11;
        var oldSubmit = Find(submit)!.Tag;
        Click(Find(dismiss)!);
        await Until(() => Find(ban) != null, "ban cancelled");
        Click(Find(ban)!);
        await Until(() => Find("DanmakuMutePreset_24h") != null && Find(submit) != null, "ban reopened");
        worker.ReplayPanel(oldSubmit);
        var initial = Find(submit)!.Tag;
        Click(Find("DanmakuMutePreset_24h")!);
        await Until(() => Find(submit) is { } current && !Equals(initial, current.Tag), "duration updated");
        if (System.IO.File.Exists(marker + ".ban")) throw new InvalidOperationException("Unconfirmed ban");
        Click(Find(submit)!);
        await Until(() => System.IO.File.Exists(marker + ".ban") && Find("DanmakuAdminTabMutes") != null, "ban confirmed");
        if (System.IO.File.ReadAllText(marker + ".ban") != "1") throw new InvalidOperationException("Duplicate ban");
        await Until(() => Find(ban) != null, "custom record");
        Click(Find(ban)!);
        await Until(() => Find("DanmakuMuteCustomDays") != null, "custom confirmation");
        Click(Find("DanmakuMuteCustomDays")!);
        await Until(() => Input(days)?.Value == 3, "days reset");
        Input(days)!.Value = 17;
        worker.ReplayPanel(Find(submit)!.Tag);
        Click(Find(submit)!);
        await Until(() => System.IO.File.Exists(marker + ".custom") && Find("DanmakuAdminTabMutes") != null, "custom accepted");
        if (System.IO.File.ReadAllText(marker + ".custom") != "1") throw new InvalidOperationException("Duplicate custom ban");
        Click(Find("DanmakuAdminTabMutes")!);
        await Until(() => System.IO.File.Exists(marker + ".mutes"), "mutes");
        await Until(() => Find("DanmakuAdminRefresh") != null, "refresh");
        System.IO.File.Delete(marker + ".mutes");
        Click(Find("DanmakuAdminRefresh")!);
        await Until(() => System.IO.File.Exists(marker + ".mutes"), "reload");
        const string lift = "DanmakuAdminLift", confirm = "DanmakuAdminLiftConfirm", cancel = "DanmakuAdminLiftCancel";
        await Until(() => Find(lift) != null, "lift available");
        Click(Find(lift)!);
        await Until(() => Find(cancel) != null && Find(confirm) != null, "lift confirmation");
        object staleConfirm = Find(confirm)!.Tag;
        Click(Find(cancel)!);
        await Until(() => Find(lift) != null && Find(confirm) == null, "lift cancelled");
        worker.ReplayPanel(staleConfirm);
        Click(Find(lift)!);
        await Until(() => Find(confirm) != null, "lift reopened");
        if (System.IO.File.Exists(marker + ".lift")) throw new InvalidOperationException("Unconfirmed lift");
        Click(Find(confirm)!);
        await Until(() => Find(confirm) == null && System.IO.File.Exists(marker + ".lift"), "lifted");
        object oldRefresh = Find("DanmakuAdminRefresh")!.Tag;
        Click((Button)panel.Children[6]);
        await Until(() => Find(entry) != null, "close");
        System.IO.File.WriteAllText(marker + ".revoke", "");
        Click(Find(entry)!);
        await Until(() => Find(entry) == null && panel.Children[7].Visibility == Visibility.Collapsed, "revoked");
        worker.ReplayPanel(oldRefresh);
        worker.ReplayPanel(staleConfirm);
        if (System.IO.File.ReadAllText(marker + ".lift") != "1") throw new InvalidOperationException("Duplicate lift");
        worker.ReplayPanel(staleRelease);
        if (System.IO.File.ReadAllText(marker + ".release") != "1")
            throw new InvalidOperationException("Duplicate release");
    }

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
                    if (loaded.Plugin.Worker == null || loaded.Plugin.Instance != null)
                        throw new InvalidOperationException("Danmaku mounted in launcher process");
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
        bool probeDanmaku = Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_DANMAKU") == "1";
        async Task CheckDanmakuAsync()
        {
            var worker = next.Plugin.Worker ?? throw new InvalidOperationException("Missing danmaku worker");
            var style = new PluginWorker.WidgetStyle(true, 9, "probe", new()
            {
                ["AccentBrush"] = Windows.UI.Color.FromArgb(255, 37, 83, 111)
            });
            worker.UpdateDanmaku(style);
            worker.UpdateDanmaku(style with { Radius = null });
            syncStyle(next);
            worker.SettingsChanged();
            var path = System.IO.Path.Combine(LauncherPaths.DataDir, "danmaku-worker");
            bool Ready() => System.IO.File.Exists(path) &&
                System.IO.File.Exists(System.IO.Path.Combine(LauncherPaths.DataDir, "danmaku-layout"));
            for (int i = 0; i < 50 && !Ready(); i++)
                await Task.Delay(100, token);
            if (!Ready()) throw new InvalidOperationException("Missing danmaku settings or offscreen window layout");
            var panel = (Grid)((Border)next.Element).Child;
            var image = (Image)panel.Children[0];
            bool HasPixels()
            {
                if (image is not { IsLoaded: true, Source: Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap bitmap })
                    return false;
                var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(bitmap.PixelBuffer);
                int visible = 0, clear = 0;
                for (int i = 3; i < bytes.Length; i += 4)
                    if (bytes[i] > 0) visible++; else clear++;
                return visible > 100 && clear > 100;
            }
            for (int i = 0; i < 40 && !HasPixels(); i++)
                await Task.Delay(100, token);
            if (!HasPixels()) throw new InvalidOperationException("Missing transparent danmaku frame");
            bool wasOpen = panelsOpen();
            try
            {
                setPanelsOpen(true);
                await Task.Delay(300, token);
                int baseline = worker.PresentedFrames;
                await Task.Delay(600, token);
                LauncherLog.Write("modules", $"Hidden danmaku frames {worker.PresentedFrames - baseline}");
                if (worker.PresentedFrames != baseline) throw new InvalidOperationException("Hidden frames");
            }
            finally
            {
                setPanelsOpen(wasOpen);
            }
            int last = worker.PresentedFrames;
            for (int i = 0; i < 40 && worker.PresentedFrames == last; i++)
                await Task.Delay(100, token);
            if (last == worker.PresentedFrames) throw new InvalidOperationException("No frame after restore");
            var toggle = (Button)panel.Children[1];
            const string sample = "VI 草稿 🎮";
            bool edited = false;
            foreach (bool expanded in new[] { true, false, true, false })
            {
                if (!toggle.IsLoaded || toggle.Visibility != Visibility.Visible || toggle.Width <= 0)
                    throw new InvalidOperationException("Missing danmaku toggle");
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                    new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(toggle)).Invoke();
                for (int i = 0; i < 30 && !Equals(panel.Tag, expanded); i++)
                    await Task.Delay(100, token);
                if (!Equals(panel.Tag, expanded)) throw new InvalidOperationException("Danmaku toggle failed");
                if (!expanded) continue;
                var editor = (TextBox)panel.Children[2];
                for (int i = 0; i < 30 && editor.Visibility != Visibility.Visible; i++)
                    await Task.Delay(100, token);
                if (editor.Visibility != Visibility.Visible || !editor.IsEnabled || editor.IsReadOnly)
                    throw new InvalidOperationException("Danmaku input unavailable");
                if (edited && !PluginWorker.DraftMatches(editor, sample))
                    throw new InvalidOperationException("Danmaku draft lost on collapse");
                string expected = edited ? "" : sample;
                if (!edited)
                    for (int i = 0; i < 96; i++) editor.Text = "VI" + i;
                editor.Text = expected;
                for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, expected); i++)
                    await Task.Delay(100, token);
                if (!PluginWorker.DraftMatches(editor, expected))
                    throw new InvalidOperationException("Danmaku draft not confirmed");
                if (!edited)
                {
                    long editBeforeComposition = worker.ProbeComposition(panel, true);
                    editor.Text = "输入 @zhong";
                    if (worker.ProbeMention(panel, Windows.System.VirtualKey.Enter) ||
                        worker.ProbeMention(panel, Windows.System.VirtualKey.Down))
                        throw new InvalidOperationException("Composition key consumed by overlay");
                    int startFrame = worker.PresentedFrames;
                    for (int i = 0; i < 40 && worker.PresentedFrames == startFrame; i++)
                        await Task.Delay(100, token);
                    if (worker.PresentedFrames == startFrame || editor.Text != "输入 @zhong" ||
                        worker.ProbeComposition(panel, true) != editBeforeComposition)
                        throw new InvalidOperationException("Intermediate text leaked or replaced");
                    editor.Text = "输入中文";
                    if (worker.ProbeComposition(panel, false) != editBeforeComposition + 1 ||
                        worker.ProbeComposition(panel, false) != editBeforeComposition + 1)
                        throw new InvalidOperationException("Composition commit count");
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, "输入中文"); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, "输入中文"))
                        throw new InvalidOperationException("Composition commit missing");
                    LauncherLog.Write("modules", "composition replay passed");
                    object? previousClose = null;
                    var choices = (ListBox)panel.Children[10];
                    editor.Text = "前 @Te 后";
                    editor.SelectionStart = 5;
                    worker.ProbeEnter(panel);
                    for (int i = 0; i < 40 && choices.Visibility != Visibility.Visible; i++)
                        await Task.Delay(100, token);
                    LauncherLog.Write("modules", $"Mention list {choices.Items.Count} caret {editor.SelectionStart}");
                    if (choices.Tag == null) throw new InvalidOperationException("Mention list unavailable");
                    long beforeCancel = worker.ProbeComposition(panel, true);
                    if (choices.Visibility == Visibility.Visible || choices.Tag != null ||
                        worker.ProbeMention(panel, Windows.System.VirtualKey.Enter))
                        throw new InvalidOperationException("Mention picker intercepted composition");
                    if (worker.ProbeComposition(panel, false) != beforeCancel || choices.Tag == null ||
                        choices.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Cancelled composition lost current suggestions");
                    worker.ProbeInvalidMention(choices.Tag);
                    if (!worker.ProbeMention(panel, Windows.System.VirtualKey.Enter, repeated: true) ||
                        choices.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Repeated Enter picked a mention");
                    if (choices.Items.Count != 3 || !worker.ProbeMention(panel, Windows.System.VirtualKey.Down) ||
                        choices.SelectedIndex != 1 || !worker.ProbeMention(panel, Windows.System.VirtualKey.Enter))
                        throw new InvalidOperationException("Mention navigation failed");
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, "前 @TestTwo  后"); i++)
                        await Task.Delay(100, token);
                    LauncherLog.Write("modules", $"Mention applied {editor.Text.Length} caret {editor.SelectionStart}");
                    if (!PluginWorker.DraftMatches(editor, "前 @TestTwo  后") || editor.SelectionStart != 11)
                        throw new InvalidOperationException("Mention insertion failed");
                    editor.Text = "@Te";
                    editor.SelectionStart = 3;
                    for (int i = 0; i < 30 && choices.Visibility != Visibility.Visible; i++)
                        await Task.Delay(100, token);
                    if (!worker.ProbeMention(panel, Windows.System.VirtualKey.Escape))
                        throw new InvalidOperationException("Mention cancel failed");
                    editor.Text = expected;
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, expected); i++)
                        await Task.Delay(100, token);
                    int originalGroup = -1;
                    object? previousGroup = null, oldBadge = null;
                    foreach (int index in new[] { 4, 5, 4, 5, 5 })
                    {
                        void ClickPanel(int child)
                        {
                            var button = (Button)panel.Children[child];
                            if (button.Visibility != Visibility.Visible || button.ActualWidth <= 0)
                                throw new InvalidOperationException($"Missing danmaku panel button {child}");
                            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
                        }
                        ClickPanel(index);
                        var shield = (Border)panel.Children[7];
                        for (int i = 0; i < 40 && shield.Visibility != Visibility.Visible; i++)
                            await Task.Delay(100, token);
                        var name = index == 4 ? "DanmakuPanelHistory" : "DanmakuPanelStyle";
                        if (shield.Visibility != Visibility.Visible || shield.Width < 80 || shield.Height < 20 ||
                            Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(shield) != name)
                            throw new InvalidOperationException($"Missing {name}");
                        if (previousClose != null) worker.ProbePanelAction(previousClose);
                        previousClose = ((Button)panel.Children[6]).Tag;
                        if (index == 4)
                        {
                            for (int i = 0; i < 30 && worker.ProbePanelOffset < 20; i++)
                                await Task.Delay(100, token);
                            var historyButton = (Button)panel.Children[4];
                            var sendButton = (Button)panel.Children[3];
                            var slot = next.Context.WidgetBounds;
                            double toggleRight = toggle.Margin.Left + toggle.Width;
                            double panelRight = shield.Margin.Left + shield.Width;
                            double panelBottom = shield.Margin.Top + shield.Height;
                            double sendRight = sendButton.Margin.Left + sendButton.Width;
                            LauncherLog.Write("modules", $"Danmaku dock right={toggleRight:0.#} separator={slot.Right:0.#}, " +
                                $"history right={panelRight:0.#} bottom={panelBottom:0.#}, send right={sendRight:0.#} top={historyButton.Margin.Top:0.#}");
                            if (shield.Margin.Left < 7 || shield.Margin.Top < 7 ||
                                Math.Abs(panelRight - sendRight) > 10 || panelBottom > historyButton.Margin.Top - 6 ||
                                panelBottom < historyButton.Margin.Top - 24)
                                throw new InvalidOperationException("History hit area detached from composer");
                            if (slot.Width > 0 && (toggleRight > slot.Right || Math.Abs(toggle.Margin.Top + toggle.Height / 2 - slot.Bottom) > 1))
                                throw new InvalidOperationException("Danmaku toggle overlaps account");
                            var staleQuote = worker.ProbeQuote(panel);
                            double bottom = worker.ProbePanelOffset;
                            worker.ProbePanelAction(shield.Tag, 120);
                            for (int i = 0; i < 30 && worker.ProbePanelOffset >= bottom; i++)
                                await Task.Delay(100, token);
                            LauncherLog.Write("modules", $"History scroll {bottom} -> {worker.ProbePanelOffset}");
                            if (bottom < 20 || worker.ProbePanelOffset >= bottom)
                                throw new InvalidOperationException($"History scroll failed {bottom} -> {worker.ProbePanelOffset}");
                            if (staleQuote == null) throw new InvalidOperationException("Missing quote action");
                            worker.ReplayPanel(staleQuote);
                            if (originalGroup >= 0)
                            {
                                await worker.ProbeHistoryAsync(panel, "quote");
                                for (int i = 0; i < 30 && panel.Children[9].Visibility != Visibility.Visible; i++)
                                    await Task.Delay(100, token);
                                if (shield.Visibility == Visibility.Visible || panel.Children[9].Visibility != Visibility.Visible)
                                    throw new InvalidOperationException("History quote missing");
                                ClickPanel(9);
                                for (int i = 0; i < 30 && panel.Children[9].Visibility == Visibility.Visible; i++)
                                    await Task.Delay(100, token);
                                if (panel.Children[9].Visibility == Visibility.Visible || !PluginWorker.DraftMatches(editor, expected))
                                    throw new InvalidOperationException("Clear quote failed");
                                continue;
                            }
                        }
                        if (index == 4)
                        {
                            await worker.ProbeHistoryAsync(panel, "like");
                            string marker = PluginWorker.StyleFile(System.IO.File.ReadAllText(path)) + ".like";
                            for (int i = 0; i < 30 && !System.IO.File.Exists(marker); i++)
                                await Task.Delay(100, token);
                            if (!System.IO.File.Exists(marker) || !Guid.TryParse(System.IO.File.ReadAllText(marker), out _))
                                throw new InvalidOperationException("Offline history like missing");
                        }
                        if (index == 5)
                        {
                            if (PluginWorker.ProbeSignedIn)
                            {
                                if (originalGroup < 0)
                                {
                                    string file = PluginWorker.StyleFile(System.IO.File.ReadAllText(path));
                                    foreach (string id in new[] { "DanmakuColor_sky", "DanmakuBadge_sponsor" })
                                    {
                                        int Find() => panel.Children.ToList().FindIndex(element =>
                                            element is FrameworkElement { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 } &&
                                            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(element) == id);
                                        for (int i = 0; i < 20 && Find() < 0; i++)
                                            await Task.Delay(100, token);
                                        LauncherLog.Write("modules", $"Style target {id} {Find()}");
                                        if (Find() < 0) throw new InvalidOperationException("Style control missing");
                                        if (id == "DanmakuBadge_sponsor") oldBadge = ((Button)panel.Children[Find()]).Tag;
                                        ClickPanel(Find());
                                        bool Saved() => System.IO.File.Exists(file) && System.IO.File.ReadAllText(file)
                                            .Contains(id.Split('_')[1], StringComparison.Ordinal);
                                        for (int i = 0; i < 30 && !Saved(); i++)
                                            await Task.Delay(100, token);
                                        if (!Saved()) throw new InvalidOperationException("Style preference missing");
                                    }
                                }
                                if (previousGroup != null && oldBadge != null) worker.ReplayPanel(oldBadge);
                                worker.ProbePanelAction(shield.Tag, -600);
                            }
                            var picker = (ComboBox)panel.Children[8];
                            for (int i = 0; i < 30 && picker.Visibility != Visibility.Visible; i++)
                                await Task.Delay(100, token);
                            if (picker.Visibility != Visibility.Visible || picker.Items.Count != 9)
                                throw new InvalidOperationException("Group picker unavailable");
                            var settings = settingsFor(next.Plugin.Manifest.Id);
                            if (PluginWorker.ProbeSignedIn && originalGroup < 0)
                            {
                                bool before = settings.GetFlag("useAccount", true);
                                foreach (bool target in new[] { !before, before })
                                {
                                    int AccountSwitch() => panel.Children.ToList().FindIndex(element =>
                                        element is FrameworkElement { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 } &&
                                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(element) == "DanmakuUseAccount");
                                    for (int i = 0; i < 30 && AccountSwitch() < 0; i++)
                                        await Task.Delay(100, token);
                                    if (AccountSwitch() < 0) throw new InvalidOperationException("Missing account toggle");
                                    ClickPanel(AccountSwitch());
                                    bool Applied() => worker.ProbeUseAccount == target && settings.GetFlag("useAccount", true) == target;
                                    for (int i = 0; i < 30 && !Applied(); i++)
                                        await Task.Delay(100, token);
                                    if (!Applied())
                                        throw new InvalidOperationException("Account toggle failed");
                                }
                            }
                            if (originalGroup < 0)
                            {
                                originalGroup = picker.SelectedIndex;
                                previousGroup = picker.Tag;
                                picker.SelectedIndex = (originalGroup + 1) % 9;
                            }
                            else if (previousGroup != null)
                            {
                                if (picker.SelectedIndex != (originalGroup + 1) % 9)
                                    throw new InvalidOperationException("Group selection lost on reopen");
                                worker.ProbePanelAction(previousGroup, (originalGroup + 2) % 9);
                                worker.ProbePanelAction(picker.Tag, 9);
                                previousGroup = null;
                            }
                            else
                            {
                                if (picker.SelectedIndex != (originalGroup + 1) % 9)
                                    throw new InvalidOperationException("Stale group selection accepted");
                                if (PluginWorker.ProbeSignedIn)
                                {
                                    string file = PluginWorker.StyleFile(System.IO.File.ReadAllText(path));
                                    using var prefs = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(file));
                                    if (prefs.RootElement.GetProperty("color").GetString() != "sky" ||
                                        prefs.RootElement.GetProperty("rankTags").EnumerateArray().Single().GetString() != "sponsor")
                                        throw new InvalidOperationException("Stale style action accepted");
                                }
                                picker.SelectedIndex = originalGroup;
                            }
                            int wanted = picker.SelectedIndex;
                            for (int i = 0; i < 30 && settings.GetNumber("groupTag", -1) != wanted; i++)
                                await Task.Delay(100, token);
                            if (settings.GetNumber("groupTag", -1) != wanted)
                                throw new InvalidOperationException("Group setting did not reach host");
                        }
                        if (editor.Visibility == Visibility.Visible || shield.Visibility != Visibility.Visible)
                            throw new InvalidOperationException("Stale panel action accepted");
                        ClickPanel(6);
                        for (int i = 0; i < 30 && shield.Visibility == Visibility.Visible; i++)
                            await Task.Delay(100, token);
                        if (shield.Visibility == Visibility.Visible || !PluginWorker.DraftMatches(editor, expected))
                            throw new InvalidOperationException($"Closing {name} failed");
                    }
                    await CheckAdminAsync(panel, System.IO.File.ReadAllText(path), worker);
                    if (!PluginWorker.DraftMatches(editor, expected)) throw new InvalidOperationException("Moderation lost draft");
                    var send = (Button)panel.Children[3];
                    for (int i = 0; i < 30 && !send.IsEnabled; i++)
                        await Task.Delay(100, token);
                    if (!send.IsEnabled || send.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Missing projected send control");
                    var markerPath = System.IO.Path.Combine(LauncherPaths.DataDir, "send-probe-" + System.IO.File.ReadAllText(path));
                    worker.ProbeInvalidSubmissions(editor);
                    var startFrames = worker.PresentedFrames;
                    next.Context.UpdateGeometry(804, 480, 1);
                    for (int i = 0; i < 30 && startFrames == worker.PresentedFrames; i++)
                        await Task.Delay(100, token);
                    if (startFrames == worker.PresentedFrames || System.IO.File.Exists(markerPath))
                        throw new InvalidOperationException("Invalid draft submission");
                    var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                        new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(send);
                    long generation = PluginWorker.SendGeneration(editor);
                    invoke.Invoke();
                    invoke.Invoke();
                    for (int i = 0; i < 30 && !System.IO.File.Exists(markerPath); i++)
                        await Task.Delay(100, token);
                    if (System.IO.File.ReadAllText(markerPath) != "1")
                        throw new InvalidOperationException("Unexpected submit count");
                    for (int i = 0; i < 30 && PluginWorker.SendGeneration(editor) == generation; i++)
                        await Task.Delay(100, token);
                    if (PluginWorker.SendGeneration(editor) == generation)
                        throw new InvalidOperationException("Missing send completion");
                    invoke.Invoke();
                    for (int i = 0; i < 30 && System.IO.File.ReadAllText(markerPath) != "11"; i++)
                        await Task.Delay(100, token);
                    if (System.IO.File.ReadAllText(markerPath) != "11")
                        throw new InvalidOperationException("Same draft retry failed");
                    editor.Text = "";
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, ""); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, "") || send.IsEnabled)
                        throw new InvalidOperationException("Empty draft did not disable send");
                    editor.Text = "blurred";
                    worker.ProbeEnter(panel);
                    worker.ProbeBlur(panel);
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, "blurred"); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, "blurred") || System.IO.File.ReadAllText(markerPath) != "11")
                        throw new InvalidOperationException("Unfocused keyboard draft submitted");
                    editor.Text = "superseded";
                    worker.ProbeEnter(panel);
                    editor.Text = expected;
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, expected); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, expected) || System.IO.File.ReadAllText(markerPath) != "11")
                        throw new InvalidOperationException("Superseded edit submitted");
                    editor.Text = "hidden";
                    worker.ProbeEnter(panel);
                    worker.SetCaptureVisible(false);
                    worker.SetCaptureVisible(true);
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, "hidden"); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, "hidden"))
                        throw new InvalidOperationException("Hidden draft lost");
                    editor.Text = "";
                    for (int i = 0; i < 30 && !PluginWorker.DraftMatches(editor, ""); i++)
                        await Task.Delay(100, token);
                    if (!PluginWorker.DraftMatches(editor, "") || System.IO.File.ReadAllText(markerPath) != "11")
                        throw new InvalidOperationException("Hidden draft submitted");
                    editor.Text = expected;
                    worker.ProbeEnter(panel);
                    worker.ProbeEnter(panel);
                    for (int i = 0; i < 30 && System.IO.File.ReadAllText(markerPath) != "111"; i++)
                        await Task.Delay(100, token);
                    if (System.IO.File.ReadAllText(markerPath) != "111")
                        throw new InvalidOperationException("Rapid Enter failed");
                    editor.Text = new string('界', 4097);
                    if (!PluginWorker.DraftMatches(editor, expected))
                        throw new InvalidOperationException("Oversized draft replaced confirmed input");
                }
                edited = true;
            }
            next.ProbeGeometry = true;
            try
            {
                foreach (double scale in new[] { 1.0, 1.25, 1.5 })
                {
                    var anchor = new Rect(376, 392, 384, 88);
                    // A longer account name moves the separator without resizing the window or anchor.
                    foreach (double separator in new[] { 650.0, 540.0 })
                    {
                        var previous = toggle.Tag;
                        next.Context.UpdateGeometry(800, 480, scale, anchor, new Rect(310, 345, separator - 310, 80));
                        for (int i = 0; i < 40 && Equals(previous, toggle.Tag); i++)
                            await Task.Delay(100, token);
                        if (Equals(previous, toggle.Tag) || toggle.Visibility != Visibility.Visible ||
                            Math.Abs(toggle.Margin.Left + toggle.Width - (separator - 5)) > 1 ||
                            Math.Abs(toggle.Margin.Top + toggle.Height / 2 - 425) > 1)
                            throw new InvalidOperationException("Danmaku hit area did not follow the account");
                    }
                    bool Resized() => image.Source is Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap frame &&
                        frame.PixelWidth == 800 * scale && frame.PixelHeight == 480 * scale;
                    for (int i = 0; i < 40 && !Resized(); i++)
                        await Task.Delay(100, token);
                    if (!Resized())
                    {
                        var observed = image.Source as Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap;
                        LauncherLog.Write("modules", $"Danmaku scale {scale}, received {observed?.PixelWidth}x{observed?.PixelHeight}");
                        throw new InvalidOperationException("Danmaku raster scale");
                    }
                    bool KeepsViewportBounds()
                    {
                        if (image.Source is not Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap frame)
                            return false;
                        var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(frame.PixelBuffer);
                        int width = frame.PixelWidth, height = frame.PixelHeight;
                        int minX = width, minY = height;
                        for (int y = 0; y < height; y++)
                        for (int x = 0; x < width; x++)
                            if (bytes[(y * width + x) * 4 + 3] > 8)
                            {
                                minX = Math.Min(minX, x);
                                minY = Math.Min(minY, y);
                            }
                        // RenderTargetBitmap must preserve the transparent overlay area.
                        // Cropping to the dock/card bounds stretches them across the window.
                        return minX >= width / 2 && minX < width && minY >= height / 3 && minY < height;
                    }
                    for (int i = 0; i < 40 && !KeepsViewportBounds(); i++)
                        await Task.Delay(100, token);
                    if (!KeepsViewportBounds())
                        throw new InvalidOperationException("Danmaku frame cropped to content bounds");
                }
            }
            finally
            {
                next.ProbeGeometry = false;
                syncGeometry();
            }
            foreach (var marker in new[] { "style-set", "style-clear" })
                if (System.IO.File.ReadAllText(System.IO.Path.Combine(LauncherPaths.DataDir, marker)) != System.IO.File.ReadAllText(path))
                    throw new InvalidOperationException("Danmaku style not applied");
        }
        if (probeDanmaku) await CheckDanmakuAsync();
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
            if (probeDanmaku)
            {
                string Marker(string name) => System.IO.Path.Combine(LauncherPaths.DataDir, "danmaku-" + name);
                foreach (string fault in new[] { "exit", "hang" })
                {
                    var failed = next;
                    failed.Plugin.Worker!.ProbeDanmakuFault(fault);
                    await WaitAsync(() => System.IO.File.Exists(Marker(fault)));
                    int width = fault == "exit" ? 401 : 402;
                    remote.Context.UpdateGeometry(width, 200, 1, new Windows.Foundation.Rect(1, 2, 30, 40));
                    await WaitAsync(() => button()?.Content?.ToString() == $"worker:{width}:30");
                    if (fault == "hang" && !failed.Element.IsLoaded)
                        throw new InvalidOperationException("Peer response missed hang interval");
                    await WaitAsync(() => Current() == null && !failed.Element.IsLoaded);
                    if (failed.Plugin.Enabled || failed.Plugin.Worker != null || failed.Plugin.OverlayProvider != null)
                        throw new InvalidOperationException("Stale danmaku session");
                    System.IO.File.Delete(Marker("worker"));
                    System.IO.File.Delete(Marker("layout"));
                    if (!restartDanmaku())
                        throw new InvalidOperationException("Danmaku restart");
                    next = await LoadedAsync();
                    await CheckDanmakuAsync();
                }
            }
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
