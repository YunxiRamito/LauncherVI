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

// Re-read any unconsumed tail from the original byte offset, as the console does on each tick.
const int window = 64 * 1024;
var partial = "前一行\r\n🚙到达\n"u8;
var first = LauncherLog.ReadLiveChunk(partial[..("前一行\r\n"u8.Length + 2)], window, false);
Check(first.Consumed == "前一行\r\n"u8.Length && !first.Skipping && first.Lines.SequenceEqual(["前一行"]),
    "Split UTF-8 character is not decoded until its line is complete");
var waiting = LauncherLog.ReadLiveChunk(partial[first.Consumed..^1], window, first.Skipping);
Check(waiting.Consumed == 0 && !waiting.Skipping && waiting.Lines.Count == 0, "Wait for the final newline");
var resumed = LauncherLog.ReadLiveChunk(partial[first.Consumed..], window, waiting.Skipping);
Check(first.Consumed + resumed.Consumed == partial.Length && resumed.Lines.SequenceEqual(["🚙到达"]),
    "Retried line appears once with the original Unicode text");
var damaged = LauncherLog.ReadLiveChunk(new byte[] { 0xff, 10, 65, 10, 66 }, window, false);
Check(damaged.Consumed == 4 && damaged.Lines.SequenceEqual(["\uFFFD", "A"]),
    "The replacement character for an invalid byte does not advance the cursor past a later line");

var full = new byte[window];
Array.Fill(full, (byte)'x');
var skipped = LauncherLog.ReadLiveChunk(full, window, false);
Check(skipped.Consumed == window && skipped.Skipping && skipped.Lines.Count == 0,
    "A full window without a newline advances and marks truncation");
var more = LauncherLog.ReadLiveChunk(full, window, skipped.Skipping);
var shortTail = LauncherLog.ReadLiveChunk("末尾"u8, window, more.Skipping);
Check(more.Consumed == window && more.Skipping && more.Lines.Count == 0 && shortTail.Consumed == "末尾"u8.Length &&
    shortTail.Skipping && shortTail.Lines.Count == 0, "Skip the entire long line, even across a short read");
var next = LauncherLog.ReadLiveChunk("残片\r\n\n后续\r\nnext\n未完成"u8, window, shortTail.Skipping);
Check(!next.Skipping && next.Consumed == "残片\r\n\n后续\r\nnext\n"u8.Length && next.Lines.SequenceEqual(["后续", "next"]),
    "Drop only the oversized line and resume with complete lines in the same window");
full[^1] = (byte)'\n';
var exact = LauncherLog.ReadLiveChunk(full, window, false);
Check(exact.Consumed == window && !exact.Skipping && exact.Lines.Single().Length == window - 1,
    "A newline exactly at the window boundary is not truncation");

// Never read or write a real launcher log, even when an existing folder is supplied.
string root = args.Length == 1 ? args[0] :
    Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new ArgumentException("Supply an isolated test directory.");
LauncherPaths.DataDir = Path.Combine(root, $"partial-log-{Guid.NewGuid():N}");
Directory.CreateDirectory(LauncherPaths.LogDir);
Check(LauncherLog.CaptureClearCursorAsync().GetAwaiter().GetResult() == (0, false) && !File.Exists(LauncherPaths.LogFile),
    "Clear without a file does not create one");
File.WriteAllBytes(LauncherPaths.LogFile, partial[..^3].ToArray());
var opening = LauncherLog.ReadSessions(10, 4096).Current;
Check(opening.Lines.SequenceEqual(["前一行"]) && opening.EndOffset == "前一行\r\n"u8.Length,
    "Opening a live file does not expose a partial UTF-8 line or advance past it");
Check(LauncherLog.ReadLiveChunk(partial[(int)opening.EndOffset..], window, false).Lines.SequenceEqual(["🚙到达"]),
    "A line in progress at open can be completed on the next tick");
var midLine = LauncherLog.CaptureClearCursorAsync().GetAwaiter().GetResult();
var continued = "前一行\r\n🚙到达\n新行\n"u8;
using (var append = File.Open(LauncherPaths.LogFile, FileMode.Append, FileAccess.Write))
    append.Write(continued[(partial.Length - 3)..]);
var cleared = LauncherLog.ReadLiveChunk(midLine.Offset, window, midLine.Skipping);
Check(midLine.Offset == partial.Length - 3 && midLine.Skipping && cleared is { Skipping: false } &&
    cleared.Value.Lines.SequenceEqual(["新行"]),
    "Clear in the middle of a UTF-8 line drops its continuation but keeps the next line");

File.WriteAllBytes(LauncherPaths.LogFile, "a\nb\n"u8.ToArray());
Check(LauncherLog.ReadLiveChunk(midLine.Offset, window, midLine.Skipping) is null,
    "A shorter file invalidates the old offset and skip state");
Check(LauncherLog.CaptureClearCursorAsync().GetAwaiter().GetResult() == (4, false),
    "Clear at a newline keeps the next complete line");
var aligned = LauncherLog.ReadSessions(10, 2).Current;
Check(aligned.Truncated && aligned.EndOffset == 4 && aligned.Lines.SequenceEqual(["b"]),
    "Keep a whole line starting exactly at the tail window boundary");
File.WriteAllBytes(LauncherPaths.LogFile, "🚙残片\n新行\n"u8.ToArray());
var splitHead = LauncherLog.ReadSessions(10, "🚙残片\n新行\n"u8.Length - 1).Current;
Check(splitHead.Truncated && splitHead.Lines.SequenceEqual(["新行"]),
    "Skip only the partial first line when the window splits a UTF-8 character");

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
var snapshot = LauncherLog.ReadSessions(10, 4096).Current;
Check(snapshot.Lines.Last().EndsWith("tail"), "Console sees buffered tail");
job.LogGameOutput("after snapshot");
LauncherLog.FlushGameOutput();
var tick = LauncherLog.ReadLiveChunk(snapshot.EndOffset, window, false);
Check(tick is { } batch && batch.Lines.Single().EndsWith("after snapshot") &&
    LauncherLog.ReadLiveChunk(snapshot.EndOffset + batch.Consumed, window, batch.Skipping) is { Consumed: 0 },
    "A write between the snapshot and the first tick is read exactly once");
job.LogGameOutput("清屏前 🚙");
var firstClear = LauncherLog.CaptureClearCursorAsync();
job.LogGameOutput("清屏后");
var secondClear = LauncherLog.CaptureClearCursorAsync();
job.LogGameOutput("再次清屏后");
LauncherLog.FlushGameOutput();
var latest = secondClear.GetAwaiter().GetResult();
var earlier = firstClear.GetAwaiter().GetResult();
Check(!earlier.Skipping && LauncherLog.ReadLiveChunk(earlier.Offset, window, earlier.Skipping) is { } afterFirst &&
    afterFirst.Lines.Select(line => line.Split("] ")[^1]).SequenceEqual(["清屏后", "再次清屏后"]),
    "Clear skips buffered output but retains new writes before the asynchronous cursor is applied");
Check(!latest.Skipping && LauncherLog.ReadLiveChunk(latest.Offset, window, latest.Skipping) is { } afterSecond &&
    afterSecond.Lines.Single().EndsWith("再次清屏后"), "A later clear captures its own independent boundary");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    var capture = LauncherLog.CaptureClearCursorAsync(cancelled.Token);
    bool observedCancellation = false;
    try { capture.GetAwaiter().GetResult(); }
    catch (OperationCanceledException error) { observedCancellation = error.CancellationToken == cancelled.Token; }
    Check(observedCancellation && capture.IsCanceled, "Cancelled clear does not publish a cursor");
}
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
