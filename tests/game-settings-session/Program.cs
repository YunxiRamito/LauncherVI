using System.Diagnostics;
using LauncherVI;
using LauncherVI.Engine;

if (args is ["--mirror-probe", string signal] && OperatingSystem.IsWindows())
{
    using var stop = EventWaitHandle.OpenExisting(signal);
    Environment.ExitCode = stop.WaitOne(TimeSpan.FromSeconds(15)) ? 0 : 1;
    return;
}

if (args is ["--exit-observation"]) { Environment.ExitCode = 23; return; }

if (args is ["--join-output"])
{
    Console.WriteLine("SIXM_LAUNCH_JOIN=" + Environment.GetEnvironmentVariable("SIXM_LAUNCH_JOIN"));
    Console.Error.WriteLine("connecting to 192.0.2.7");
    Console.Error.WriteLine("resolved 203.0.113.8:30120");
    Console.Error.WriteLine("host PLAY.EXAMPLE.ORG");
    return;
}

int checks = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
    checks++;
}

var joinOutput = new System.Collections.Concurrent.ConcurrentBag<string>();
string[] joinArgs = Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? [typeof(Program).Assembly.Location, "--join-output"] : ["--join-output"];
using (var echo = LauncherExe.StartTracked(Environment.ProcessPath!, joinArgs, AppContext.BaseDirectory,
    new Dictionary<string, string> { ["SIXM_LAUNCH_JOIN"] = "192.0.2.7:30120" }, joinOutput.Add))
{
    await echo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
    Check(echo.ExitCode == 0 && joinOutput.Contains("SIXM_LAUNCH_JOIN=[server]") &&
        joinOutput.Contains("connecting to [server]") && !joinOutput.Any(line => line.Contains("192.0.2.7")),
        "mask both the selected join address and the raw IP before recording game output");
}

joinOutput.Clear();
using (var echo = LauncherExe.StartTracked(Environment.ProcessPath!, joinArgs, AppContext.BaseDirectory,
    new Dictionary<string, string> { ["SIXM_LAUNCH_JOIN"] = "play.example.org:30120" }, joinOutput.Add))
{
    await echo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
    Check(joinOutput.Contains("resolved [server]") && joinOutput.Contains("host [server]") &&
        !joinOutput.Any(line => line.Contains("203.0.113.8") || line.Contains("play.example.org", StringComparison.OrdinalIgnoreCase)),
        "Never expose the bare hostname or the IP returned by DNS");
}

var policy = new GameBackgroundPolicy();
Check(GameBackgroundPolicy.OnlineInterval(true, true, true).TotalSeconds == 60, "hidden game limits status polling");
Check(GameBackgroundPolicy.OnlineInterval(true, false, true).TotalSeconds == 1, "visible flyout stays responsive");
Check(GameBackgroundPolicy.OnlineInterval(true, false, false).TotalSeconds == 15, "playing with launcher visible");
Check(GameBackgroundPolicy.OnlineInterval(false, true, false).TotalSeconds == 15, "ordinary minimize");
Check(GameBackgroundPolicy.OnlineInterval(false, false, false).TotalSeconds == 5, "ordinary foreground");
policy.Defer(ContentCheck.Workshop);
Check(policy.Take(true, true) == ContentCheck.None && policy.HasPending, "do not consume during a new game");
policy.Defer(ContentCheck.All);
policy.Defer(ContentCheck.Workshop);
Check(policy.Take(false, true) == ContentCheck.All && !policy.HasPending, "coalesce into one full check");
Check(policy.Take(false, true) == ContentCheck.None, "second restore does not duplicate");
policy.Defer(ContentCheck.Workshop);
Check(policy.Take(false, true) == ContentCheck.Workshop, "workshop-only startup check");
policy.Defer(ContentCheck.All);
Check(policy.Take(false, false) == ContentCheck.None && !policy.HasPending, "disabled while playing");
policy.Defer(ContentCheck.All);
policy.Clear();
Check(policy.Take(false, true) == ContentCheck.None, "manual check supersedes automatic work");
Check(WindowEcoQoS.CanChange(true, 0, 0) && WindowEcoQoS.CanChange(false, 1, 1), "UI thread opts in and restores");
Check(!WindowEcoQoS.CanChange(true, 1, 0) && !WindowEcoQoS.CanChange(true, 1, 1) &&
    !WindowEcoQoS.CanChange(false, 1, 0) && !WindowEcoQoS.CanChange(false, 3, 1), "respect outside policies");

