using LauncherVI;
using LauncherVI.Engine;
using Space = LauncherVI.LaunchPreflight.Space;

int passed = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
    passed++;
}

const long mib = 1L << 20;
Check(LaunchPreflight.DiskSpace(-1) == Space.Unknown, "unknown space");
Check(LaunchPreflight.DiskSpace(0) == Space.Critical, "full");
Check(LaunchPreflight.DiskSpace(256 * mib - 1) == Space.Critical, "critical");
Check(LaunchPreflight.DiskSpace(256 * mib) == Space.Low, "low");
Check(LaunchPreflight.DiskSpace(2048 * mib) == Space.Normal, "normal");
Check(!LaunchPreflight.MissingWorkdir(""), "inherited working directory");
Check(!LaunchPreflight.MissingWorkdir(AppContext.BaseDirectory), "existing directory");
Check(LaunchPreflight.MissingWorkdir(typeof(LaunchPlan).Assembly.Location), "file as directory");
Check(LaunchPreflight.MissingWorkdir(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString())), "missing folder");
Check(LaunchPreflight.CheckDisk("") == Space.Unknown, "no shader cache");

string configured = OperatingSystem.IsWindows() ? @"D:\cache" : "/default/cache";
string effective = OperatingSystem.IsWindows() ? @"Z:\trial\cache" : "/trial/cache";
var cachePlan = new LaunchPlan
{
    Env = new() { ["DARNER_CACHE_DIR"] = configured, ["darner_cache_dir"] = effective, ["OTHER_CACHE"] = configured },
    Context = new() { ["cacheDir"] = configured },
};
Check(LaunchPreflight.CacheDirectory(cachePlan, ["DARNER_CACHE_DIR"]) == effective, "final override on another volume");
Check(LaunchPreflight.CacheDirectory(cachePlan, ["OTHER_CACHE"]) == configured, "only the declared variable applies");
Check(LaunchPreflight.CacheDirectory(cachePlan, ["DARNER_CACHE_DIR", "OTHER_CACHE"]) == "", "ambiguous volumes");
Check(LaunchPreflight.CacheDirectory(cachePlan, ["MISSING"]) == "", "unknown environment key");
Check(LaunchPreflight.CacheDirectory(cachePlan, []) == "", "unsupported shader cache");
foreach (string unknown in new[] { "", "relative/cache", effective + "/{cacheDir}", effective + "/%ENV%" })
{
    cachePlan.Env["OTHER_CACHE"] = unknown;
    Check(LaunchPreflight.CacheDirectory(cachePlan, ["OTHER_CACHE"]) == "", "unknown cache path");
}

var plan = new LaunchPlan
{
    Exe = "port.exe", Workdir = "dir", Args = ["--preset", "custom"], Notes = ["preset"],
    Context = new() { ["profile"] = "manual" },
    Env = new()
    {
        ["larp_upscaler"] = "DLSS", ["LARP_FRAME_GENERATOR"] = "dlss", ["LARP_FRAME_GENERATION"] = "3x",
        ["VICTORY_DLSS"] = "1", ["VICTORY_DLSS_FRAMEGEN"] = "1", ["VICTORY_DLSS_FG_MULT"] = "6",
        ["LEONIDA_UPSCALE"] = "dlss", ["LEONIDA_FRAME_GEN"] = "6", ["LARP_DLSS_PATH"] = "runtime", ["USER_DLSS"] = "1",
    }
};
var trial = LaunchPreflight.WithoutDlss(plan)!;
Check(trial.Env["LARP_UPSCALER"] == "off" && trial.Env["LARP_FRAME_GENERATION"] == "off", "LARP overrides");
Check(trial.Env["LEONIDA_UPSCALE"] == "off" && trial.Env["LEONIDA_FRAME_GEN"] == "0", "Leonida override");
Check(trial.Env["VICTORY_DLSS"] == "0" && trial.Env["VICTORY_DLSS_FRAMEGEN"] == "0"
    && trial.Env["VICTORY_DLSS_FG_MULT"] == "0", "Victory overrides");
Check(trial.Env["USER_DLSS"] == "1" && trial.Env["LARP_DLSS_PATH"] == "runtime", "unrelated keys");
Check(trial.Exe == plan.Exe && trial.Workdir == plan.Workdir && trial.Args.SequenceEqual(plan.Args), "plan identity");
trial.Context.Clear();
trial.Args.Clear();
trial.Notes.Clear();
Check(plan.Env["larp_upscaler"] == "DLSS" && plan.Context.Count == 1 && plan.Args.Count == 2 && plan.Notes.Count == 1,
    "trial must not mutate the original, including later runtime writes");
