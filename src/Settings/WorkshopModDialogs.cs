using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

internal sealed record ModRepoPickerResult(
    bool Confirmed,
    bool GoToRepoPicker,
    IReadOnlyList<ModTargetBuild> InstallTargets,
    IReadOnlyList<WorkshopInstalledRecord> RemoveRecords,
    WorkshopModConflict? ManageConflict = null,
    IReadOnlyList<WorkshopItem>? SelectedCompanionPlugins = null);

internal sealed class CompanionSelectionSection
{
    internal required StackPanel Root { get; init; }
    internal required IReadOnlyList<(ResolvedWorkshopCompanion Companion, Border Card, CheckBox Box)> Rows { get; init; }

    internal IReadOnlyList<WorkshopItem> GetSelectedPlugins(IReadOnlySet<string>? activePluginIds = null)
    {
        var result = new List<WorkshopItem>();
        foreach (var (companion, card, box) in Rows)
        {
            if (card.Visibility != Visibility.Visible)
                continue;
            if (!companion.CanInstallOrUpdate || companion.PluginItem is null)
                continue;
            if (activePluginIds is not null && !activePluginIds.Contains(companion.Declaration.Id))
                continue;
            if (companion.Declaration.Required || box.IsChecked == true)
                result.Add(companion.PluginItem);
        }
        return result;
    }
}

/// <summary>
/// Shared WinUI 3 <see cref="ContentDialog"/> flows for Workshop &amp; local Mod multi-repo
/// installation, management, and prerequisite dependency confirmation.
/// </summary>
internal static class WorkshopModDialogs
{
    // Use the same dependency graph as installation. The heading describes requirements,
    // while each build reports only what is still missing on that build.
    internal sealed record Requirement(string Id, string Name, WorkshopItem? Item);

    internal static Requirement[] Requirements(WorkshopItem item, IReadOnlyList<WorkshopItem> catalog, string language)
    {
        if (item.EffectiveDependencies.Count == 0) return [];
        var plan = LauncherWorkshopCatalogParser.ResolveDependencies(item, catalog,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var known = plan.MissingDependencies.Select(dep => new Requirement(dep.Id, dep.LocalizedTitle(language), dep));
        var unknown = plan.UnresolvedDependencyIds.Select(id => new Requirement(id, id.ToLowerInvariant() switch
        {
            LauncherWorkshopCatalogParser.ViseRuntimeId => "VISE",
            "community.vise-luau" => "VISE Luau",
            _ => id,
        }, null));
        return known.Concat(unknown).DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string RequiredCount(int count, string language) => LauncherWorkshopStore.Loc(language,
        $"需要 {count} 个前置 Mod", $"需要 {count} 個前置 Mod",
        count == 1 ? "Requires 1 prerequisite Mod" : $"Requires {count} prerequisite Mods",
        $"前提 Mod が {count} 個必要です");

    private static string RemainingCount(int n, string language) => LauncherWorkshopStore.Loc(language,
        $"还需安装 {n} 个前置 Mod", $"還需安裝 {n} 個前置 Mod",
        n == 1 ? "1 prerequisite Mod to install" : $"{n} prerequisite Mods to install",
        $"未導入の前提 Mod は {n} 個です");

    internal static string TargetLabel(ModTargetBuild build, Func<string, string, string> loc) =>
        build.IsCustom ? $"{loc("customRepository", "自定义仓库")} · {build.FileName}" : build.Repo;

    internal static bool SupportsCustomTarget(WorkshopItem item, ModTargetBuild build) =>
        LauncherWorkshopStore.SupportsCustomMod(item) && LauncherWorkshopStore.SupportsWorkshopBuild(item.Id, build);

    internal static string CustomPickerIntro(string language) => LauncherWorkshopStore.Loc(language,
        "请选择安装位置。自定义仓库默认不勾选。", "請選擇安裝位置。自訂倉庫預設不勾選。",
        "Choose where to install. The custom repository is not selected by default.",
        "インストール先を選択してください。カスタムリポジトリは初期状態では選択されません。");

    internal static string CustomUnsupported(string language) => LauncherWorkshopStore.Loc(language,
        "自定义仓库仅支持安装到 mods/ 或 DLL_Loader/dlls/ 的普通 Mod。",
        "自訂倉庫僅支援安裝至 mods/ 或 DLL_Loader/dlls/ 的一般 Mod。",
        "Custom repositories only support regular Mods installed in mods/ or DLL_Loader/dlls/.",
        "カスタムリポジトリでは mods/ または DLL_Loader/dlls/ に配置する通常の Mod のみ対応しています。");

    private static (string Text, bool Available) BuildRequirements(IReadOnlyList<Requirement> required,
        ModTargetBuild build, IReadOnlyList<WorkshopInstalledRecord> installed, string language)
    {
        var missing = new List<string>();
        var unavailable = new List<string>();
        foreach (var dep in required)
        {
            var record = installed.FirstOrDefault(r => r.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopStore.MatchesTargetBuild(r, build));
            if (record is not null && !LauncherWorkshopStore.DependencyActive(record))
                unavailable.Add(dep.Name);
            else if (dep.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase))
            {
                if (LauncherWorkshopStore.VisePrefix(build.Directory) is null)
                    (build.IsCustom ? unavailable : missing).Add(dep.Name);
            }
            else if (record is null)
            {
                if (dep.Item is not { } item || !item.TryPackage(out _) ||
                    !LauncherVersionRequirement.Allows(item.MinLauncherVersion) ||
                    (build.IsCustom && !SupportsCustomTarget(item, build)) ||
                    (item.TargetRepos.Count != 0 && !item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase)))
                    unavailable.Add(dep.Name);
                else
                    missing.Add(dep.Name);
            }
        }
        if (unavailable.Count > 0)
            return (LauncherWorkshopStore.Loc(language, "前置 Mod 不可用", "前置 Mod 無法使用",
                "Unavailable prerequisite Mods", "利用できない前提 Mod") + " · " + string.Join(" / ", unavailable), false);
        int n = missing.Count;
        if (n == 0)
            return (LauncherWorkshopStore.Loc(language, "前置 Mod 已就绪", "前置 Mod 已就緒",
                "All prerequisite Mods are ready", "前提 Mod はすべて利用可能です"), true);
        return (RemainingCount(n, language) + " · " + string.Join(" / ", missing), true);
    }

