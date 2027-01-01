using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    internal static async Task CheckExtrasAsync(Window window)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Program.Record("PASS " + name);
        }

        string directory = Directory.CreateDirectory(Path.Combine(Program.Root, "fixture", "build")).FullName;
        File.WriteAllBytes(Path.Combine(directory, "test.exe"), [0]);
        var build = LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "test/one", Version = "1", Directory = directory, FileName = "test.exe",
            BuildId = "demo", SizeBytes = 1, InstalledAt = "2026-12-01T00:00:00Z", Sha256 = new string('a', 64)
        });
        var installed = new InstalledPort
        {
            Repo = build.Repo, Version = build.Version, PortDir = build.Directory, Exe = build.FileName
        };
        var launch = new LaunchExtraChoices((_, _) => throw new InvalidOperationException("Unexpected settings write"));
        var update = launch.ForPortUpdate();
        update.Begin(3);
        update.Skip(build.Repo, "optional");
        var choice = update.Interrupted.Begin(build.Repo, build.Version, directory, build.FileName,
            LaunchExtraChoices.Identity(build), 3);
        update.Interrupted.Finish(choice, interrupted: true);
        Check(!launch.Skipped(build.Repo, "optional") && await launch.ResumeAsync(installed, 3, default) is null &&
            await launch.ResumeAsync(installed, 4, default) is { BuildId: "demo" },
            "an update hands off only the interrupted build to the next launch");
        build.InstalledAt = "2026-12-02T00:00:00Z";
        LauncherInstalledBuilds.Record(build);
        Check(await launch.ResumeAsync(installed, 5, default) is null, "a new installation cannot inherit the prompt");

        var host = new Grid();
        window.Content = host;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 980, 780));
        window.AppWindow.Show(false);
        await Until(() => host.IsLoaded, "extras host ready");
        var theme = LauncherDialogTheme.FromPalette(
            LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), false, false), true);
        PendingRepositoryExtra file = new(new RepositoryExtra { Id = "runtime" }, "", false, "Runtime", "", 1);
        PendingRepositoryExtra mod = new(new RepositoryExtra { Id = "mod:test", IsMod = true }, "", false,
            "Mod", "Transfer", 0, "test", Migrate: true);
        ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot)
            .Where(p => p.IsOpen).Select(p => p.Child).OfType<ContentDialog>()
            .FirstOrDefault(d => d.IsLoaded && AutomationProperties.GetAutomationId(d) == "RepositoryExtrasDialog");
        T? Control<T>(string id) where T : FrameworkElement => Dialog() is { } dialog
            ? VisualDescendants<T>(dialog).FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id) : null;
        bool Contains(string label) => Dialog() is { } dialog &&
            VisualDescendants<TextBlock>(dialog).Any(t => t.Text.Contains(label, StringComparison.Ordinal));
        foreach (var language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
        {
            var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
            Task<RepositoryExtrasSelection> Show(string label, CancellationToken token = default) =>
                RepositoryExtrasDialog.ShowAsync(host.XamlRoot, [file, mod], label, ["blocked-item"],
                    text, theme, host.DispatcherQueue, token);
            var first = Show("test/first · 1");
            await Until(() => Contains("test/first · 1"), language + " first repository displayed");
            var second = Show("test/second · 2");
            Dialog()!.Hide();
            Check(await first is { Action: RepositoryExtrasDialogAction.Interrupted, Selected.Count: 0, RememberChoice: false },
                language + " closing does not opt out or install");
            await Until(() => Contains("test/second · 2"), language + " second repository released from queue");
            Press(Control<Button>("ExtrasNavButton")!);
            Check(await second is { Action: RepositoryExtrasDialogAction.SkipAllTemporary, Selected.Count: 0 },
                language + " explicit skip is distinct");
            var third = Show("test/retry · 1");
            await Until(() => Contains("test/retry · 1"), language + " retry opened");
            Press(Control<Button>("ExtrasActionButton")!);
            await Until(() => Control<ScrollViewer>("ExtrasListMods")?.Visibility == Visibility.Visible &&
                Contains("blocked-item"), language + " blocked reasons in Mod page");
            Press(Control<Button>("ExtrasActionButton")!);
            var answer = await third;
            Check(answer.Action == RepositoryExtrasDialogAction.DownloadSelected &&
                answer.Selected.SequenceEqual([file]) && answer.Unselected.SequenceEqual([mod]),
                language + " confirm installs selected components only");
        }
        using var cancel = new CancellationTokenSource();
        var cancelled = RepositoryExtrasDialog.ShowAsync(host.XamlRoot, [file], "test/cancel", [],
            new LauncherText(CultureInfo.GetCultureInfo("en"), "en"), theme, host.DispatcherQueue, cancel.Token);
        await Until(() => Contains("test/cancel"), "cancellable prompt opened");
        cancel.Cancel();
        try { await cancelled; throw new InvalidOperationException("Cancellation was taken as a choice"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        await Until(() => Dialog() is null, "cancelled prompt releases the next dialog");
    }
}
