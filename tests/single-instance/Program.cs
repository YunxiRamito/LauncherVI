using System.Diagnostics;
using LauncherVI;

if (Environment.GetEnvironmentVariable("VI_CHECK_ID") is null)
{
    if (ProtocolRequests.PageResult("settings", "settings/general") != "page_opened" ||
        ProtocolRequests.PageResult("plugins", "settings/plugins") != "page_opened" ||
        ProtocolRequests.PageResult(null, null) != "unverified" ||
        ProtocolRequests.PickerResult("abc", true, "ABC") != "picker_opened" ||
        ProtocolRequests.PickerResult("abc", false, "abc") != "unverified" ||
        ProtocolRequests.PickerResult(null, true, null) != "unverified")
        throw new Exception("Protocol route outcome mismatch");
    var queue = new ProtocolRequests();
    var open = new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, "settings");
    var reload = new LauncherProtocolRequest(LauncherProtocolActivation.ReloadSettings);
    if (!queue.Accept(open, 0) || queue.Accept(open with { Target = "SETTINGS" }, 1199) ||
        !queue.Accept(open, 1200) || !queue.Accept(reload, 1201) || !queue.Accept(reload, 1202))
        throw new Exception("protocol deduplication");
    var route = new ProtocolRequests();
    var history = new List<string>();
    var navigation = new ProtocolRequests.Navigation(() => throw new Exception(), () => throw new Exception(),
        (kind, target) => history.Add(kind + target), (_, _) => Task.CompletedTask, () => "settings/general",
        (id, version, token) => id == "test" && version == "v1" && !token.IsCancellationRequested ? Task.CompletedTask : throw new Exception(), () => (true, "test"), (_, _) => Task.FromResult("deleted"), () => true);
    Task Dispatch(LauncherProtocolRequest request, bool blocked = false) => route.RunAsync(default, _ => { },
        n => route.DispatchAsync(request, n, blocked, navigation, history.Add));
    await Dispatch(open);
    await Dispatch(reload, true);
    await Dispatch(new(LauncherProtocolActivation.Mod, "1"));
    var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken pageToken = default;
    navigation = navigation with { Page = (_, token) => { pageToken = token; return pause.Task; }, CurrentPage = () => throw new Exception("stale read") };
    var late = Dispatch(open);
    var replacement = Dispatch(reload);
    pause.SetResult();
    await Task.WhenAll(late, replacement).WaitAsync(TimeSpan.FromSeconds(3));
    if (!history.SequenceEqual(["page_opened", "failed", "mod1", "reloaded"]))
        throw new Exception("protocol outcome after supersession");
    if (!pageToken.IsCancellationRequested) throw new Exception("view missed cancellation");
    history.Clear();
    await Dispatch(new(LauncherProtocolActivation.DownloadRepo, "test", "v1"));
    await Dispatch(new(LauncherProtocolActivation.DownloadRepo, " "));
    await Dispatch(new(LauncherProtocolActivation.DeleteRepo, null));
    await Dispatch(new(LauncherProtocolActivation.DeleteRepo, "test"));
    if (!history.SequenceEqual(["picker_opened", "invalid_repo_id", "invalid_repo_id", "deleted"]))
        throw new Exception("repository protocol dispatch");
    Console.WriteLine("PASS protocol routing, required updates and stale responses");
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var seen = new List<int>();
    Task Send() => queue.RunAsync(default, _ => { }, n =>
    {
        seen.Add(n);
        return n == 1 ? gate.Task : Task.CompletedTask;
    });
    var batch = new[] { Send(), Send(), Send() };
    gate.SetResult();
    await Task.WhenAll(batch).WaitAsync(TimeSpan.FromSeconds(3));
    if (!seen.SequenceEqual([1, 3])) throw new Exception("obsolete navigation ran");
    using var closing = new CancellationTokenSource();
    var active = queue.RunAsync(closing.Token, _ => { }, n => Task.Delay(Timeout.Infinite, queue.TokenFor(n)));
    int previous = queue.Generation;
    var newer = queue.RunAsync(closing.Token, _ => { }, n => Task.Delay(Timeout.Infinite, queue.TokenFor(n)));
    await active.WaitAsync(TimeSpan.FromSeconds(3));
    if (!queue.TokenFor(previous).IsCancellationRequested || queue.TokenFor(queue.Generation).IsCancellationRequested ||
        newer.IsCompleted) throw new Exception("invalid protocol ownership");
    closing.Cancel();
    await newer.WaitAsync(TimeSpan.FromSeconds(3));
    if (!queue.TokenFor(queue.Generation).IsCancellationRequested) throw new Exception("retired request still active");
    Console.WriteLine("PASS protocol deduplication, reload, replacement and in-flight cancellation");
}