    internal static string DescribeConflict(WorkshopModConflict conflict, IReadOnlyList<WorkshopItem> catalog,
        string language, Func<string, string, string> loc)
    {
        var build = conflict.Build;
        string version = string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct());
        string incoming = conflict.Incoming.LocalizedTitle(language);
        var record = conflict.Owner;
        string current = conflict.Other?.LocalizedTitle(language) ??
            (record?.SourceType == "workshop" ? catalog.FirstOrDefault(i => i.Kind == "mod" &&
                i.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase))?.LocalizedTitle(language) : null) ??
            record?.EffectiveDisplayName ?? "";
        string text = conflict.Issue switch
        {
            WorkshopDllIssue.Unsupported => loc("workshopDllUnsupported", "此构建不支持「{0}」。"),
            WorkshopDllIssue.Changed => loc("workshopDllChanged", "「{1}」的文件已变更。请核对后再安装「{0}」。"),
            WorkshopDllIssue.Occupied => loc("workshopDllExclusive", "「{1}」和「{0}」只能二选一。停用仍会占用文件名，请先卸载此构建中的「{1}」，再安装「{0}」。"),
            WorkshopDllIssue.SamePlan => loc("workshopDllPlan", "「{1}」和「{0}」需要同一个文件，无法同时安装。"),
            WorkshopDllIssue.OriginalSdlRequired => loc("workshopDllRestore", "「{0}」需要原版 SDL3.dll。请核对该构建的原文件和备份，不会覆盖现有文件。"),
            _ => loc("workshopDllUnverified", "无法核实此文件的安装记录。已保留文件，未安装「{0}」。"),
        };
        return $"{version} · {conflict.RelativePath}\n{string.Format(CultureInfo.CurrentCulture, text, incoming, current)}";
    }

    internal static async Task<ModRepoPickerResult> ShowRepoPickerDialogAsync(LauncherUpdateCoordinator coordinator,
        XamlRoot root,
        LauncherDialogTheme theme,
        string title,
        string introText,
        IReadOnlyList<ModTargetBuild> deployedBuilds,
        IReadOnlyList<string> recommendedRepos,
        IReadOnlyList<WorkshopInstalledRecord> existingRecords,
        string? targetVersion,
        string installLayout,
        string? backupNoticeText,
        Func<string, string, string> loc,
        string language,
        Action<string>? sound = null,
        WorkshopItem? viseRuntime = null,
        IReadOnlyDictionary<ModTargetBuild, WorkshopModConflict>? conflicts = null,
        IReadOnlyList<WorkshopItem>? catalog = null,
        WorkshopItem? targetItem = null,
        IReadOnlyList<WorkshopInstalledRecord>? installed = null,
        IReadOnlyList<ResolvedWorkshopCompanion>? companions = null,
        Func<bool>? canShow = null,
        Func<bool>? canPreview = null, bool keepInstalled = false, bool customSelected = false)
    {
        Requirement[] required = targetItem is null ? [] : Requirements(targetItem, catalog ?? [], language);
        bool showCount = required.Length > 1 && required.All(r => r.Item is null or { Kind: "mod" });
        if (showCount)
        {
            title += " · " + RequiredCount(required.Length, language);
            introText = string.Join(" / ", required.Select(r => r.Name)) + "\n" + introText;
        }
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var titleBrush = new SolidColorBrush(theme.Title);
        var accentBrush = new SolidColorBrush(theme.Accent);
        var itemBackground = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.Text, theme.IsDark ? 0.07 : 0.04));
        var itemBorder = new SolidColorBrush(theme.Line);
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);

        // Case 0: Zero deployed repositories on this machine -> guide user to deploy a repository first.
        if (deployedBuilds.Count == 0)
        {
            var emptyPanel = new StackPanel { Spacing = 10, MinWidth = 360 };
            emptyPanel.Children.Add(new TextBlock
            {
                Text = loc("workshopModNoReposBody",
                    "当前尚未部署任何游戏端口仓库。Mod 需要安装到已部署的仓库目录中，请先前往部署至少一个仓库。"),
                FontSize = 13,
                Foreground = titleBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
            });
            if (recommendedRepos.Count > 0)
            {
                emptyPanel.Children.Add(new TextBlock
                {
                    Text = $"{loc("workshopTargetRepos", "适配仓库：")}{string.Join(" / ", recommendedRepos)}",
                    FontSize = 12,
                    Foreground = mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            LauncherCornerStyle.Sweep(emptyPanel, theme.Rounded);
            var emptyDialog = LauncherDialog.Create(
                root,
                theme,
                title,
                emptyPanel,
                primaryButtonText: loc("workshopModGoDeployRepo", "前往部署仓库"),
                closeButtonText: loc("cancel", "取消"),
                defaultButton: ContentDialogButton.Primary);
            AutomationProperties.SetAutomationId(emptyDialog, "WorkshopModNoReposDialog");

            var emptyRes = await LauncherDialog.TryShowSerializedAsync(emptyDialog, "workshop", canShow).ConfigureAwait(true);
            if (emptyRes is null) return new ModRepoPickerResult(false, false, [], []);
            if (emptyRes == ContentDialogResult.Primary)
            {
                sound?.Invoke("selected");
                return new ModRepoPickerResult(false, true, [], []);
            }
            sound?.Invoke("back");
            return new ModRepoPickerResult(false, false, [], []);
        }

        var recommendedSet = new HashSet<string>(recommendedRepos, StringComparer.OrdinalIgnoreCase);
        bool hasRecommendationFilter = recommendedSet.Count > 0;
        var matchingBuilds = new List<ModTargetBuild>();
        var otherBuilds = new List<ModTargetBuild>();
        var custom = deployedBuilds.FirstOrDefault(b => b.IsCustom);
        bool customAllowed = custom is not null && (targetItem is not null
            ? SupportsCustomTarget(targetItem, custom)
            : !keepInstalled && installLayout is LauncherWorkshopCatalogParser.LayoutModsDir or LauncherWorkshopCatalogParser.LayoutAutoLarp);
        ResolvedModDeployMode customMode = default;
        (string Text, bool Available)? customRequirements = null;
        if (custom is not null && customAllowed)
        {
            // Custom paths may be on a slow drive. Do not probe the loader or prerequisites on the UI thread.
            (customMode, customRequirements) = await Task.Run(() =>
            {
                var mods = required.Where(r => r.Item is { Kind: "mod" }).ToArray();
                (string Text, bool Available)? status = mods.Length == 0 ? null : BuildRequirements(mods, custom, installed ?? [], language);
                return (LauncherWorkshopStore.ResolveDeployMode(installLayout, custom.Repo, custom.Directory), status);
            });
            if (canShow?.Invoke() == false) return new(false, false, [], []);
        }

        foreach (var b in deployedBuilds)
        {
            if (b.IsCustom) continue;
            if (!hasRecommendationFilter || recommendedSet.Contains(b.Repo))
                matchingBuilds.Add(b);
            else
                otherBuilds.Add(b);
        }

        WorkshopInstalledRecord? FindExisting(ModTargetBuild build) =>
            existingRecords.FirstOrDefault(r => LauncherWorkshopStore.MatchesTargetBuild(r, build));

        bool isManagingExisting = existingRecords.Count > 0;

        var rootPanel = new StackPanel { Spacing = 10, MinWidth = 400 };

        if (!string.IsNullOrWhiteSpace(introText))
        {
            rootPanel.Children.Add(new TextBlock
            {
                Text = introText,
                FontSize = 12.5,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            });
        }

        if (!string.IsNullOrWhiteSpace(backupNoticeText))
        {
            var tipBorder = new Border
            {
                Background = itemBackground,
                BorderBrush = accentBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = corner,
                Padding = new Thickness(10, 7, 10, 7),
                Child = new TextBlock
                {
                    Text = backupNoticeText,
                    FontSize = 11.5,
                    Foreground = titleBrush,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17,
                },
            };
            rootPanel.Children.Add(tipBorder);
        }

        var entries = new List<(ModTargetBuild Build, WorkshopInstalledRecord? Existing, CheckBox Box, bool CanInstall)>();
        WorkshopModConflict? manageConflict = null;
        ContentDialog? activeDialog = null;
        var listContainer = new StackPanel { Spacing = 8 };

        Border BuildRepoRow(ModTargetBuild build, bool isRecommended)
        {
            var existing = FindExisting(build);
            bool alreadyInstalled = existing is not null;
            bool keepVersion = keepInstalled || (build.IsCustom && (!customAllowed || customRequirements is { Available: false }));
            bool fixLayout = !keepVersion && alreadyInstalled && LauncherWorkshopStore.IsPandaMartLayoutFix(existing!, targetItem);
            bool isOutdated = !keepVersion && alreadyInstalled && LauncherWorkshopStore.HasModUpdate(existing!, targetVersion);
            bool defaultChecked = isManagingExisting
                ? alreadyInstalled
                : isRecommended && !(customSelected && custom is not null);

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(build.Version))
                metaParts.Add(build.Version);
            if (alreadyInstalled)
            {
                if (keepVersion)
                    metaParts.Add((existing!.Enabled ? loc("workshopModRepoInstalled", "已安装")
                        : loc("workshopModRepoInstalledDisabled", "已安装（已禁用）")) + $" v{existing.Version}");
                else if (fixLayout)
                    metaParts.Add("mods/plugins/ → VISE plugins/");
                else if (isOutdated)
                    metaParts.Add(string.Format(CultureInfo.CurrentCulture,
                        loc("workshopModRepoOutdated", "已装 v{0} → 更新至 v{1}"), existing!.Version, targetVersion));
                else if (!existing!.Enabled)
                    metaParts.Add(loc("workshopModRepoInstalledDisabled", "已安装（已禁用）"));
                else
                    metaParts.Add(loc("workshopModRepoInstalled", "已安装"));
            }

            var mode = build.IsCustom ? customMode : LauncherWorkshopStore.ResolveDeployMode(installLayout, build.Repo, build.Directory);
            bool canInstall = true;
            if (build.IsCustom)
            {
                canInstall = customAllowed && customRequirements is not { Available: false };
                metaParts.Add(customAllowed ? (mode == ResolvedModDeployMode.DllLoaderDir
                    ? Path.Combine(build.Directory, "DLL_Loader", "dlls") : Path.Combine(build.Directory, "mods")) : build.Directory);
                if (!customAllowed) metaParts.Add(CustomUnsupported(language));
                else if (targetItem is not null && !recommendedSet.Contains(build.Repo))
                    metaParts.Add(loc("workshopPreviewUnverified", "作者未声明支持此仓库。"));
                if (customRequirements is { } status) metaParts.Add(status.Text);
            }
            else if (mode == ResolvedModDeployMode.VisePlugins)
            {
                string? prefix = LauncherWorkshopStore.VisePrefix(build.Directory);
                bool fetch = prefix is null && viseRuntime is not null &&
                    LauncherWorkshopStore.CanAddViseRuntime(build, viseRuntime);
                canInstall = prefix is not null || fetch;
                if (showCount && canInstall)
                {
                    var status = BuildRequirements(required, build, installed ?? [], language);
                    metaParts.Add(status.Text);
                    canInstall = status.Available;
                }
                else metaParts.Add(fetch ? language switch
                {
                    "en" => "VISE will be installed first.",
                    "ja" => "先に VISE を自動で導入します。",
                    "zh-Hant" or "zh-TW" => "將自動安裝 VISE 前置元件。",
                    _ => "将自动安装 VISE 前置组件。",
                } : canInstall ? $"VISE · {prefix}plugins/" : language switch
                {
                    "en" => "VISE unavailable. Check compatibility, disabled files and duplicate loaders.",
                    "ja" => "VISE を導入できません。互換性、無効化したファイル、ローダーの重複を確認してください。",
                    "zh-Hant" or "zh-TW" => "VISE 不可用，請檢查相容性、已停用的檔案及重複的載入器。",
                    _ => "VISE 不可用，请检查兼容性、已禁用的文件及重复的加载器。",
                });
                if (!canInstall) defaultChecked = alreadyInstalled;
            }
            else if (mode == ResolvedModDeployMode.ProxyRoot && viseRuntime is not null)
            {
                canInstall = alreadyInstalled || LauncherWorkshopStore.CanAddViseRuntime(build, viseRuntime);
                if (!canInstall) defaultChecked = false;
                metaParts.Add(canInstall ? "VISE · xinput1_4.dll" : language switch
                {
                    "en" => "Existing VISE installation or unsupported build",
                    "ja" => "VISE 導入済み、またはサポート対象外",
                    "zh-Hant" or "zh-TW" => "已有 VISE 或此版本不受支援",
                    _ => "已有 VISE 或此版本不受支持",
                });
            }
            else if (mode == ResolvedModDeployMode.ProxyRoot)
                metaParts.Add(language switch
                {
                    "en" => "Proxy mode · existing third-party files are protected",
                    "ja" => "プロキシモード · 既存の他社ファイルを保護",
                    "zh-Hant" or "zh-TW" => "代理模式 · 保護現有第三方檔案",
                    _ => "代理模式 · 保护现有第三方文件",
                });
            else if (mode == ResolvedModDeployMode.DllLoaderDir)
                metaParts.Add("DLL_Loader/dlls");

            var conflict = conflicts?.GetValueOrDefault(build);
            if (conflict is not null)
            {
                canInstall = false;
                defaultChecked = alreadyInstalled;
                metaParts.Clear();
            }
            var heading = conflict is null ? TargetLabel(build, loc) : DescribeConflict(conflict, catalog ?? [], language, loc);
            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = titleBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            if (metaParts.Count > 0)
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", metaParts),
                    FontSize = 11.5,
                    Foreground = isOutdated ? accentBrush : mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            var box = new CheckBox
            {
                Content = textStack,
                IsChecked = defaultChecked,
                IsEnabled = canInstall || alreadyInstalled,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(box, "ModTargetRepo_" + LauncherPaths.SafeSegment(build.Repo));
            AutomationProperties.SetName(box, heading);
            if (build.IsCustom) AutomationProperties.SetHelpText(box, string.Join(" · ", metaParts));

            entries.Add((build, existing, box, canInstall));
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(box);
            if (conflict is not null && conflict.Issue != WorkshopDllIssue.Unsupported)
            {
                bool manage = conflict.CanManage && catalog?.Any(i => i.Kind == "mod" &&
                    i.Id.Equals(conflict.Owner!.Id, StringComparison.OrdinalIgnoreCase)) == true;
                var button = new Button
                {
                    Content = manage ? loc("workshopDllManage", "管理已安装的 Mod") : loc("workshopDllFolder", "打开此构建目录"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                AutomationProperties.SetAutomationId(button, "ModConflict_" + LauncherPaths.SafeSegment(build.Repo + "_" + build.BuildId));
                button.Click += (_, _) =>
                {
                    sound?.Invoke("selected");
                    if (manage)
                    {
                        manageConflict = conflict;
                        activeDialog?.Hide();
                    }
                    else if (Directory.Exists(build.Directory))
                        LauncherPaths.RevealInExplorer(build.Directory);
                };
                row.Children.Add(button);
            }
            return new Border
            {
                Background = itemBackground,
                BorderBrush = alreadyInstalled ? accentBrush : itemBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = corner,
                Padding = new Thickness(10, 7, 10, 7),
                Child = row,
            };
        }

        if (custom is not null)
            listContainer.Children.Add(BuildRepoRow(custom, isRecommended: false));

        if (hasRecommendationFilter && (matchingBuilds.Count > 0 || custom is null))
        {
            listContainer.Children.Add(new TextBlock
            {
                Text = loc("workshopModRecommendedReposHeading", "已部署的适配仓库"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = titleBrush,
            });
        }

        if (matchingBuilds.Count > 0)
        {
            foreach (var b in matchingBuilds)
                listContainer.Children.Add(BuildRepoRow(b, isRecommended: true));
        }
        else if (hasRecommendationFilter && custom is null)
        {
            listContainer.Children.Add(new TextBlock
            {
                Text = loc("workshopModNoMatchingDeployed",
                    "当前尚未部署官方适配的仓库。可先点击「前往部署仓库」，或在下方「其他已部署仓库」中手动勾选安装。"),
                FontSize = 12,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (otherBuilds.Count > 0)
        {
            bool anyOtherInstalled = otherBuilds.Any(b => FindExisting(b) is not null);
            var otherPanel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var b in otherBuilds)
                otherPanel.Children.Add(BuildRepoRow(b, isRecommended: false));

            var expander = new Expander
            {
                Header = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopModOtherReposHeading", "其他已部署仓库（{0}）"), otherBuilds.Count),
                Content = otherPanel,
                IsExpanded = anyOtherInstalled || matchingBuilds.Count == 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(expander, "WorkshopModOtherReposExpander");
            listContainer.Children.Add(expander);
        }

        var visibleCompanions = (companions ?? [])
            .Where(c => c.State != WorkshopCompanionState.Unavailable || c.Declaration.Required)
            .ToList();
        CompanionSelectionSection? companionSection = visibleCompanions.Count > 0
            ? BuildCompanionSection(visibleCompanions, theme, language, loc, sound, "ModCompanionPlugin")
            : null;
        if (companionSection is not null)
        {
            companionSection.Root.Margin = new Thickness(0, 6, 0, 0);
            listContainer.Children.Add(companionSection.Root);
        }

        WorkshopInstallPreview? preview = targetItem is null ? null :
            new WorkshopInstallPreview(coordinator, theme, loc, language, sound,
                () => (canShow?.Invoke() ?? true) && (canPreview?.Invoke() ?? true));
        if (preview is not null) listContainer.Children.Add(preview.View);
        var scroll = LauncherDialog.Scroll(listContainer, maxHeight: companionSection is not null ? 380 : 320);
        scroll.Padding = new Thickness(0, 0, 12, 0);
        rootPanel.Children.Add(scroll);

        LauncherCornerStyle.Sweep(rootPanel, theme.Rounded);

        bool offerSecondaryDeployRepo = hasRecommendationFilter && matchingBuilds.Count == 0;
        var dialog = LauncherDialog.Create(
            root,
            theme,
            title,
            rootPanel,
            primaryButtonText: loc("workshopInstall", "安装"),
            secondaryButtonText: offerSecondaryDeployRepo ? loc("workshopModGoDeployRepo", "前往部署仓库") : null,
            closeButtonText: conflicts?.Count > 0 ? loc("workshopDllKeep", "保留当前") : loc("cancel", "取消"),
            defaultButton: ContentDialogButton.Primary);
        activeDialog = dialog;
        dialog.Resources["ContentDialogMaxWidth"] = 580d;
        AutomationProperties.SetAutomationId(dialog, "WorkshopModRepoPickerDialog");

        (List<ModTargetBuild> ToInstall, List<WorkshopInstalledRecord> ToRemove) ComputePlan()
        {
            var toInstall = new List<ModTargetBuild>();
            var toRemove = new List<WorkshopInstalledRecord>();
            var stillCheckedRecords = new HashSet<WorkshopInstalledRecord>(ReferenceEqualityComparer.Instance);
            foreach (var (build, existing, box, _) in entries)
            {
                if (box.IsChecked == true && existing is not null)
                    stillCheckedRecords.Add(existing);
            }
            var seenRemove = new HashSet<WorkshopInstalledRecord>(ReferenceEqualityComparer.Instance);
            foreach (var (build, existing, box, canInstall) in entries)
            {
                bool isChecked = box.IsChecked == true;
                if (isChecked)
                {
                    if (!canInstall) continue;
                    if (existing is null)
                    {
                        toInstall.Add(build);
                    }
                    else if (!keepInstalled && (LauncherWorkshopStore.HasModUpdate(existing, targetVersion) ||
                             LauncherWorkshopStore.IsPandaMartLayoutFix(existing, targetItem)))
                    {
                        toInstall.Add(build);
                    }
                }
                else if (existing is not null && !stillCheckedRecords.Contains(existing) && seenRemove.Add(existing))
                {
                    toRemove.Add(existing);
                }
            }
            return (toInstall, toRemove);
        }

        void UpdatePrimaryButton()
        {
            var (toInstall, toRemove) = ComputePlan();
            if (targetItem is not null) preview?.SetPlan([(targetItem, toInstall, required)], toRemove);
            if (companionSection is not null)
                companionSection.Root.Visibility = toInstall.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = toInstall.Count > 0 || toRemove.Count > 0;
            if (toInstall.Count > 0 && toRemove.Count > 0)
            {
                dialog.PrimaryButtonText = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopModApplyBoth", "应用（安装 {0} · 卸载 {1}）"), toInstall.Count, toRemove.Count);
            }
            else if (toInstall.Count > 0)
            {
                dialog.PrimaryButtonText = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopModInstallCount", "安装到 {0} 个仓库"), toInstall.Count);
            }
            else if (toRemove.Count > 0)
            {
                dialog.PrimaryButtonText = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopModUninstallCount", "从 {0} 个仓库卸载"), toRemove.Count);
            }
            else
            {
                dialog.PrimaryButtonText = loc("workshopModNoChanges", "无变更");
            }
        }

        foreach (var (_, _, box, _) in entries)
        {
            box.Checked += (_, _) => { sound?.Invoke("toggle"); UpdatePrimaryButton(); };
            box.Unchecked += (_, _) => { sound?.Invoke("toggle"); UpdatePrimaryButton(); };
        }
        UpdatePrimaryButton();

        var res = await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", canShow).ConfigureAwait(true);
        if (res is null) return new ModRepoPickerResult(false, false, [], []);
        if (manageConflict is not null)
            return new ModRepoPickerResult(false, false, [], [], manageConflict);
        if (res == ContentDialogResult.Secondary && offerSecondaryDeployRepo)
        {
            sound?.Invoke("selected");
            return new ModRepoPickerResult(false, true, [], []);
        }
        if (res != ContentDialogResult.Primary)
        {
            sound?.Invoke("back");
            return new ModRepoPickerResult(false, false, [], []);
        }

        var (installTargets, removeRecords) = ComputePlan();
        IReadOnlyList<WorkshopItem> selectedCompanions = installTargets.Count > 0 && companionSection is not null
            ? companionSection.GetSelectedPlugins()
            : [];
        sound?.Invoke("selected");
        return new ModRepoPickerResult(true, false, installTargets, removeRecords,
            SelectedCompanionPlugins: selectedCompanions);
    }

    internal static CompanionSelectionSection BuildCompanionSection(
        IReadOnlyList<ResolvedWorkshopCompanion> companions,
        LauncherDialogTheme theme,
        string language,
        Func<string, string, string> loc,
        Action<string>? sound = null,
        string automationIdPrefix = "ModCompanionPlugin")
    {
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var titleBrush = new SolidColorBrush(theme.Title);
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var accentBrush = new SolidColorBrush(theme.Accent);
        var controlAccentBrush = new SolidColorBrush(theme.ControlAccent);
        var onAccentBrush = new SolidColorBrush(theme.OnAccent);
        var itemBackground = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.Text, theme.IsDark ? 0.07 : 0.04));
        var itemBorder = new SolidColorBrush(theme.Line);
        var softBadgeBackground = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, theme.IsDark ? 0.22 : 0.14));
        var neutralBadgeBackground = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.Text, theme.IsDark ? 0.12 : 0.07));
        var cardCorner = new CornerRadius(theme.Rounded ? 6 : 0);
        var badgeCorner = new CornerRadius(theme.Rounded ? 4 : 0);

        var section = new StackPanel { Spacing = 6 };
        AutomationProperties.SetAutomationId(section, "WorkshopCompanionSection");

        var headingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var icon = new FontIcon
        {
            Glyph = "\uEA86",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var headingText = new TextBlock
        {
            Text = loc("workshopCompanionHeading", "配套启动器插件"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!highContrast)
        {
            icon.Foreground = accentBrush;
            headingText.Foreground = titleBrush;
        }
        headingRow.Children.Add(icon);
        headingRow.Children.Add(headingText);
        section.Children.Add(headingRow);

        Border MakePill(string text, bool emphasizeAccent, bool subtleAccent)
        {
            var pillText = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var pill = new Border
            {
                CornerRadius = badgeCorner,
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = pillText,
            };
            if (!highContrast)
            {
                if (emphasizeAccent)
                {
                    pill.Background = controlAccentBrush;
                    pillText.Foreground = onAccentBrush;
                }
                else if (subtleAccent)
                {
                    pill.Background = softBadgeBackground;
                    pillText.Foreground = accentBrush;
                }
                else
                {
                    pill.Background = neutralBadgeBackground;
                    pillText.Foreground = mutedBrush;
                }
            }
            else
            {
                pill.BorderThickness = new Thickness(1);
            }
            return pill;
        }

        var rows = new List<(ResolvedWorkshopCompanion Companion, Border Card, CheckBox Box)>(companions.Count);
        foreach (var comp in companions)
        {
            var decl = comp.Declaration;
            var plugin = comp.PluginItem;
            string pluginTitle = plugin?.LocalizedTitle(language) ?? decl.Id;

            var headerGrid = new Grid { ColumnSpacing = 6 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = pluginTitle,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (!highContrast)
                nameBlock.Foreground = titleBrush;
            Grid.SetColumn(nameBlock, 0);
            headerGrid.Children.Add(nameBlock);

            var badges = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (comp.State == WorkshopCompanionState.Installed)
            {
                badges.Children.Add(MakePill(loc("workshopCompanionInstalled", "已安装"), emphasizeAccent: false, subtleAccent: true));
            }
            else if (comp.State == WorkshopCompanionState.UpdateAvailable)
            {
                if (decl.Required)
                    badges.Children.Add(MakePill(loc("workshopCompanionRequired", "必需"), emphasizeAccent: true, subtleAccent: false));
                badges.Children.Add(MakePill(loc("workshopCompanionUpdate", "可更新"), emphasizeAccent: false, subtleAccent: true));
            }
            else if (comp.State == WorkshopCompanionState.Unavailable)
            {
                if (decl.Required)
                    badges.Children.Add(MakePill(loc("workshopCompanionRequired", "必需"), emphasizeAccent: false, subtleAccent: false));
                badges.Children.Add(MakePill(loc("workshopCompanionUnavailable", "不可用"), emphasizeAccent: false, subtleAccent: false));
            }
            else
            {
                badges.Children.Add(decl.Required
                    ? MakePill(loc("workshopCompanionRequired", "必需"), emphasizeAccent: true, subtleAccent: false)
                    : MakePill(loc("workshopCompanionRecommended", "推荐"), emphasizeAccent: false, subtleAccent: true));
            }
            Grid.SetColumn(badges, 1);
            headerGrid.Children.Add(badges);

            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(headerGrid);

            var metaParts = new List<string>();
            if (comp.State == WorkshopCompanionState.UpdateAvailable && plugin is not null)
            {
                string oldVer = (comp.InstalledVersion ?? string.Empty).TrimStart('v', 'V');
                string newVer = plugin.Version.TrimStart('v', 'V');
                metaParts.Add(string.Format(CultureInfo.CurrentCulture,
                    loc("workshopCompanionUpdateHint", "已装 v{0} → v{1}"), oldVer, newVer));
            }
            else if (plugin is not null && !string.IsNullOrWhiteSpace(plugin.Version))
            {
                metaParts.Add("v" + plugin.Version.TrimStart('v', 'V'));
            }
            string reason = decl.LocalizedReason(language);
            if (!string.IsNullOrWhiteSpace(reason))
                metaParts.Add(reason);

            if (metaParts.Count > 0)
            {
                var metaBlock = new TextBlock
                {
                    Text = string.Join(" · ", metaParts),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                };
                if (!highContrast)
                    metaBlock.Foreground = comp.State == WorkshopCompanionState.UpdateAvailable ? accentBrush : mutedBrush;
                textStack.Children.Add(metaBlock);
            }

            if (comp.State == WorkshopCompanionState.Unavailable)
            {
                string unavailableDetail = comp.UnavailableReason == "launcher-version" && plugin is not null
                    ? LauncherVersionRequirement.Label(plugin.MinLauncherVersion, language)
                    : loc("workshopCompanionUnavailableDesc", "该配套插件暂不可用，将仅安装 Mod 本体。");
                var unavailableBlock = new TextBlock
                {
                    Text = unavailableDetail,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                };
                if (!highContrast)
                    unavailableBlock.Foreground = mutedBrush;
                textStack.Children.Add(unavailableBlock);
            }
            else if (plugin is { Capabilities.Count: > 0 })
            {
                var capBlock = new TextBlock
                {
                    Text = loc("workshopCompanionCapabilitiesPrefix", "声明能力：") + string.Join(" · ", plugin.Capabilities),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                };
                if (!highContrast)
                    capBlock.Foreground = mutedBrush;
                textStack.Children.Add(capBlock);
            }

            bool isEnabled = comp.IsSelectable;
            var box = new CheckBox
            {
                Content = textStack,
                IsChecked = comp.IsCheckedByDefault,
                IsEnabled = isEnabled,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(box, $"{automationIdPrefix}_{LauncherPaths.SafeSegment(decl.Id)}");
            string accessibleState = comp.State switch
            {
                WorkshopCompanionState.Installed => loc("workshopCompanionInstalled", "已安装"),
                WorkshopCompanionState.UpdateAvailable => loc("workshopCompanionUpdate", "可更新"),
                WorkshopCompanionState.Unavailable => loc("workshopCompanionUnavailable", "不可用"),
                _ => decl.Required ? loc("workshopCompanionRequired", "必需") : loc("workshopCompanionRecommended", "推荐"),
            };
            AutomationProperties.SetName(box, $"{pluginTitle} · {accessibleState}");
            if (isEnabled)
            {
                box.Checked += (_, _) => sound?.Invoke("toggle");
                box.Unchecked += (_, _) => sound?.Invoke("toggle");
            }

            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = cardCorner,
                Padding = new Thickness(10, 7, 10, 7),
                Child = box,
            };
            if (!highContrast)
            {
                card.Background = itemBackground;
                card.BorderBrush = (comp.State == WorkshopCompanionState.Installed || decl.Required)
                    ? accentBrush
                    : itemBorder;
            }

            rows.Add((comp, card, box));
            section.Children.Add(card);
        }

        LauncherCornerStyle.Sweep(section, theme.Rounded);
        return new CompanionSelectionSection { Root = section, Rows = rows };
    }

    internal static async Task<IReadOnlyList<OrphanCompanionCandidate>> ShowCompanionUninstallDialogAsync(
        XamlRoot root,
        LauncherDialogTheme theme,
        IReadOnlyList<OrphanCompanionCandidate> candidates,
        string language,
        Func<string, string, string> loc,
        Action<string>? sound = null)
    {
        if (candidates.Count == 0)
            return [];

        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var titleBrush = new SolidColorBrush(theme.Title);
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var itemBackground = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.Text, theme.IsDark ? 0.07 : 0.04));
        var itemBorder = new SolidColorBrush(theme.Line);
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);

        var body = new StackPanel { Spacing = 10, MinWidth = 360 };
        var choices = new List<(OrphanCompanionCandidate Candidate, CheckBox Box)>();

        if (candidates.Count == 1)
        {
            var single = candidates[0];
            var prompt = new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopCompanionUninstallSingle", "是否同时移除不再使用的配套插件「{0}」？"),
                    single.DisplayName),
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
            };
            if (!highContrast)
                prompt.Foreground = titleBrush;
            body.Children.Add(prompt);
        }
        else
        {
            var prompt = new TextBlock
            {
                Text = loc("workshopCompanionUninstallMultiple", "以下配套插件已不再被任何已安装的 Mod 使用，是否同时移除？"),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
            };
            if (!highContrast)
                prompt.Foreground = titleBrush;
            body.Children.Add(prompt);

            var listPanel = new StackPanel { Spacing = 6 };
            foreach (var cand in candidates)
            {
                var itemStack = new StackPanel { Spacing = 2 };
                var nameText = new TextBlock
                {
                    Text = cand.DisplayName,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                };
                if (!highContrast)
                    nameText.Foreground = titleBrush;
                itemStack.Children.Add(nameText);

                if (!string.IsNullOrWhiteSpace(cand.PluginRecord.Version))
                {
                    var verText = new TextBlock
                    {
                        Text = $"v{cand.PluginRecord.Version.TrimStart('v', 'V')} · {cand.PluginId}",
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                    };
                    if (!highContrast)
                        verText.Foreground = mutedBrush;
                    itemStack.Children.Add(verText);
                }

                var box = new CheckBox
                {
                    Content = itemStack,
                    IsChecked = true,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(8, 2, 0, 2),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(box, "WorkshopCompanionUninstallItem_" + LauncherPaths.SafeSegment(cand.PluginId));
                AutomationProperties.SetName(box, cand.DisplayName);
                choices.Add((cand, box));

                var card = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = corner,
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = box,
                };
                if (!highContrast)
                {
                    card.Background = itemBackground;
                    card.BorderBrush = itemBorder;
                }
                listPanel.Children.Add(card);
            }
            body.Children.Add(LauncherDialog.Scroll(listPanel, maxHeight: 240));
        }

        var keepHint = new TextBlock
        {
            Text = loc("workshopCompanionUninstallKeepHint",
                "如果保留插件，您已保存的插件设置和账号数据将完好留存；之后随时可在「插件」页手动卸载。"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        if (!highContrast)
            keepHint.Foreground = mutedBrush;
        body.Children.Add(keepHint);

        LauncherCornerStyle.Sweep(body, theme.Rounded);

        // Default button MUST be Keep plugin (Close) so players never accidentally lose saved settings/accounts.
        var dialog = LauncherDialog.Create(
            root,
            theme,
            loc("workshopCompanionUninstallTitle", "移除未使用的配套插件？"),
            body,
            primaryButtonText: loc("workshopCompanionUninstallRemove", "移除插件"),
            closeButtonText: loc("workshopCompanionUninstallKeep", "保留插件"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "WorkshopCompanionUninstallDialog");

        if (choices.Count > 0)
        {
            void UpdateState() => dialog.IsPrimaryButtonEnabled = choices.Any(c => c.Box.IsChecked == true);
            foreach (var (_, box) in choices)
            {
                box.Checked += (_, _) => { sound?.Invoke("toggle"); UpdateState(); };
                box.Unchecked += (_, _) => { sound?.Invoke("toggle"); UpdateState(); };
            }
            UpdateState();
        }

        var res = await ShowDialogSafeAsync(dialog).ConfigureAwait(true);
        if (res != ContentDialogResult.Primary)
        {
            sound?.Invoke("back");
            return [];
        }

        sound?.Invoke("selected");
        if (candidates.Count == 1)
            return [candidates[0]];
        return choices.Where(c => c.Box.IsChecked == true).Select(c => c.Candidate).ToList();
    }

    internal static async Task<bool> ShowDependencyConfirmDialogAsync(
        XamlRoot root,
        LauncherDialogTheme theme,
        WorkshopItem rootItem,
        WorkshopDependencyPlan plan,
        string language,
        Func<string, string, string> loc,
        Action<string>? sound = null)
    {
        var titleBrush = new SolidColorBrush(theme.Title);
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var accentBrush = new SolidColorBrush(theme.Accent);

        var body = new StackPanel { Spacing = 8, MinWidth = 360 };
        body.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture,
                loc("workshopDepIntro", "「{0}」需要以下前置依赖，将按顺序自动安装后再安装本 Mod："),
                rootItem.LocalizedTitle(language)),
            FontSize = 13,
            Foreground = titleBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var dep in plan.MissingDependencies)
        {
            body.Children.Add(new TextBlock
            {
                Text = $"• {dep.LocalizedTitle(language)} ({dep.Id} v{dep.Version})",
                FontSize = 12.5,
                Foreground = titleBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 0, 0, 0),
            });
        }

        if (plan.UnresolvedDependencyIds.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture,
                    loc("workshopDepUnresolved", "注意：目录中未找到以下前置依赖，可能需要手动安装：{0}"),
                    string.Join(", ", plan.UnresolvedDependencyIds)),
                FontSize = 12,
                Foreground = accentBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (plan.CycleDetected)
        {
            body.Children.Add(new TextBlock
            {
                Text = loc("workshopDepCycleWarning", "检测到循环依赖，已自动打破循环按安全顺序安装。"),
                FontSize = 11.5,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        LauncherCornerStyle.Sweep(body, theme.Rounded);
        string primaryLabel = plan.MissingDependencies.Count > 0
            ? loc("workshopDepInstallAndContinue", "安装前置并继续")
            : loc("workshopDepContinueAnyway", "仍要继续安装");

        var dialog = LauncherDialog.Create(
            root,
            theme,
            plan.MissingDependencies.Count > 0 && plan.MissingDependencies.All(d => d.Kind == "mod")
                ? RemainingCount(plan.MissingDependencies.Count, language)
                : loc("workshopDepTitle", "需要安装前置依赖"),
            LauncherDialog.Scroll(body, maxHeight: 300),
            primaryButtonText: primaryLabel,
            closeButtonText: loc("cancel", "取消"),
            defaultButton: ContentDialogButton.Primary);
        AutomationProperties.SetAutomationId(dialog, "WorkshopModDependencyDialog");

        var res = await ShowDialogSafeAsync(dialog).ConfigureAwait(true);
        if (res == ContentDialogResult.Primary)
        {
            sound?.Invoke("selected");
            return true;
        }
        sound?.Invoke("back");
        return false;
    }

    private static async Task<ContentDialogResult> ShowDialogSafeAsync(ContentDialog dialog)
    {
        try
        {
            return await LauncherDialog.ShowSerializedAsync(dialog, "workshop");
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80000019))
        {
            return ContentDialogResult.None;
        }
        catch (InvalidOperationException)
        {
            return ContentDialogResult.None;
        }
    }
}
