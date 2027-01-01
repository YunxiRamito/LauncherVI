using System.IO;
using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal static class LaunchAdvisories
{
    internal static Task<LaunchPlan?> ReviewAsync(LauncherJob job, string repo, InstalledPort installed,
        LaunchPlan plan, LarpSafeMode.Choice mode, RepositoryVersion? version, IEnumerable<string> adapterKeys,
        Func<bool> current, string language, Func<string, string> text,
        Func<PreflightPrompt, Task<PreflightAnswer>> confirm, Action<PreflightDestination> navigate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var contract = version?.ShaderCache;
        IEnumerable<string> cacheKeys = contract is null
            ? adapterKeys
            : contract.Supported ? [contract.EnvironmentVariable] : [];
        string cache = LaunchPreflight.CacheDirectory(plan, cacheKeys);
        var build = new ModTargetBuild(repo, installed.Version, "", installed.PortDir);
        bool safe = mode == LarpSafeMode.Choice.Safe || (LauncherPortRegistry.IsLarpFamily(repo)
            || string.Equals(Path.GetFileName(plan.Exe), "larp.exe", StringComparison.OrdinalIgnoreCase))
            && LarpSafeMode.ExplicitlySafe(plan);

        string format = text("smartPreflightDependency");
        return SmartPreflight.RunAsync(plan, cache, safe, () => LauncherGpuInventory.DlssAdvisoryKey("dlss") != null,
            ct => LauncherWorkshopStore.LaunchModWarning(build, language, format, ct), current,
            text, text("healthResult_" + LauncherHealthCodes.StorageDiskLow), (message, level) => job.Log(message, level),
            confirm, navigate, token);
    }
}
