using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    internal static async Task<WorkshopOperationResult> InstallPackAsync(WorkshopItem item, ModTargetBuild target,
        WorkshopInstalledRecord? previous, IEnumerable<string> selected, IEnumerable<string> pinned,
        string language, CancellationToken cancellation, IEnumerable<string>? skip = null,
        IEnumerable<string>? repair = null, bool repairOnly = false, bool keepInstalled = false)
    {
        if (item is not { Kind: "mod", PackageMode: "mod-pack", Pack: { } pack } ||
            !item.TargetRepos.Contains(target.Repo, StringComparer.OrdinalIgnoreCase) ||
            !SupportsWorkshopBuild(item.Id, target) || !IsCompatibleWorkshopPackage(item) ||
            !LoadDeployedBuilds().Contains(target))
            return new(false, InvalidPackageNotice(language));
        if (pack.Layout == "ursa-v1" && !SupportsUrsaPackTarget(pack, target))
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

        using var operation = LauncherRuntime.PortOperation.TryEnterUpdate();
        if (operation == null) return new(false, OperationBusy(language));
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
        var report = CurrentByteProgress.Value;
        try
        {
            foreach (var component in plan.Downloads)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!LauncherWorkshopCatalogParser.TryPackage(component.PackageUrl, "", component.SizeBytes,
                    component.Sha256, out var uri)) return new(false, InvalidPackageNotice(language));
                string file = Path.Combine(stage.Root, $"{archives.Count}.zip");
                long offset = completed;
                using var scope = PushByteProgress((bytes, _) => report?.Invoke(offset + bytes, total));
                var download = await DownloadAndVerifyAsync(uri!, file, component.Sha256, null,
                    cancellation, null, language, component.SizeBytes).ConfigureAwait(false);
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