var early = new GameExitObservation(23, DateTime.UtcNow, null, 2, null, null);
Check(early.IsStartupFailure(false) && !(early with { Seconds = 2.1 }).IsStartupFailure(false), "early exit threshold");
Check(!(early with { Code = unchecked((int)0xC000013A) }).IsStartupFailure(true), "console close excluded");
foreach (var exe in new string?[] { null, Path.Combine("folder", "game.exe") })
{
    using var probe = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--exit-observation")
        { UseShellExecute = false, CreateNoWindow = true })!;
    var exit = await GameExitObservation.ReadAsync(probe, exe, default).WaitAsync(TimeSpan.FromSeconds(10));
    Check(exit is { Code: 23, Seconds: >= 0 } && (exe is null
        ? exit.Value is { PublicProcessId: null, Executable: null } : exit.Value.Executable == "game.exe"), "process evidence privacy");
}
const string banner = "SAFE MODE: crash-recovery overrides for this run only";
const string strict = "SAFE MODE (strict): crash-recovery overrides for this run only";
foreach (var line in new[] { banner, strict })
{
    Check(LarpSafeMode.IsBanner(line), "stdout");
    Check(LarpSafeMode.IsBanner("[INFO ] 12:00 INFO larp::safe_mode: " + line), "tracing");
}
Check(!LarpSafeMode.IsBanner("safe mode: LARP_SAFE_MODE=0 refused the automatic Safe Mode request"), "refusal");
Check(!LarpSafeMode.IsBanner("previous run printed " + banner), "unrelated output");

const string header = "larp-safe-mode-marker=1";
const string path = @"\\?\D:\Game=1\game.exe";
const string marker = $"{header}\npath={path}\nsize=10\nmodified=100\n";
bool Matches(string text) => LarpSafeMode.Matches(text, path, 10, DateTime.UnixEpoch.AddTicks(1));
Check(Matches(marker) && Matches(marker.Replace("\n", "\r\n")), "Larp marker fields");
Check(!Matches(marker.Replace("=1\npath", "=2\npath")), "unknown marker version");
Check(!Matches(marker.Replace("game.exe", "other.exe")), "other executable");
Check(!Matches(marker.Replace("size=10", "size=11")), "size mismatch");
Check(!Matches(marker.Replace("modified=100", "modified=101")), "timestamp mismatch");
Check(!Matches(marker + "size=10") && !Matches(marker + "extra=1") && !Matches(header), "malformed marker");

var plan = new LaunchPlan
{
    Exe = "larp.exe", Args = ["run", @"Game\game.exe", "--execute"],
    Env = new() { ["LARP_SAFE_MODE"] = "", ["LARP_SAFE_STRICT"] = "" },
    Workdir = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath(),
        "session-" + Guid.NewGuid().ToString("N")),
};
Check(LarpSafeMode.EnvironmentFor(plan, LarpSafeMode.Choice.NormalOnce)["LARP_SAFE_MODE"] == "0"
    && plan.Env["LARP_SAFE_MODE"] == "", "per-start opt-out must not carry into retries");
plan.Env["LARP_SAFE_MODE"] = "off";
Check(LarpSafeMode.EnvironmentFor(plan, LarpSafeMode.Choice.Safe)["LARP_SAFE_MODE"] == "", "restore automatic budgets");
plan.Env["LARP_SAFE_MODE"] = "yes";
Check(LarpSafeMode.EnvironmentFor(plan, LarpSafeMode.Choice.NormalOnce)["LARP_SAFE_MODE"] == "yes", "explicit safe");
plan.Env["LARP_SAFE_MODE"] = "";
plan.Args.Add("--safe-strict");
Check(LarpSafeMode.ExplicitlySafe(plan), "strict command line");
plan.Args.Insert(3, "--");
Check(!LarpSafeMode.ExplicitlySafe(plan), "title arguments");
try
{
    LarpSafeMode.EnvironmentFor(plan, LarpSafeMode.Choice.Cancel);
    throw new InvalidOperationException("cancel continued to process creation");
}
catch (OperationCanceledException) { checks++; }

if (OperatingSystem.IsWindows())
{
    string game = Path.Combine(plan.Workdir, "Game");
    string file = Path.Combine(game, "game.exe");
    string cache = game + ".larp-cache";
    string custom = Path.Combine(plan.Workdir, "Custom");
    string local = Path.Combine(plan.Workdir, "Local");
    try
    {
        Directory.CreateDirectory(game);
        File.WriteAllText(file, "test");
        long ns = (File.GetLastWriteTimeUtc(file).Ticks - DateTime.UnixEpoch.Ticks) * 100;
        string record = $"{header}\npath=\\\\?\\{file}\nsize=4\nmodified={ns}\n";
        void WriteMarker(string dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "safe-mode.marker"), record);
        }
        plan.Env["LOCALAPPDATA"] = local;
        plan.Env["LARP_CACHE_DIR"] = "";
        plan.Env["LARP_GAME_DIR"] = game;
        WriteMarker(cache);
        Check(LarpSafeMode.HasMatchingMarker(plan), "default game sibling");
        plan.Env["LARP_CACHE_DIR"] = "Custom";
        Check(!LarpSafeMode.HasMatchingMarker(plan), "explicit cache must take priority");
        WriteMarker(custom);
        Check(LarpSafeMode.HasMatchingMarker(plan), "relative cache override");
        File.WriteAllBytes(Path.Combine(custom, "safe-mode.marker"), [0xff]);
        Check(!LarpSafeMode.HasMatchingMarker(plan), "invalid UTF-8");
        plan.Env["LARP_CACHE_DIR"] = plan.Env["LARP_GAME_DIR"] = "";
        WriteMarker(Path.Combine(local, "larp", "cache"));
        Check(LarpSafeMode.HasMatchingMarker(plan), "per-user default");
        File.AppendAllText(file, "!");
        Check(!LarpSafeMode.HasMatchingMarker(plan), "obsolete marker after update");
        Check(File.ReadAllText(Path.Combine(cache, "safe-mode.marker")) == record, "read only");
    }
    finally
    {
        if (Directory.Exists(plan.Workdir)) Directory.Delete(plan.Workdir, true);
    }
}

