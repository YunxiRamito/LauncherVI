using LauncherVI.Engine;

int checks = 0;
static string[] ReadLines(string path)
{
    using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    return reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    checks++;
}

// Never read or write a real launcher log, even when an existing folder is supplied.
string root = args.Length == 1 ? args[0] :
    Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new ArgumentException("Supply an isolated test directory.");
LauncherPaths.DataDir = Path.Combine(root, $"game-log-{Guid.NewGuid():N}");
var job = new LauncherJob("launch", "sample");
int notifications = 0;
job.Changed += _ => notifications++;
job.Finish();
var output = Enumerable.Range(0, 6000).Select(i => $"sample {i} 画面 🚙").ToArray();
foreach (string line in output) job.LogGameOutput(line);
Check(notifications == 1, "Game output must not re-notify job completion");
Check(job.Snapshot().Logs.Select(item => item.Text).SequenceEqual(output.TakeLast(400)), "Recent snapshot order");
LauncherLog.FlushGameOutput();
string[] written = ReadLines(LauncherPaths.LogFile);
Check(written.Length == output.Length && written.Select((line, i) =>
    line.EndsWith("[INFO ] [job/launch] " + output[i], StringComparison.Ordinal)).All(ok => ok), "UTF-8 output order and EOF");

long length = new FileInfo(LauncherPaths.LogFile).Length;
job.LogGameOutput("last line");
Check(SpinWait.SpinUntil(() => new FileInfo(LauncherPaths.LogFile).Length > length, 5000) &&
    ReadLines(LauncherPaths.LogFile).Last().EndsWith("last line"),
    "Single partial batch flushes without a subsequent log line");
job.LogGameOutput("before crash");
job.LogGameOutput("ERROR: game stopped");
Check(ReadLines(LauncherPaths.LogFile).TakeLast(2).Select(line => line.Split("] ")[^1])
    .SequenceEqual(["before crash", "ERROR: game stopped"]), "Immediate error visibility");
job.LogGameOutput("tail");
Check(LauncherLog.ReadSessions(10, 4096).Current.Lines.Last().EndsWith("tail"), "Console sees buffered tail");
job.Log("first\r\nsecond");
Check(notifications == 3 && ReadLines(LauncherPaths.LogFile).Last().EndsWith("second"), "Ordinary job semantics");

LauncherLog.WriteGameOutput("repo", "old path");
string old = LauncherPaths.LogFile;
LauncherPaths.DataDir += "-moved";
LauncherLog.WriteGameOutput("repo", "new path");
LauncherLog.FlushGameOutput();
Check(ReadLines(old).Last().EndsWith("old path") && ReadLines(LauncherPaths.LogFile).Single().EndsWith("new path"),
    "Path changes drain the old writer");
Parallel.For(0, 2, stream =>
{
    for (int i = 0; i < 500; i++)
        job.LogGameOutput($"stream{stream} {i}");
});
LauncherLog.FlushGameOutput();
var concurrent = ReadLines(LauncherPaths.LogFile);
for (int stream = 0; stream < 2; stream++)
    Check(concurrent.Where(line => line.Contains($"stream{stream} ")).Select(line => int.Parse(line.Split(' ')[^1]))
        .SequenceEqual(Enumerable.Range(0, 500)), "Concurrent streams preserve per-stream order");

job.LogGameOutput(new string('界', 720_000));
job.LogGameOutput("after rotation");
LauncherLog.FlushGameOutput();
Check(ReadLines(LauncherPaths.LogHistoryFile).Last().EndsWith("界") &&
    ReadLines(LauncherPaths.LogFile).Single().EndsWith("after rotation"), "UTF-8 byte cap and tail across rotation");

var history = new LauncherJobManager();
var running = history.Start("build", "running", "repo");
var game = history.Start("launch", "game");
game.Finish();
var withChild = history.Start("precompile", "attached");
using var ownProcess = System.Diagnostics.Process.GetCurrentProcess();
withChild.Attach(ownProcess);
withChild.Finish();
history.Start("launch", "failed").Finish(LauncherJobState.Failed);
var completed = Enumerable.Range(0, 48).Select(i => history.Start("build", i.ToString())).ToArray();
Parallel.ForEach(completed, item => item.Finish());
Check(completed.Take(8).All(item => history.Get(item.Id) is null) &&
    completed.TakeLast(40).All(item => history.Get(item.Id) == item), "Keep the newest 40 completed jobs");
Check(history.Get(running.Id) == running && history.ForRepo("repo") == running, "Keep running jobs");
Check(history.Get(withChild.Id) == withChild, "Keep jobs with attached processes");
Check(history.Get(game.Id) == game, "A failed launch must not displace the running game's log");
withChild.Detach(ownProcess);
Check(history.Get(withChild.Id) is null, "Last child detached makes old job eligible");
history.Start("launch", "next game").Finish();
Check(history.Get(game.Id) is null, "A newer successful launch releases the previous game");
running.Cancel();
Check(history.Get(running.Id) is null && history.ForRepo("repo") is null, "Cancellation releases old job");
Console.WriteLine($"{checks} game log checks passed");

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DataDir { get; set; } = null!;
        internal static string LogDir => Path.Combine(DataDir, "logs");
        internal static string LogFile => Path.Combine(LogDir, "launcher.log");
        internal static string LogHistoryFile => Path.Combine(LogDir, "launcherlog_old.txt");
    }
}
