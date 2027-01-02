using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    internal static bool IsOnlinePack(WorkshopItem item) =>
        item is { Kind: "mod", Id: "community.ursa", PackageMode: "mod-pack",
            Pack: { Layout: "ursa-v2", ActivationProvider: "ursa" } };

    // The server has already selected a deployment. A different compatible build is never a substitute.
    internal static ModTargetBuild? OnlinePackTarget(WorkshopItem item, IEnumerable<ModTargetBuild> builds,
        string repo, string version, string directory)
    {
        if (!IsOnlinePack(item) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(directory))
            return null;
        var matches = builds.Where(b => !b.IsCustom && !string.IsNullOrWhiteSpace(b.FileName) &&
            b.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase) && b.Version == version &&
            LauncherWorkshopRegistry.SameNormalizedPath(b.Directory, directory)).Take(2).ToArray();
        return matches is [var target] && PackSupportsBuild(item, target) && SupportsUrsaPackTarget(item.Pack!, target)
            ? target : null;
    }

    private static bool PackSupportsBuild(WorkshopItem item, ModTargetBuild target) =>
        !target.IsCustom && item is { Kind: "mod", PackageMode: "mod-pack", Pack: not null } &&
        item.TargetRepos.Contains(target.Repo, StringComparer.OrdinalIgnoreCase) &&
        SupportsWorkshopBuild(item.Id, target) && IsCompatibleWorkshopPackage(item);

    internal static bool SupportsDeploymentPack(WorkshopItem item, ModTargetBuild target) =>
        item.Pack is { Components: [{ Required: true }, ..] } pack && PackSupportsBuild(item, target) &&
        LauncherVersionRequirement.Allows(item.MinLauncherVersion) &&
        (pack.Layout == "mods-dir" || pack.Layout == "ursa-v1" && item.Id == "community.ursa" && SupportsUrsaPackTarget(pack, target)) &&
        pack.Components.All(c => LauncherWorkshopCatalogParser.TryPackage(c.PackageUrl, "", c.SizeBytes, c.Sha256, out _));

    // Launch and deployment already own the exclusive port lease. Only a fresh, explicitly
    // selected pack can use this path; publication still acquires the repository write lock.
    internal static Task<WorkshopOperationResult> InstallDeploymentPackUnderOperationAsync(WorkshopItem item,
        ModTargetBuild target, string[]? selected, string language, CancellationToken cancellation,
        Action<long, long>? report = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!SupportsDeploymentPack(item, target) || selected is not { Length: > 0 } ||
            item.Pack!.Components.Any(c => c.Required && !selected.Contains(c.Id, StringComparer.OrdinalIgnoreCase)))
            return Task.FromResult(RepairChanged(language));
        return InstallPackCoreAsync(item, target, null, selected, [], language, cancellation, underOperation: true, report: report);
    }

    internal static Task<WorkshopOperationResult> InstallPackAsync(WorkshopItem item, ModTargetBuild target,
        WorkshopInstalledRecord? previous, IEnumerable<string> selected, IEnumerable<string> pinned,
        string language, CancellationToken cancellation, IEnumerable<string>? skip = null,
        IEnumerable<string>? repair = null, bool repairOnly = false, bool keepInstalled = false,
        Action<long, long>? report = null) =>
        InstallPackCoreAsync(item, target, previous, selected, pinned, language, cancellation, false,
            skip, repair, repairOnly, keepInstalled, report);

    private static async Task<WorkshopOperationResult> InstallPackCoreAsync(WorkshopItem item, ModTargetBuild target,
        WorkshopInstalledRecord? previous, IEnumerable<string> selected, IEnumerable<string> pinned,
        string language, CancellationToken cancellation, bool underOperation, IEnumerable<string>? skip = null,
        IEnumerable<string>? repair = null, bool repairOnly = false, bool keepInstalled = false,
        Action<long, long>? report = null)
    {
        if (item.Pack is not { } pack || !PackSupportsBuild(item, target) || !LoadDeployedBuilds().Contains(target))
            return new(false, InvalidPackageNotice(language));
        if (pack.IsUrsa && !SupportsUrsaPackTarget(pack, target))
            return new(false, Loc(language, "此端口暂不支持 Ursa 的安装布局。", "此連接埠暫不支援 Ursa 的安裝配置。",
                "This port does not support the Ursa installation layout yet.",
                "このポートは Ursa のインストール構成にまだ対応していません。"));
        if (!LauncherVersionRequirement.Allows(item.MinLauncherVersion))
            return new(false, LauncherVersionRequirement.Label(item.MinLauncherVersion, language));
        if (repairOnly ? previous == null || repair == null : repair?.Any() == true)
            return RepairChanged(language);
        if (previous != null && (!ValidPackInstallation(item, previous) || !MatchesPackTarget(previous, target) ||
            (previous.PackTargetPrefix ?? "") != (UrsaTargetProfile(pack, target)?.Prefix ?? "")))
            return RepairChanged(language);

        using var operation = underOperation ? null : TryBeginModUpdate();
        if (!underOperation && operation == null) return new(false, OperationBusy(language));
        WorkshopPackPlan plan;
        try
        {
            // Recheck the file set after confirmation without blocking the dispatcher.
            plan = repairOnly
                ? await Task.Run(() => WorkshopPackPlanner.PlanRepair(pack, previous!, repair!, language),
                    cancellation).ConfigureAwait(false)
                : WorkshopPackPlanner.Plan(pack, previous, selected, pinned, language, skip, keepInstalled);
        }
        catch (InvalidOperationException error) { return new(false, error.Message); }

        using var stage = new PackageStage();
        var archives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long total = plan.Downloads.Sum(c => c.SizeBytes);
        long completed = 0;
        try
        {
            foreach (var component in plan.Downloads)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!LauncherWorkshopCatalogParser.TryPackage(component.PackageUrl, "", component.SizeBytes,
                    component.Sha256, out var uri)) return new(false, InvalidPackageNotice(language));
                string file = Path.Combine(stage.Root, $"{archives.Count}.zip");
                long offset = completed;
                var meter = new TransferProgress(null, (bytes, _) => report?.Invoke(offset + bytes, total));
                // All archives coexist until publication. Reserve space for the rest of the plan.
                var download = await DownloadAndVerifyAsync(uri!, file, component.Sha256, meter,
                    cancellation, null, language, component.SizeBytes,
                    remainingArchiveBytes: total - completed - component.SizeBytes).ConfigureAwait(false);
                if (!download.Ok)
                    return new(false, $"{component.LocalizedTitle(language)} · {download.Error}");
                archives.Add(component.Id, file);
                completed += component.SizeBytes;
                report?.Invoke(completed, total);
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException
            or InvalidDataException)
        {
            return new(false, Loc(language, "组件下载失败，请检查网络和可用空间。", "元件下載失敗，請檢查網路和可用空間。",
                "Component download failed. Check your connection and free space.",
                "ダウンロードに失敗しました。ネットワークと空き容量を確認してください。"))
                { Deployment = new(ModDeploymentStage.Staging) };
        }
        cancellation.ThrowIfCancellationRequested();
        return await ApplyPackAsync(item, target, previous, plan, archives, language, cancellation)
            .ConfigureAwait(false);
    }
}
