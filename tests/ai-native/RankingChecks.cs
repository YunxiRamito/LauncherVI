using Microsoft.UI.Xaml;

namespace LauncherVI.Ai
{
    internal sealed partial class AiChatOrchestrator
    {
        internal async Task CheckRankingAsync(string? expected)
        {
            var (ok, json, _) = await ExecuteInProcessToolAsync("get_playability_ranking", new(),
                LauncherAiSettings.Defaults with { AllowLauncherTools = true }, null, null!, null!,
                new(), null, null!, SessionId, default);
            if (ok != (expected != null) || !json.Contains(expected ?? "snapshot_unavailable") ||
                (ok && json.Contains(expected == "rankAlpha" ? "rankBeta" : "rankAlpha")))
                throw new InvalidOperationException("Wrong ranking source: " + json);
        }
    }
}

namespace LauncherVI
{
    public sealed partial class AiChatDrawerPane
    {
        internal Task CheckRankingAsync(string? expected) => _orchestrator.CheckRankingAsync(expected);
    }

    public partial class App
    {
        private static async Task CheckRankingAsync()
        {
            static (Window Window, AiChatDrawerPane Drawer, Task Loop) Open(string label)
            {
                var modules = new ModuleManager(fault => Program.Fail(new Exception(fault.ToString())));
                PortWatchClient? source = new(() => TimeSpan.FromMinutes(2), () => { });
                source.SetPollingPaused(true);
                var loop = source.StartAsync(modules.Widgets.Token);
                if (loop.IsCompleted || !source.StartAsync(modules.Widgets.Token).IsCompletedSuccessfully)
                    throw new Exception("Expected one polling loop");
                PortWatchParser.ParseCommunity(
                    """{"builds":{"demo":{"name":"LABEL","siteScore":75,"testers":8}}}""".Replace("LABEL", label),
                    source.Current);
                modules.Widgets.OnClose("home", () => Interlocked.Exchange(ref source, null));
                var drawer = CreateDrawer(new(modules.Mod, modules.Plugin, modules.Update, modules.Workshop, modules.Widgets),
                    () => Volatile.Read(ref source)?.Current);
                var window = new Window { Content = drawer };
                window.Closed += (_, _) => modules.Dispose();
                window.AppWindow.IsShownInSwitchers = false;
                window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 900, 640));
                window.AppWindow.Show(false);
                return (window, drawer, loop);
            }
            var a = Open("rankAlpha");
            var b = Open("rankBeta");
            await b.Drawer.CheckRankingAsync("rankBeta");
            await a.Drawer.CheckRankingAsync("rankAlpha");
            a.Window.Close();
            await a.Loop.WaitAsync(TimeSpan.FromSeconds(2));
            await a.Drawer.CheckRankingAsync(null);
            await b.Drawer.CheckRankingAsync("rankBeta");
            b.Window.Close();
            await b.Loop.WaitAsync(TimeSpan.FromSeconds(2));
            await b.Drawer.CheckRankingAsync(null);
            Program.Record("PASS independent ranking windows, single polling loops and closed sources");
        }
    }
}