const string health = "--launchervi-health-v1";
if (Environment.GetEnvironmentVariable("VI_CHECK_ID") is not null)
{
    // A failed assertion in the parent must not strand a blocked reader.
    using var timeout = new Timer(_ => Environment.Exit(124), null, 30000, Timeout.Infinite);
    string? ReadVersion(string path)
    {
        if (args.Contains("--interrupted") || (!args.Contains("--wait-for-update") && !args.Contains("--committed")))
            throw new Exception("Cold startup and interrupted recovery should not probe binaries");
        if (args.Contains("--mixed") && path.EndsWith(".dll")) return LauncherBuildInfo.Version;
        return args.Contains("--changed") ? "2.0.0.0" : LauncherBuildInfo.Version;
    }
    bool Relaunch(ProcessStartInfo start)
    {
        if (start.WorkingDirectory != "test" || start.FileName != Path.Combine("test", "LauncherVI.exe") ||
            start.UseShellExecute || !start.ArgumentList.SequenceEqual(args))
            throw new Exception("Restart changed the command line or installation path");
        Console.WriteLine("RESTART");
        return !args.Contains("--restart-failed");
    }
    if (LauncherWindowStartup.Prepare(args, out bool probe, ReadVersion, Relaunch) is int code)
        return code;

    if (args.Contains("--no-listener"))
    {
        Console.WriteLine("OWNER");
        Console.ReadLine();
        return 0;
    }

    // Keep the owning thread alive after the simulated READY handshake.
    using var stop = new CancellationTokenSource();
    var server = LauncherSingleInstance.RunServerAsync((LauncherProtocolRequest request) =>
    {
        Console.WriteLine(request.Activation);
        return true;
    }, stop.Token);
    Console.WriteLine(probe ? "READY" : "OWNER");
    Console.ReadLine();
    stop.Cancel();
    server.GetAwaiter().GetResult();
    return 0;
}

string id = Guid.NewGuid().ToString("N");
Process Start(params string[] arguments)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        CreateNoWindow = true
    };
    start.Environment["VI_CHECK_ID"] = id;
    foreach (string arg in arguments) start.ArgumentList.Add(arg);
    return Process.Start(start)!;
}

static void Expect(Process child, string expected)
{
    string? line = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    if (line != expected) throw new Exception($"Expected {expected}, got {line ?? "EOF"}");
}

static void Exited(Process child, int code)
{
    if (!child.WaitForExit(10000) || child.ExitCode != code)
        throw new Exception($"Child {child.Id} did not exit with code {code}");
}

using var recovery = Start("--interrupted");
Expect(recovery, "RECOVER");
Exited(recovery, 0);
using var failed = Start("--interrupted", "--helper-failed");
Expect(failed, "RECOVER");
Exited(failed, 1);
Console.WriteLine("PASS: interrupted update hands off before UI or cleanup, and helper failure stops startup");

using var changed = Start("--wait-for-update", "--changed", "ramirinkovi://account", "a b");
Expect(changed, "WAIT");
changed.StandardInput.WriteLine("release");
Expect(changed, "RESTART");
Exited(changed, 0);
using var committed = Start("--committed", "--changed", "--restart-failed");
Expect(committed, "RESTART");
Exited(committed, 1);
using var mixed = Start("--wait-for-update", "--changed", "--mixed");
Expect(mixed, "WAIT");
mixed.StandardInput.WriteLine("release");
Exited(mixed, 1);
using var rolledBack = Start("--wait-for-update", "--no-listener");
Expect(rolledBack, "WAIT");
rolledBack.StandardInput.WriteLine("release");
Expect(rolledBack, "OWNER");
rolledBack.StandardInput.WriteLine("close");
Exited(rolledBack, 0);
Console.WriteLine("PASS: changed builds re-enter before UI, mixed binaries stop, rollback to the same build starts normally");

// A double click during installation must wait without reserving the window mutex.
using var click = Start("--wait-for-update");
Expect(click, "WAIT");
using var updated = Start(health);
Expect(updated, "READY");
click.StandardInput.WriteLine("release");
Expect(updated, "Open");
Exited(click, 0);
Console.WriteLine("PASS: a concurrent launch waits for the post-update owner");

using var later = Start("--interrupted");
Expect(updated, "Open");
Exited(later, 0);
Console.WriteLine("PASS: a later launch wakes the owner and exits without user input");

using var link = Start("ramirinkovi://account");
Expect(updated, "Account");
Exited(link, 0);
using var conflictingProbe = Start(health);
Exited(conflictingProbe, 1);
Console.WriteLine("PASS: the post-update owner receives protocol requests and rejects a second probe");

updated.StandardInput.WriteLine("close");
Exited(updated, 0);
using var restart = Start("--no-listener");
Expect(restart, "OWNER");
using var unavailable = Start();
Exited(unavailable, 0);
if (restart.HasExited) throw new Exception("The original owner must survive a failed handoff");
restart.StandardInput.WriteLine("close");
Exited(restart, 0);
Console.WriteLine("PASS: after restart, a duplicate exits silently even when the pipe is unavailable");
return 0;