using var first = new Process();
using var second = new Process();
var stops = new GameSettingsSession.StopRequests();
Check(stops.ActionFor(first, 100) == GameSettingsSession.StopAction.Close, "request a normal exit first");
stops.Record(first, sent: true, 100);
Check(stops.RemainingGraceMs(first, 100) == 2000 && stops.RemainingGraceMs(first, 1600) == 500
    && stops.RemainingGraceMs(first, 2101) == 0, "explicit stop keeps the first close deadline");
Check(stops.ActionFor(first, 101) == GameSettingsSession.StopAction.Wait
    && stops.ActionFor(first, 2099) == GameSettingsSession.StopAction.Wait, "guard against a double click");
Check(stops.ActionFor(first, 2100) == GameSettingsSession.StopAction.Force, "force after grace period");
Check(stops.ActionFor(second, 2100) == GameSettingsSession.StopAction.Close, "do not force another process");
stops.Record(second, sent: false, 2100);
Check(stops.ActionFor(second, 2101) == GameSettingsSession.StopAction.Force, "no closeable window");
stops.Clear(first);
Check(!stops.Requested(first) && stops.ActionFor(first, 3100) == GameSettingsSession.StopAction.Close, "clear on exit");
first.StartInfo.Environment.Clear();
first.StartInfo.Environment["LARP_UPSCALER"] = "fsr";
first.StartInfo.Environment["LARP_SHARPENING"] = "1";
first.StartInfo.Environment["LARP_FRAME_RATE"] = "60";
first.StartInfo.Environment["LARP_UNRELATED"] = "ignore";
first.StartInfo.Environment["UNRELATED"] = "ignore";
second.StartInfo.Environment.Clear();
second.StartInfo.Environment["LARP_FRAME_GENERATION"] = "off";
var initial = new GameSettingsSession.Run("test");
var retry = new GameSettingsSession.Run("retry", recovery: true);
int events = 0;
void BrokenObserver() => throw new InvalidOperationException();
GameSettingsSession.Changed += BrokenObserver;
GameSettingsSession.Changed += () => events++;
var exitRequest = new GameSettingsSession.DeferredExit();
Check(!exitRequest.Request(), "immediate launcher exit without a game");
initial.Started(first);
GameSettingsSession.Changed -= BrokenObserver;
Check(events == 1, "healthy game settings listener survives failing predecessor");
Check(exitRequest.Request() && !exitRequest.TryComplete(), "hold launcher exit while a game is tracked");
Check(stops.ActionFor(first, 9999) == GameSettingsSession.StopAction.Close, "launcher exit did not request a stop");
exitRequest.Cancel();

Check(GameSettingsSession.IsRunning && !GameSettingsSession.SafeMode && GameSettingsSession.Overrides.Count == 3,
    "graphics allowlist");
Check(initial.ConfirmSafeMode() && !initial.ConfirmSafeMode() && GameSettingsSession.SafeMode, "idempotent banner");
retry.Started(second);
GameSettingsSession.Ended(first);
Check(!exitRequest.TryComplete(), "older game exit cannot end launcher while retry runs");
Check(exitRequest.Request() && !exitRequest.TryComplete(), "no closeable window still waits for game exit");
Check(GameSettingsSession.Recovery && !GameSettingsSession.SafeMode && GameSettingsSession.Repo == "retry"
    && GameSettingsSession.Overrides["LARP_FRAME_GENERATION"] == "off", "late previous exit");
GameSettingsSession.Ended(second);
Check(exitRequest.TryComplete() && !exitRequest.TryComplete(), "one launcher exit after last game ends");
Check(!retry.ConfirmSafeMode() && !GameSettingsSession.IsRunning && !GameSettingsSession.Recovery
    && GameSettingsSession.Overrides.Count == 0 && GameSettingsSession.Repo == "" && events == 4, "exit cleanup");
new GameSettingsSession.Run("reopen").Started(first);
stops.Record(first, sent: true, 0);
Check(exitRequest.Request() && !exitRequest.TryComplete() &&
    stops.ActionFor(first, 5000) == GameSettingsSession.StopAction.Force, "stop expiry alone cannot complete launcher exit");
exitRequest.Cancel();
GameSettingsSession.Ended(first);
Check(!exitRequest.TryComplete(), "reopening launcher cancels deferred exit");
LaunchSessionChecks.Run(Check);
Console.WriteLine($"{checks} game session checks passed");
