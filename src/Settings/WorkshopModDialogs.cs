using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

internal sealed record ModRepoPickerResult(
    bool Confirmed,
    bool GoToRepoPicker,
    IReadOnlyList<ModTargetBuild> InstallTargets,
    IReadOnlyList<WorkshopInstalledRecord> RemoveRecords,
    WorkshopModConflict? ManageConflict = null);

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
                    missing.Add(dep.Name); // Only called for builds where a runtime can be installed.
            }
            else if (record is null)
            {
                if (dep.Item is not { } item || !item.TryPackage(out _) ||
                    !LauncherVersionRequirement.Allows(item.MinLauncherVersion) ||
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

    internal static async Task<ModRepoPickerResult> ShowRepoPickerDialogAsync(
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
        IReadOnlyList<WorkshopInstalledRecord>? installed = null)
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
        var onAccentBrush = new SolidColorBrush(theme.OnAccent);
        var itemBackground = new SolidColorBrush(theme.IsDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(10, 0, 0, 0));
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

            ContentDialogResult emptyRes = await ShowDialogSafeAsync(emptyDialog).ConfigureAwait(true);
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

        foreach (var b in deployedBuilds)
        {
            if (!hasRecommendationFilter || recommendedSet.Contains(b.Repo))
                matchingBuilds.Add(b);
            else
                otherBuilds.Add(b);
        }

        WorkshopInstalledRecord? FindExisting(ModTargetBuild build) =>
            existingRecords.FirstOrDefault(r => LauncherWorkshopStore.MatchesTargetBuild(r, build));

        bool isManagingExisting = existingRecords.Count > 0;

        var rootPanel = new StackPanel { Spacing = 10, MinWidth = 400 };
        ApplyCheckBoxThemeResources(rootPanel.Resources, accentBrush, onAccentBrush);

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
            bool isOutdated = alreadyInstalled && LauncherWorkshopStore.HasModUpdate(existing!, targetVersion);
            bool defaultChecked = isManagingExisting
                ? alreadyInstalled
                : isRecommended;

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(build.Version))
                metaParts.Add(build.Version);
            if (alreadyInstalled)
            {
                if (isOutdated)
                    metaParts.Add(string.Format(CultureInfo.CurrentCulture,
                        loc("workshopModRepoOutdated", "已装 v{0} → 更新至 v{1}"), existing!.Version, targetVersion));
                else if (!existing!.Enabled)
                    metaParts.Add(loc("workshopModRepoInstalledDisabled", "已安装（已禁用）"));
                else
                    metaParts.Add(loc("workshopModRepoInstalled", "已安装"));
            }

            var mode = LauncherWorkshopStore.ResolveDeployMode(installLayout, build.Repo, build.Directory);
            bool canInstall = true;
            if (mode == ResolvedModDeployMode.VisePlugins)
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
            if (mode == ResolvedModDeployMode.ProxyRoot && viseRuntime is not null)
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
            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(new TextBlock
            {
                Text = conflict is null ? build.Repo : DescribeConflict(conflict, catalog ?? [], language, loc),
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
            AutomationProperties.SetName(box, conflict is null ? build.Repo : DescribeConflict(conflict, catalog ?? [], language, loc));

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

        if (hasRecommendationFilter)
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
        else if (hasRecommendationFilter)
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

        var scroll = LauncherDialog.Scroll(listContainer, maxHeight: 320);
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
                    else if (LauncherWorkshopStore.HasModUpdate(existing, targetVersion))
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

        ContentDialogResult res = await ShowDialogSafeAsync(dialog).ConfigureAwait(true);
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
        sound?.Invoke("selected");
        return new ModRepoPickerResult(true, false, installTargets, removeRecords);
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

    internal static LauncherDialogTheme BuildDialogTheme(
        Brush cardBrush,
        Brush lineBrush,
        Brush textBrush,
        Brush mutedBrush,
        Brush accentBrush)
    {
        Color surface = LauncherDialogTheme.ColorOf(cardBrush, Color.FromArgb(255, 28, 30, 38));
        if (surface.A < 220)
        {
            Color textColor = LauncherDialogTheme.ColorOf(textBrush, Colors.White);
            bool dark = LauncherDialogTheme.Luminance(textColor) > 0.5;
            surface = dark ? Color.FromArgb(255, 28, 30, 38) : Color.FromArgb(255, 248, 249, 252);
        }
        return LauncherDialogTheme.FromBrushes(
            new SolidColorBrush(surface),
            lineBrush,
            textBrush,
            textBrush,
            mutedBrush,
            accentBrush,
            LauncherDialogTheme.RoundedFromResources());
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

    private static void ApplyCheckBoxThemeResources(ResourceDictionary resources, SolidColorBrush accent, SolidColorBrush onAccent)
    {
        resources["CheckBoxCheckBackgroundFillChecked"] = accent;
        resources["CheckBoxCheckBackgroundFillCheckedPointerOver"] = accent;
        resources["CheckBoxCheckBackgroundFillCheckedPressed"] = accent;
        resources["CheckBoxCheckBackgroundStrokeChecked"] = accent;
        resources["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = accent;
        resources["CheckBoxCheckBackgroundStrokeCheckedPressed"] = accent;
        resources["CheckBoxCheckGlyphForegroundChecked"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = onAccent;
        resources["CheckBoxCheckGlyphForegroundCheckedPressed"] = onAccent;
    }
}