Check(LaunchPreflight.WithoutDlss(trial) == null, "unchanged plan needs no prompt");
var forced = new LaunchPlan { Args = ["--set", "VICTORY_DLSS=1"], Env = new() { ["LARP_UPSCALER"] = "dlss" } };
Check(LaunchPreflight.WithoutDlss(forced, out bool locked) == null && locked, "no partial fallback with explicit DLSS");
forced.Args.Add("--set=VICTORY_DLSS=0");
Check(LaunchPreflight.WithoutDlss(forced, out locked) != null && !locked, "last --set wins");
forced.Args.AddRange(["--", "--set=VICTORY_DLSS=1"]);
Check(LaunchPreflight.WithoutDlss(forced, out locked) != null && !locked, "ignore passthrough arguments");
foreach (int multiplier in Enumerable.Range(2, 5))
{
    string count = multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture);
    var larp = new LaunchPlan { Env = new() { ["LARP_FRAME_GENERATOR"] = "DLSS", ["LARP_FRAME_GENERATION"] = count + "x",
        ["LARP_UPSCALER"] = "fsr" } };
    var once = LaunchPreflight.WithoutDlss(larp);
    Check(once?.Env["LARP_FRAME_GENERATION"] == "off" && once.Env["LARP_UPSCALER"] == "fsr"
        && larp.Env["LARP_FRAME_GENERATION"] == count + "x" && LaunchPreflight.WithoutDlss(once) == null,
        $"LARP DLSS frame generation only {count}x");
    var leonida = new LaunchPlan { Env = new() { ["LEONIDA_FRAME_GEN"] = count, ["LEONIDA_FSR_FRAMEGEN"] = "1" } };
    var adjusted = LaunchPreflight.WithoutDlss(leonida);
    Check(adjusted?.Env["LEONIDA_FRAME_GEN"] == "0" && adjusted.Env["LEONIDA_FSR_FRAMEGEN"] == "1"
        && leonida.Env["LEONIDA_FRAME_GEN"] == count && LaunchPreflight.WithoutDlss(adjusted) == null,
        $"Leonida DLSS multiplier {count}");
}
foreach (string algorithm in new[] { "fsr", "xess", "mvfg", "ditto" })
{
    var mixed = new LaunchPlan { Env = new() { ["LARP_FRAME_GENERATOR"] = algorithm, ["LARP_FRAME_GENERATION"] = "2x" } };
    Check(LaunchPreflight.WithoutDlss(mixed) == null, $"preserve {algorithm}");
    mixed.Env["LARP_UPSCALER"] = "dlss";
    Check(LaunchPreflight.WithoutDlss(mixed)?.Env["LARP_FRAME_GENERATION"] == "2x", $"preserve {algorithm} with DLSS scaling");
}
foreach (string? count in new string?[] { null, "off", "default", "0", "unknown" })
{
    var inactive = new LaunchPlan { Env = new() { ["LARP_FRAME_GENERATOR"] = "dlss", ["LEONIDA_FRAME_GEN"] = "0" } };
    if (count != null) inactive.Env["LARP_FRAME_GENERATION"] = count;
    Check(LaunchPreflight.WithoutDlss(inactive) == null, $"inactive or unspecified {count}");
}
Check(LaunchPreflight.WithoutDlss(new() { Env = new() { ["LARP_FRAME_GENERATION"] = "2x",
    ["LARP_UPSCALER"] = "fsr", ["VICTORY_DLSS"] = "auto", ["LEONIDA_FSR_FRAMEGEN"] = "1" } }) == null,
    "no false positives");
var legacy = new LaunchPlan { Env = new() { ["larp_generator"] = "Dlss", ["LARP_FRAME_GENERATION"] = "2X" } };
Check(LaunchPreflight.WithoutDlss(legacy)?.Env["LARP_FRAME_GENERATION"] == "off", "legacy generator");
legacy.Env["LARP_FRAME_GENERATOR"] = "xess";
Check(LaunchPreflight.WithoutDlss(legacy) == null, "canonical generator wins");
Console.WriteLine($"PASS {passed} launch preflight checks");
