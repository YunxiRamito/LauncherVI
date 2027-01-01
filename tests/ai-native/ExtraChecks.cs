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
    private static async Task CheckExtrasAsync(Grid host, LauncherDialogTheme theme)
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

        var retry = launch.Interrupted.Begin(build.Repo, build.Version, directory, build.FileName,
            LaunchExtraChoices.Identity(build), 5);
        launch.Interrupted.Finish(retry, interrupted: true);
        LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = build.Repo, Version = build.Version, BuildId = "replacement", Directory = directory,
            FileName = build.FileName, SizeBytes = 1, InstalledAt = "2026-12-03T00:00:00Z", Sha256 = new string('b', 64),
        });
        Check(await launch.ResumeAsync(installed, 6, default) is null,
            "a second registration for the same executable invalidates the interrupted installation");
        LauncherInstalledBuilds.Forget(build.Repo, build.Version, "replacement");
        LauncherInstalledBuilds.Forget(build.Repo, build.Version, build.BuildId);

        // Match the window's dialog queue. A bare test grid otherwise has no serialization gate.
        using var dialogs = new SemaphoreSlim(1, 1);
        var owner = (FrameworkElement)host.XamlRoot.Content;
        owner.Resources[LauncherCornerStyle.StateKey] = new WindowChromeState(dialogs);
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
            var session = launch.ForBuild("1", "demo", allowLegacy: false).Interrupted;
            const string firstRepo = "test/first", secondRepo = "test/second";
            const int start = 8;
            InterruptedExtras.Attempt? Retry(string repo, int generation) =>
                session.Retry(repo, "1", repo, "test.exe", generation);
            async Task<RepositoryExtrasSelection?> Show(string repo, int generation, PendingRepositoryExtra component,
                CancellationToken token = default)
            {
                var attempt = session.Begin(repo, "1", repo, "test.exe", LaunchExtraChoices.Identity(build), generation);
                var prompt = new LaunchExtraPrompt(repo + " · 1", [component, mod], ["blocked-item"]);
                var result = await session.AskAsync<RepositoryExtrasSelection>(attempt,
                    async () => await RepositoryExtrasDialog.ShowAsync(host.XamlRoot, prompt, text, theme, token),
                    static answer => answer.Action, static () => true,
                    error => throw new InvalidOperationException("Unexpected presentation error", error), token);
                if (result != null) session.Finish(attempt, interrupted: false);
                return result;
            }
            var first = Show(firstRepo, start, file);
            await Until(() => Contains("test/first · 1"), language + " first repository displayed");
            var second = Show(secondRepo, start, file);
            Check(!second.IsCompleted && Contains("test/first · 1"), language + " second repository waits for the first");
            Press(Control<Button>("ExtrasClose")!);
            Check(await first is null && Retry(firstRepo, start) == null && Retry(firstRepo, start + 1) != null,
                language + " closing defers this repository without a submission");
            await Until(() => Contains("test/second · 1"), language + " second repository released from queue");
            var skip = Control<Button>("ExtrasNavButton")!;
            Check(skip.Content is TextBlock label && label.Text == text.Get("extraDownloadSkip") &&
                AutomationProperties.GetName(skip) == label.Text, language + " the skip action is explicit");
            Press(skip);
            Check(await second is { Action: RepositoryExtrasDialogAction.SkipAllTemporary, Selected.Count: 0,
                RememberChoice: false } && Retry(secondRepo, start + 1) == null && Retry(firstRepo, start + 1) != null,
                language + " explicit skip only settles the second repository");
            var refreshed = file with { Title = "Refreshed runtime" };
            var third = Show(firstRepo, start + 1, refreshed);
            await Until(() => Contains("test/first · 1") && Contains(refreshed.Title), language + " retry uses a fresh list");
            Press(Control<Button>("ExtrasActionButton")!);
            await Until(() => Control<ScrollViewer>("ExtrasListMods")?.Visibility == Visibility.Visible &&
                Contains("blocked-item"), language + " blocked reasons in Mod page");
            Press(Control<Button>("ExtrasActionButton")!);
            var answer = await third;
            Check(answer is { Action: RepositoryExtrasDialogAction.DownloadSelected } &&
                answer.Selected.SequenceEqual([refreshed]) && answer.Unselected.SequenceEqual([mod]) &&
                Retry(firstRepo, start + 2) == null, language + " confirm installs only the latest selected components");
            using var cancel = new CancellationTokenSource();
            var cancelled = Show(secondRepo, start + 2, file, cancel.Token);
            await Until(() => Contains("test/second · 1"), language + " cancellable prompt opened");
            cancel.Cancel();
            try { await cancelled; throw new InvalidOperationException("Cancellation was taken as a choice"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            await Until(() => Dialog() is null, language + " cancelled prompt releases the next dialog");
            Check(Retry(secondRepo, start + 3) != null && Retry(firstRepo, start + 3) == null,
                language + " service cancellation never submits the pending choice");
        }
        owner.Resources.Remove(LauncherCornerStyle.StateKey);
    }
}
