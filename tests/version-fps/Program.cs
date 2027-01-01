using LauncherVI;

int checks = 0;
void Check(bool ok, string behavior)
{
    if (!ok) throw new InvalidOperationException(behavior);
    checks++;
}

const string gpu = "NVIDIA GeForce RTX 4060 Ti";
const string owner = "Alpha/Coast";
var site = PortWatchParser.ParseSiteStats("""
    {"repos":[null,0,{"repo":"Alpha/Coast","buildStats":[
        {"build":"1.4","avgFps":35.1,"low1Fps":22,"refFps":31.7,"fpsSamples":392,"machines":270},
        {"build":"1.4","avgFps":89,"fpsSamples":3},
        {"build":"v2","avgFps":42.7,"low1Fps":0,"fpsSamples":1,"refFps":38},
        {"build":"2","avgFps":63,"low1Fps":413,"fpsSamples":5,"machines":-1},
        {"build":"hidden","avgFps":72,"fpsSamples":0,"samples":200,"refFps":50},
        {"build":"zero","avgFps":0,"fpsSamples":266},
        {"build":"nan","avgFps":"nan","fpsSamples":23},
        {"build":"unknown","avgFps":401,"fpsSamples":3},
        {"build":"bad-ref","avgFps":49,"refFps":-3,"fpsSamples":7},null
    ],"topGpus":[
        {"gpu":"NVIDIA GeForce RTX 4060 Ti","avgFps":29.8,"fpsSamples":311},
        {"gpu":"NVIDIA GeForce RTX 4060","avgFps":15,"samples":5,"fpsSamples":0}
    ]},{"repo":"Beta/Coast","buildStats":[{"build":"1.4","avgFps":54,"fpsSamples":5}]}]}
    """)!;
var snapshot = new PortWatchSnapshot { SiteStats = site };
var (build, same) = PortWatchParser.ForPreview(snapshot, "alpha/COAST", "1.4", gpu);
Check(build is { Average: 35.1, Low1: 22, Samples: 392, Machines: 270 }, "prefer the larger exact sample");
Check(same is { AvgFps: 29.8, Samples: 311 }, "all-version GPU aggregates remain separate");
Check(build!.Estimate(gpu) == 24.7, "normalize this version using the configured GPU");
Check(build.Estimate("RTX 4070") == 31.7, "reference GPU");
Check(build.Estimate("RTX 4070 Laptop GPU") != build.Estimate("RTX 4070"), "mobile GPU");
Check(build.Estimate("RTX 40700") == null && build.Estimate("") == null, "no guessed matches");
Check(PortWatchParser.ForPreview(snapshot, "Beta/Coast", "1.4", gpu).Version?.Average == 54, "fork");
Check(PortWatchParser.ForPreview(snapshot, "Gamma/Coast", "1.4", gpu) == default, "missing owner");
Check(PortWatchParser.ForPreview(snapshot, "Coast", "1.4", gpu) == default, "bare slug");
Check(PortWatchParser.ForPreview(null, owner, "1.4", gpu) == default, "no snapshot");
Check(PortWatchParser.ForPreview(snapshot, owner, "", gpu) == default, "empty version");
Check(PortWatchParser.ForPreview(snapshot, owner, "1.4", "NVIDIA GeForce RTX 4060 Ti Laptop GPU").Gpu == null, "desktop sample not mobile");
Check(PortWatchParser.ForPreview(snapshot, owner, "1.4", "NVIDIA GeForce RTX 4060").Gpu == null, "empty GPU data");
Check(PortWatchParser.ForPreview(snapshot, owner, "1.4", "").Version == build, "community numbers without GPU");
foreach (var version in new[] { "1", "V2", "hidden", "zero", "nan", "unknown", "missing" })
    Check(PortWatchParser.ForPreview(snapshot, owner, version, gpu) == (null, same), "no version inference " + version);
var sample = PortWatchParser.ForPreview(snapshot, owner, "v2", gpu).Version;
Check(sample is { Average: 42.7, Low1: null, Samples: 1 } && sample.Estimate(gpu) == null, "small sample");
Check(PortWatchParser.ForPreview(snapshot, owner, "2", gpu).Version is { Average: 63, Machines: 0, Low1: null, Reference: null }, "invalid fields");
Check(PortWatchParser.ForPreview(snapshot, owner, "bad-ref", gpu).Version?.Estimate(gpu) == null, "invalid baseline");
snapshot.FromCache = true;
Check(PortWatchParser.ForPreview(snapshot, owner, "1.4", gpu) == (build, same) && snapshot.FromCache, "cache flag retained");
snapshot.FromCache = false;
snapshot.SiteStatsFromCache = true;
Check(snapshot.PreviewFromCache(owner, same), "successful community refresh does not mask a stale site summary");
snapshot.SiteStatsFromCache = false;
snapshot.LabSamplesFromCache = true;
Check(!snapshot.PreviewFromCache(owner, same), "fresh GPU summary unaffected by old lab data");
snapshot.SiteStats = null;
snapshot.AllBuilds = [new() { Id = "alpha", Repo = owner }];
snapshot.LabSamples = new LabSamplesData
{
    Gpus = [gpu, "RTX 4070"],
    Builds = [new() { Id = "alpha", Points = [(0, 22, null), (0, 28, 20), (0, 990, 100), (1, 72, null)] }]
};
var lab = PortWatchParser.ForPreview(snapshot, owner, "1.4", gpu);
Check(snapshot.PreviewFromCache(owner, lab.Gpu), "lab fallback reports its own cache status");
Check(lab.Version == null && lab.Gpu is { AvgFps: 25, Samples: 2 }, "lab fallback is not versioned");
Check(PortWatchParser.ForPreview(snapshot, "Beta/Coast", "1.4", gpu) == default, "lab owner");
Check(PortWatchParser.ParseSiteStats("[]") == null && PortWatchParser.ParseSiteStats("") == null, "invalid root");
Check(FrameProjection.SelectGpu(gpu, "  ") == gpu && FrameProjection.SelectGpu(gpu, "  RTX 4070 ") == "RTX 4070", "GPU override");
var cancelled = new CancellationToken(true);
try
{
    await FrameProjection.DetectGpuAsync(cancelled);
    Check(false, "closed module skips hardware detection");
}
catch (OperationCanceledException error) { Check(error.CancellationToken == cancelled, "module cancellation propagated"); }
Check(FrameProjection.From(null, owner, "1.4", gpu).Source == FrameRateSource.Empty, "no snapshot");
Check(FrameProjection.From(snapshot, owner, "1.4", gpu) is
    { Source: FrameRateSource.Device, Rate: 25, SummaryCached: true, DetailsCached: true }, "lab fallback");
snapshot.SiteStats = site;
Check(FrameProjection.From(snapshot, owner, "1.4", gpu) is
    { Source: FrameRateSource.Estimate, Rate: 24.7, SummaryCached: false }, "estimate wins");
Check(FrameProjection.From(snapshot, owner, "v2", gpu) is
    { Source: FrameRateSource.Version, Rate: 42.7 }, "version before device");
var project = site.Repos.First(r => r.Repo == owner);
project.AvgFps = 53;
Check(FrameProjection.From(snapshot, "alpha/COAST", "", gpu) is
    { Source: FrameRateSource.Repository, Rate: 53 }, "repo without version");
project.ByGpu.Clear();
Check(FrameProjection.From(snapshot, owner, "v2", gpu) is
    { Source: FrameRateSource.Version, SummaryCached: false, DetailsCached: true }, "lab reference only marks details");
Console.WriteLine($"PASS {checks} version preview checks");
