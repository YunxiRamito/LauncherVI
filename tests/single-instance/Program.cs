using System.Diagnostics;
using LauncherVI;

const string health = "--launchervi-health-v1";
if (Environment.GetEnvironmentVariable("VI_CHECK_ID") is not null)
{
    // A failed assertion in the parent must not strand a test dialog or a blocked reader.
    using var timeout = new Timer(_ => Environment.Exit(124), null, 30000, Timeout.Infinite);
    if (LauncherWindowStartup.Prepare(args, out bool probe) is int code)
        return code;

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

void DismissAndCheckExit(Process owner, Process duplicate)
{
    Expect(owner, "Open");
    if (!SpinWait.SpinUntil(() =>
    {
        duplicate.Refresh();
        return duplicate.MainWindowTitle == "Launcher VI check " + id && duplicate.CloseMainWindow();
    }, 8000))
        throw new Exception("The duplicate did not show its own dismissible notice");
    Exited(duplicate, 0);
}

// A double click during installation must wait without reserving the window mutex.
using var click = Start("--wait-for-update");
Expect(click, "WAIT");
using var updated = Start(health);
Expect(updated, "READY");
click.StandardInput.WriteLine("release");
DismissAndCheckExit(updated, click);
Console.WriteLine("PASS: a concurrent launch waits for the post-update owner");

using var later = Start();
DismissAndCheckExit(updated, later);
Console.WriteLine("PASS: dismissing a later duplicate notice exits the second process");

using var link = Start("ramirinkovi://account");
Expect(updated, "Account");
Exited(link, 0);
using var conflictingProbe = Start(health);
Exited(conflictingProbe, 1);
Console.WriteLine("PASS: the post-update owner receives protocol requests and rejects a second probe");

updated.StandardInput.WriteLine("close");
Exited(updated, 0);
using var restart = Start();
Expect(restart, "OWNER");
restart.StandardInput.WriteLine("close");
Exited(restart, 0);
Console.WriteLine("PASS: a clean restart can own the window again");
return 0;
