using System.Globalization;
using System.Numerics;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置「游戏」分组下的「Mod」管理页：按已部署仓库分组展示工坊与本地导入的 Mod
///（支持分仓库启用/禁用 .dll ↔ .dll.disabled、打开配置目录、精确台账卸载与本地 .zip/.dll 导入），
/// 以及各已部署端口/游戏目录下 <c>mods/</c> 文件夹中的本地文件
///（<c>.dll</c> 可逐个启用/禁用，任意文件或文件夹可确认后删除）。
/// </summary>
public sealed partial class ModsPane : UserControl
{
    private readonly List<Button> _dynamicButtons = [];
    private readonly List<Button> _localModButtons = [];
    private readonly List<ToggleSwitch> _localModToggles = [];
    // 本地行「按启用态重算」的回调，键是去掉 .disabled 的完整路径：记录开关联动时按文件精确更新。
    private readonly Dictionary<string, Action<bool>> _localModRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<bool>> _installedFileRows = new(StringComparer.OrdinalIgnoreCase);
    // 「全部禁用 / 全部启用」当前该做哪个动作：null = 当前文件夹没有可切换的 .dll。
    private bool? _localBatchEnable;
    private readonly List<Control> _dynamicToggles = [];
    private readonly List<ModFolderOption> _folders = [];
    private bool _syncingCombo;
    private bool _rounded = true;
    private LauncherText? _text;
    private string _language = "zh-CN";

    private readonly Brush _cardBrush;
    private readonly Brush _lineBrush;
    private readonly Brush _textBrush;
    private readonly Brush _mutedBrush;
    private readonly Brush _accentBrush;
    private readonly Brush _accentSoftBrush;
    private readonly Brush _onAccentSoftBrush;

    public ModsPane()
    {
        InitializeComponent();
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            WorkshopModsHost.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 6 },
                new RepositionThemeTransition(),
                new AddDeleteThemeTransition(),
            };
        _cardBrush = (Brush)Resources["ModsCardBrush"];
        _lineBrush = (Brush)Resources["ModsLineBrush"];
        _textBrush = (Brush)Resources["ModsTextBrush"];
        _mutedBrush = (Brush)Resources["ModsMutedBrush"];
        _accentBrush = (Brush)Resources["ModsAccentBrush"];
        _accentSoftBrush = (Brush)Resources["ModsAccentSoftBrush"];
        _onAccentSoftBrush = (Brush)Resources["ModsOnAccentSoftBrush"];
    }

    internal event EventHandler? OpenWorkshopRequested;
    internal event EventHandler? ModsChanged;
    internal event Action<string?>? OpenRepositoryPickerRequested;
    internal event EventHandler<string>? SoundRequested;
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _language = text.Language;
        HeadingText.Text = T("modsSection", "Mod");
        SubtitleText.Text = T("modsSubtitle", "按仓库管理工坊、仓库组件和本地 Mod。");
        ImportLocalButtonText.Text = T("modsImportLocal", "导入本地 Mod");
        OpenWorkshopButtonText.Text = T("modsOpenWorkshop", "前往创意工坊");
        TargetFolderLabel.Text = T("modsTargetFolder", "目标 mods 文件夹");
        OpenFolderButtonText.Text = T("modsOpenFolder", "打开 mods 文件夹");
        WorkshopSectionTitle.Text = T("modsWorkshopTitle", "已安装 Mod（按仓库分组）");
        LocalFilesSectionTitle.Text = T("modsLocalFilesTitle", "当前 mods 文件夹内容");
        ExtrasSectionTitle.Text = T("modsExtrasTitle", "扩展组件");
        ExtrasHintText.Text = T("modsExtrasHint",
            "启动时勾过「记住我的选择」的仓库会列在这里。点「恢复询问」清掉记忆，下次启动重新弹窗。");
        AutomationProperties.SetName(ImportLocalButton, ImportLocalButtonText.Text);
        AutomationProperties.SetName(OpenWorkshopButton, OpenWorkshopButtonText.Text);
        AutomationProperties.SetName(OpenFolderButton, OpenFolderButtonText.Text);
        AutomationProperties.SetName(RefreshButton, T("workshopRefresh", "刷新"));
        Refresh();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        PaneAdaptivePalette.ApplyBase(Resources, "Mods", card, line, text, muted, accent, accentSoft);
        Refresh();
    }

    internal void ApplyExtendedPalette(Brush surface, Brush onAccentSoft, bool highContrast = false)
    {
        PaneAdaptivePalette.ApplyExtended(Resources, "Mods", surface, onAccentSoft, highContrast);
        Refresh();
    }

    internal void ApplyCornerRadius(CornerRadius radius)
    {
        _rounded = radius.TopLeft > 0;
        var cardDesign = new CornerRadius(8);
        var controlDesign = new CornerRadius(6);

        LauncherCornerStyle.Apply(HeaderCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        LauncherCornerStyle.Apply(LocalFilesCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        LauncherCornerStyle.Apply(ExtrasCard, Border.CornerRadiusProperty, cardDesign, _rounded);
        foreach (var button in new[] { ImportLocalButton, OpenWorkshopButton, RefreshButton, OpenFolderButton, LocalFilesBatchButton })
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        foreach (var button in _dynamicButtons)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        foreach (var button in _localModButtons)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, _rounded);
        LauncherCornerStyle.Sweep(WorkshopModsHost, _rounded);
    }

    internal Control[] FocusStops()
    {
        var stops = new List<Control>
        {
            ImportLocalButton,
            OpenWorkshopButton,
            RefreshButton,
            FolderComboBox,
            OpenFolderButton,
            LocalFilesBatchButton,
        };
        stops.AddRange(_dynamicToggles.Where(c => c.IsEnabled && c.Visibility == Visibility.Visible));
        stops.AddRange(_dynamicButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
        stops.AddRange(_localModButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
        stops.AddRange(_localModToggles.Where(t => t.IsEnabled && t.Visibility == Visibility.Visible));
        return stops.ToArray();
    }

    internal void OnOpened()
    {
        Refresh();
    }

    internal void Refresh()
    {
        RebuildFolderOptions();
        RenderWorkshopMods();
        RenderRememberedExtras();
        RenderLocalFiles();
    }

    /// <summary>
    /// 「扩展组件」卡片：列出勾过「记住我的选择」的仓库，每个仓库一个「恢复询问」。
    /// 点一下就清掉 remember / chosen / unchosen 三个标记，下次启动重新弹清单。
    /// </summary>
    private void RenderRememberedExtras()
    {
        ExtrasHost.Children.Clear();
        var settings = LauncherRuntime.Settings;

        var remembered = settings.Ui.LaunchProfiles
            .Where(entry => entry.Value.TryGetValue(RepositoryExtras.RememberKey, out string? flag)
                            && string.Equals(flag, "1", StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Key)
            .OrderBy(repo => repo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (remembered.Count == 0)
        {
            ExtrasHost.Children.Add(new TextBlock
            {
                Text = T("modsExtrasEmpty", "还没有记住的组件选择。"),
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (string repo in remembered)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = repo,
                FontSize = 12,
                Foreground = _textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(name, 0);
            row.Children.Add(name);

            var restore = CreateActionButton(T("modsExtrasRestore", "恢复询问"), "ModsExtrasRestore_" + repo);
            restore.Click += (_, _) => RestoreExtraPrompt(repo);
            Grid.SetColumn(restore, 1);
            row.Children.Add(restore);

            ExtrasHost.Children.Add(row);
        }
    }

    private void RestoreExtraPrompt(string repo)
    {
        var settings = LauncherRuntime.Settings;
        if (repo.Length == 0)
            return;

        var kept = settings.LaunchProfileFor(repo)
            .Where(entry => !string.Equals(entry.Key, RepositoryExtras.RememberKey, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(entry.Key, RepositoryExtras.ChosenKey, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(entry.Key, RepositoryExtras.UnchosenKey, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        settings.SaveLaunchProfile(repo, kept);
        LauncherRuntime.Save();
        SoundRequested?.Invoke(this, "click");
        RenderRememberedExtras();
    }

    private string T(string key, string fallback)
    {
        if (_text is null)
            return fallback;
        string val = _text.Get(key);
        return string.IsNullOrWhiteSpace(val) || string.Equals(val, key, StringComparison.Ordinal) ? fallback : val;
    }

    private void RebuildFolderOptions()
    {
        string? previousPath = SelectedFolder()?.Path;
        _folders.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Deployed ports' mods/ directories
        foreach (var build in LauncherInstalledBuilds.Load())
        {
            if (string.IsNullOrWhiteSpace(build.Directory) || !Directory.Exists(build.Directory))
                continue;
            string modsDir = Path.Combine(build.Directory, "mods");
            if (seen.Add(modsDir))
                _folders.Add(new ModFolderOption($"{build.Repo} ({build.Version})", modsDir, build));
        }

        // 2. Game directory mods/ folder if configured
        string? gameDir = LauncherRuntime.Settings?.GameDir;
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            string gameModsDir = Path.Combine(gameDir, "mods");
            if (seen.Add(gameModsDir))
                _folders.Add(new ModFolderOption(T("modsGameDirFolder", "游戏目录 mods"), gameModsDir));
        }

        // 3. Fallback workshop-mods staging folder
        string fallbackDir = Path.Combine(LauncherPaths.DownloadDir, "workshop-mods");
        if (seen.Add(fallbackDir))
            _folders.Add(new ModFolderOption(T("modsFallbackFolder", "通用工坊 Mod 目录"), fallbackDir));

        _syncingCombo = true;
        try
        {
            FolderComboBox.Items.Clear();
            int selectIdx = 0;
            for (int i = 0; i < _folders.Count; i++)
            {
                FolderComboBox.Items.Add(_folders[i].Label);
                if (string.Equals(_folders[i].Path, previousPath, StringComparison.OrdinalIgnoreCase))
                    selectIdx = i;
            }
            if (_folders.Count > 0)
                FolderComboBox.SelectedIndex = selectIdx;
        }
        finally
        {
            _syncingCombo = false;
        }

        FolderPathText.Text = SelectedFolder()?.Path ?? string.Empty;
    }

    private ModFolderOption? SelectedFolder() =>
        FolderComboBox.SelectedIndex >= 0 && FolderComboBox.SelectedIndex < _folders.Count
            ? _folders[FolderComboBox.SelectedIndex]
            : _folders.FirstOrDefault();

    private void ClearDynamicControls()
    {
        foreach (var btn in _dynamicButtons)
            FocusButtonRemoved?.Invoke(btn);
        _dynamicButtons.Clear();
        _dynamicToggles.Clear();
    }

    private void RenderWorkshopMods()
    {
        ClearDynamicControls();
        _installedFileRows.Clear();
        WorkshopModsHost.Children.Clear();

        var mods = LauncherWorkshopRegistry.Default()
            .Load()
            .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var files = LauncherLocalMods.DiscoverInstalled(_folders.Select(f => (f.Path, f.Build)), mods);
        if (mods.Count == 0 && files.Count == 0)
        {
            var emptyCard = new Border
            {
                Background = _cardBrush,
                BorderBrush = _lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Child = new TextBlock
                {
                    Text = T("modsWorkshopEmpty", "未发现已安装的 Mod。可导入本地 Mod 或前往创意工坊获取。"),
                    FontSize = 12,
                    Foreground = _mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            LauncherCornerStyle.Sweep(emptyCard, _rounded);
            WorkshopModsHost.Children.Add(emptyCard);
            return;
        }

        var rows = new List<(string Repo, string Name, Func<Border> Card)>();
        foreach (var mod in mods)
            rows.Add((mod.TargetRepo, mod.EffectiveDisplayName, () => BuildModCard(mod)));
        foreach (var file in files)
            rows.Add((file.Repo, Path.GetFileName(file.Path), () => BuildInstalledFileCard(file)));
        var groups = rows.OrderBy(r => string.IsNullOrWhiteSpace(r.Repo) ? "~" : r.Repo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Repo) ? T("modsUngroupedRepo", "通用 / 未关联仓库") : r.Repo,
                StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var groupHeader = new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, T("modsRepoGroupHeader", "{0} · {1} 个 Mod"), group.Key, group.Count()),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = _mutedBrush,
                Margin = new Thickness(4, 4, 4, 0),
            };
            WorkshopModsHost.Children.Add(groupHeader);

            foreach (var mod in group)
            {
                WorkshopModsHost.Children.Add(mod.Card());
            }
        }
    }

    private Border BuildInstalledFileCard(LauncherLocalMods.InstalledFile file)
    {
        string path = NormalizeTogglePath(file.Path);
        string name = Path.GetFileName(path);
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = name, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap };
        var meta = new TextBlock { FontSize = 11.5, Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap };
        var label = new StackPanel { Spacing = 3, Children = { title, meta } };
        head.Children.Add(label);
        string source = file.IsExtra ? T("modsSourceExtra", "仓库组件") : T("modsSourceFile", "本地文件");
        void Render(bool enabled)
        {
            title.Foreground = enabled ? _textBrush : _mutedBrush;
            meta.Text = string.Join(" · ", new[] { source, file.Version, file.BuildId,
                enabled ? T("modsStateEnabled", "已启用") : T("modsStateDisabled", "已禁用") }
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            ToolTipService.SetToolTip(label, enabled ? path : path + LauncherLocalMods.DisabledSuffix);
        }
        Render(file.Enabled);
        var toggle = CreateFileToggle(file.Path, $"ModsInstalledFile_{_installedFileRows.Count}_{LauncherPaths.SafeSegment(name)}",
            Render, installed: true);
        Grid.SetColumn(toggle, 1);
        head.Children.Add(toggle);
        var card = new Border { Background = _cardBrush, BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 11, 14, 11), Child = head };
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }

    private Border BuildModCard(WorkshopInstalledRecord mod)
    {
        string safeKey = LauncherPaths.SafeSegment($"{mod.Id}_{mod.TargetRepo}_{mod.TargetVersion}");
        bool isLocal = string.Equals(mod.SourceType, "local", StringComparison.OrdinalIgnoreCase);

        var card = new Border
        {
            Background = _cardBrush,
            BorderBrush = _lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 11, 14, 11),
        };
        var stack = new StackPanel { Spacing = 7 };

        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 3 };
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var nameText = new TextBlock
        {
            Text = mod.EffectiveDisplayName,
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = mod.Enabled ? _textBrush : _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameRow.Children.Add(nameText);
        nameRow.Children.Add(new Border
        {
            Background = _accentSoftBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = isLocal ? T("modsSourceLocal", "本地导入") : T("modsSourceWorkshop", "创意工坊"),
                FontSize = 10.5,
                Foreground = _onAccentSoftBrush,
            },
        });
        titleStack.Children.Add(nameRow);

        var metaText = new TextBlock
        {
            Text = DescribeModMeta(mod, mod.Enabled, isLocal),
            FontSize = 11.5,
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        titleStack.Children.Add(metaText);
        head.Children.Add(titleStack);

        var toggle = new ToggleSwitch
        {
            IsOn = mod.Enabled,
            MinWidth = 0,
            OnContent = string.Empty,
            OffContent = string.Empty,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(toggle, $"ModToggle_{safeKey}");
        AutomationProperties.SetName(toggle, $"{mod.EffectiveDisplayName} ({mod.TargetRepo})");
        bool syncingToggle = false;
        toggle.Toggled += (_, _) =>
        {
            if (syncingToggle)
                return;
            bool desired = toggle.IsOn;
            var res = LauncherWorkshopStore.SetModEnabled(mod, desired, language: _language);
            StatusText.Text = res.Message;
            if (!res.Ok)
            {
                syncingToggle = true;
                toggle.IsOn = !desired;
                syncingToggle = false;
                SoundRequested?.Invoke(this, "back");
                return;
            }
            SoundRequested?.Invoke(this, "toggle");
            // 原地更新卡片，别整页重建：重建会让 ToggleSwitch 变成「新建即最终态」，滑动动画直接消失。
            nameText.Foreground = desired ? _textBrush : _mutedBrush;
            metaText.Text = DescribeModMeta(mod, desired, isLocal);
            // 不切「目标 mods 文件夹」：保持用户正在看的那层不动，只把当前列表里能对上的
            // 关联文件原地更新。记录装在别的版本目录时，下方提示它的实际位置。
            bool updated = false;
            foreach (string rel in mod.Files)
            {
                string absolute = Path.Combine(mod.InstalledPath, rel.Replace('/', Path.DirectorySeparatorChar));
                if (_localModRows.TryGetValue(absolute, out var applyState))
                {
                    applyState(desired);
                    updated = true;
                }
            }
            if (!updated && TryDescribeRecordFolder(mod) is { Length: > 0 } recordFolder)
            {
                StatusText.Text = string.Format(CultureInfo.CurrentCulture,
                    T("modsLocalLinkedElsewhere", "该 Mod 的文件在另一个 mods 文件夹：{0}"), recordFolder);
            }
            ModsChanged?.Invoke(this, EventArgs.Empty);
        };
        _dynamicToggles.Add(toggle);
        Grid.SetColumn(toggle, 1);
        head.Children.Add(toggle);
        stack.Children.Add(head);

        // Action row (config folder, mod folder, per-repo uninstall)
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (!string.IsNullOrWhiteSpace(mod.ConfigPath) &&
            LauncherWorkshopCatalogParser.TryResolveSafeConfigPath(mod.ConfigPath, mod.InstalledPath, out string resolvedConfigDir))
        {
            var cfgBtn = CreateActionButton(T("workshopOpenConfigFolder", "打开配置目录"), $"ModOpenConfig_{safeKey}");
            cfgBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                try
                {
                    LauncherPaths.EnsureDir(resolvedConfigDir);
                    LauncherPaths.RevealInExplorer(resolvedConfigDir);
                }
                catch (Exception ex)
                {
                    StatusText.Text = ex.Message;
                }
            };
            actions.Children.Add(cfgBtn);
        }

        var openBtn = CreateActionButton(T("workshopOpenFolder", "打开目录"), $"ModOpen_{safeKey}");
        openBtn.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "selected");
            string modsSub = Path.Combine(mod.InstalledPath, "mods");
            string targetDir = Directory.Exists(modsSub) ? modsSub : mod.InstalledPath;
            if (Directory.Exists(targetDir))
                LauncherPaths.RevealInExplorer(targetDir);
        };
        actions.Children.Add(openBtn);

        var removeBtn = CreateActionButton(T("workshopUninstall", "卸载"), $"ModUninstall_{safeKey}");
        removeBtn.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "selected");
            var res = LauncherWorkshopStore.UninstallModRecord(mod, language: _language);
            StatusText.Text = res.Message;
            if (res.Ok)
            {
                ModsChanged?.Invoke(this, EventArgs.Empty);
                Refresh();
            }
        };
        actions.Children.Add(removeBtn);

        stack.Children.Add(actions);
        stack.Children.Add(new TextBlock
        {
            Text = mod.InstalledPath,
            FontSize = 11,
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        card.Child = stack;
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }

    /// <summary>卡片副标题：版本 / 文件数 / 启用状态 / 目标版本 / 代理标记。</summary>
    private string DescribeModMeta(WorkshopInstalledRecord mod, bool enabled, bool isLocal)
    {
        var meta = new List<string>
        {
            isLocal ? T("modsVersionLocal", "本地文件") : $"v{mod.Version}",
            string.Format(CultureInfo.CurrentCulture, T("modsFileCountFormat", "{0} 个文件"), mod.Files.Count),
            enabled ? T("modsStateEnabled", "已启用") : T("modsStateDisabled", "已禁用"),
        };
        if (!string.IsNullOrWhiteSpace(mod.TargetVersion))
            meta.Add(mod.TargetVersion);
        if (mod.Files.Any(f => !f.Contains('/') &&
                               mod.ProxyFiles.Any(p => string.Equals(p, f, StringComparison.OrdinalIgnoreCase))))
            meta.Add(T("modsProxyTag", "代理模式"));
        return string.Join(" · ", meta);
    }

    private void RenderLocalFiles()
    {
        // 本地条目的按钮每重建一次就换一批：先把旧按钮从焦点链里摘掉，再清列表，
        // 否则切换目标文件夹后 _localModButtons 会一直涨，Tab 顺序也会指到已移除的控件。
        foreach (var button in _localModButtons)
            FocusButtonRemoved?.Invoke(button);
        _localModButtons.Clear();
        _localModToggles.Clear();
        _localModRows.Clear();
        LocalFilesHost.Children.Clear();
        // 先藏起整组开关：没有可切换的 .dll 时它不该占位，等拿到条目再决定显示哪种动作。
        _localBatchEnable = null;
        LocalFilesBatchButton.Visibility = Visibility.Collapsed;
        var folder = SelectedFolder();
        if (folder is null)
            return;

        FolderPathText.Text = folder.Path;
        try
        {
            // 当前选中目录里的独立 Mod + 全部已安装记录登记的插件文件一起显示：
            // 记录装在别的版本目录（例如 0.0.2）时也要能在这里看到并联动。
            var entries = CollectAllLocalModEntries(folder.Path);
            if (entries.Count == 0)
            {
                LocalFilesHost.Children.Add(new TextBlock
                {
                    Text = T("modsFolderEmpty",
                        "当前没有可管理的 Mod（.dll / .dll.disabled / .asi / .zip）。.ini、日志和文件夹等已隐藏。"),
                    FontSize = 12,
                    Foreground = _mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            UpdateLocalBatchButton(entries.Select(entry => entry.Path).ToList());

            foreach (var entry in entries)
                LocalFilesHost.Children.Add(BuildLocalFileRow(entry.Root, entry.Path));

            LocalFilesHost.Children.Add(new TextBlock
            {
                Text = T("modsLocalHiddenHint", "仅显示 .dll / .asi（含 .disabled）与 .zip；.ini、日志与文件夹等已隐藏。"),
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }
        catch (Exception ex)
        {
            LocalFilesHost.Children.Add(new TextBlock
            {
                Text = ex.Message,
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    /// <summary>找出文件属于哪条已安装记录；不属于任何记录返回 null。</summary>
    private static WorkshopInstalledRecord? FindOwnerRecord(string filePath)
    {
        string target = NormalizeTogglePath(filePath);
        foreach (var record in LauncherWorkshopRegistry.Default().Load())
        {
            if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(record.InstalledPath))
                continue;
            foreach (string relative in record.Files.Concat(record.DisabledFiles))
            {
                if (string.IsNullOrWhiteSpace(relative))
                    continue;
                string full = Path.Combine(record.InstalledPath, relative.Replace('/', Path.DirectorySeparatorChar));
                if (string.Equals(NormalizeTogglePath(full), target, StringComparison.OrdinalIgnoreCase))
                    return record;
            }
        }
        return null;
    }

    /// <summary>比较用的规范化路径：全路径、去掉 .disabled。</summary>
    private static string NormalizeTogglePath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
        }
        return full.EndsWith(LauncherLocalMods.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? full[..^LauncherLocalMods.DisabledSuffix.Length]
            : full;
    }

    /// <summary>
    /// 单个文件开关之后按磁盘实际状态重算整条记录：全部文件都禁用时记录才是禁用，
    /// 任意一个重新启用就回到启用。返回 true 表示卡片状态需要重建。
    /// </summary>
    private static bool SyncRecordStateFromDisk(WorkshopInstalledRecord record)
    {
        var registry = LauncherWorkshopRegistry.Default();
        var records = registry.Load();
        var target = records.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, record.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Kind, record.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.TargetRepo, record.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.InstalledPath, record.InstalledPath, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return false;

        bool anyEnabled = false;
        bool anyToggleable = false;
        var disabled = new List<string>();
        foreach (string relative in target.Files)
        {
            if (string.IsNullOrWhiteSpace(relative)
                || !LauncherLocalMods.IsModFileName(Path.GetFileName(relative)))
                continue;
            anyToggleable = true;
            string full = Path.Combine(target.InstalledPath, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                anyEnabled = true;
            if (File.Exists(full + LauncherLocalMods.DisabledSuffix))
                disabled.Add(relative + LauncherLocalMods.DisabledSuffix);
        }

        bool enabled = !anyToggleable || anyEnabled;
        bool changed = target.Enabled != enabled ||
                       !target.DisabledFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                           .SequenceEqual(disabled.OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        if (!changed)
            return false;
        target.Enabled = enabled;
        target.DisabledFiles = disabled;
        registry.Save(records);
        return true;
    }

    /// <summary>
    /// 汇总当前下拉目录 + 所有已安装 Mod 记录的实际插件文件。
    /// 记录里的路径优先于当前目录：例如选中 v26.12.12 时，0.0.2 里的 WorldSmith 也会出现在列表里。
    /// </summary>
    private static List<(string Root, string Path)> CollectAllLocalModEntries(string selectedFolder)
    {
        var result = new List<(string Root, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string root, string path)
        {
            if (!File.Exists(path) || !LauncherLocalMods.IsModFileName(Path.GetFileName(path)))
                return;
            try
            {
                string full = Path.GetFullPath(path);
                if (seen.Add(full))
                    result.Add((root, full));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 坏路径忽略，别因为它把整个列表藏起来。
            }
        }

        if (Directory.Exists(selectedFolder))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(selectedFolder)
                         .Where(path => !Directory.Exists(path) &&
                                        LauncherLocalMods.IsModFileName(Path.GetFileName(path))))
                Add(selectedFolder, entry);
        }

        foreach (var record in LauncherWorkshopRegistry.Default().Load()
                     .Where(record => string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase)))
        {
            if (string.IsNullOrWhiteSpace(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
                continue;
            string root = record.InstalledPath;
            foreach (string relative in record.Files.Concat(record.DisabledFiles).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(relative))
                    continue;
                string candidate = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!LauncherPaths.TryResolveInside(root, candidate, out string full)
                    || LauncherPaths.HasReparsePoint(root, full))
                    continue;
                // 行根目录取文件真正所在的文件夹（通常是 ...\universal\mods）：
                // 批量开关按根目录扫描，用 InstalledPath 会扫不到 mods/ 里的文件。
                string fileRoot = Path.GetDirectoryName(full) ?? root;
                if (File.Exists(full))
                    Add(fileRoot, full);
                else if (!full.EndsWith(LauncherLocalMods.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                         && File.Exists(full + LauncherLocalMods.DisabledSuffix))
                    Add(fileRoot, full + LauncherLocalMods.DisabledSuffix);
            }
        }

        return result.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 整组开关的文案：还有启用的 .dll 就是「全部禁用」，只剩禁用项时变成「全部启用」，
    /// 没有可切换的 .dll 时整个按钮藏起来。
    /// </summary>
    private void UpdateLocalBatchButton(IReadOnlyList<string> entries)
    {
        int enabledDlls = 0;
        int disabledDlls = 0;
        foreach (string entry in entries)
        {
            if (Directory.Exists(entry))
                continue;
            string name = Path.GetFileName(entry);
            if (LauncherLocalMods.IsDisabledName(name))
            {
                string baseName = name[..^LauncherLocalMods.DisabledSuffix.Length];
                if (baseName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || baseName.EndsWith(".asi", StringComparison.OrdinalIgnoreCase))
                    disabledDlls++;
            }
            else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                     || name.EndsWith(".asi", StringComparison.OrdinalIgnoreCase))
            {
                enabledDlls++;
            }
        }

        _localBatchEnable = enabledDlls > 0 ? false : disabledDlls > 0 ? true : null;
        if (_localBatchEnable is not { } enable)
        {
            LocalFilesBatchButton.Visibility = Visibility.Collapsed;
            return;
        }

        string label = enable ? T("modsLocalEnableAll", "全部启用") : T("modsLocalDisableAll", "全部禁用");
        LocalFilesBatchButton.Content = label;
        LocalFilesBatchButton.Visibility = Visibility.Visible;
        AutomationProperties.SetName(LocalFilesBatchButton, label);
    }

    private async void LocalFilesBatchButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectedFolder();
        if (folder is null || _localBatchEnable is not { } enable)
            return;
        SoundRequested?.Invoke(this, "selected");
        LocalFilesBatchButton.IsEnabled = false;
        try
        {
            // 「全部」要连记录一起切：只改文件的话，上方卡片仍会显示已启用。
            var records = LauncherWorkshopRegistry.Default().Load()
                .Where(record => string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase)
                                 && Directory.Exists(record.InstalledPath))
                .ToList();
            var recordResults = await Task.Run(() => records
                .Select(record => LauncherWorkshopStore.SetModEnabled(record, enable, language: _language))
                .ToList()).ConfigureAwait(true);

            // 当前目录里不属于任何记录的独立 Mod 文件再批量处理一次。
            var folderResult = await Task.Run(() =>
                LauncherLocalMods.SetAllEnabled(folder.Path, enable, _language)).ConfigureAwait(true);

            bool ok = folderResult.Ok && recordResults.All(result => result.Ok);
            if (!ok)
            {
                var failed = recordResults.FirstOrDefault(result => !result.Ok);
                StatusText.Text = !folderResult.Ok
                    ? folderResult.Message
                    : failed?.Message ?? T("modsLocalBatchFailed", "部分 Mod 未能切换，请查看日志。");
            }
            else if (records.Count == 0)
            {
                StatusText.Text = folderResult.Message;
            }
            else
            {
                StatusText.Text = string.Format(CultureInfo.CurrentCulture,
                    T("modsLocalBatchRecordsSummary", "已{0} {1} 条 Mod 记录、{2} 个本地文件。"),
                    enable ? T("modsLocalEnable", "启用") : T("modsLocalDisable", "禁用"),
                    records.Count, folderResult.Changed);
            }
            SoundRequested?.Invoke(this, ok ? "toggle" : "back");
            RenderWorkshopMods();
            RenderLocalFiles();
        }
        finally
        {
            LocalFilesBatchButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 一行本地 Mod 条目：图标 + 文件名（禁用态灰显并带「已禁用」标签，<c>.zip</c> 带「压缩包」标签）
    /// + 操作按钮。<c>.dll</c> 给「启用/禁用」，所有条目都给「卸载」（删除前会再确认一次）。
    /// </summary>
    private StackPanel BuildLocalFileRow(string modsRoot, string entry)
    {
        string name = Path.GetFileName(entry);
        bool disabled = LauncherLocalMods.IsDisabledName(name);
        bool archive = LauncherLocalMods.IsArchiveFileName(name);
        string safeKey = LauncherPaths.SafeSegment(name);
        string currentPath = entry;

        // 每条记录是一张两段卡片：主行（名称 + 开关 + 展开箭头），展开后才出现红字卸载。
        var row = new StackPanel { Spacing = 5 };
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 收起状态也要能看出动的是哪个文件：上排名称/标签，下排完整路径（过长省略，悬停看全文）。
        var nameLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameLine.Children.Add(new FontIcon
        {
            Glyph = "\uE8A5",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
            Foreground = _mutedBrush,
        });
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 12,
            Foreground = disabled ? _mutedBrush : _textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameLine.Children.Add(nameText);

        // 「已禁用」标签常驻在行里，只切可见性：开关拨动时标签跟着淡入淡出，不必重建整行。
        var disabledTag = new Border
        {
            Background = _accentSoftBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = disabled ? Visibility.Visible : Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = T("modsLocalDisabledTag", "已禁用"),
                FontSize = 10.5,
                Foreground = _onAccentSoftBrush,
            },
        };
        if (archive)
        {
            nameLine.Children.Add(new Border
            {
                Background = _accentSoftBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = T("modsLocalArchiveTag", "压缩包"),
                    FontSize = 10.5,
                    Foreground = _onAccentSoftBrush,
                },
            });
        }
        else
        {
            nameLine.Children.Add(disabledTag);
        }
        var label = new StackPanel { Spacing = 2 };
        label.Children.Add(nameLine);
        var pathText = new TextBlock
        {
            Text = entry,
            FontSize = 11,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(20, 0, 0, 0),
        };
        ToolTipService.SetToolTip(pathText, entry);
        label.Children.Add(pathText);
        header.Children.Add(label);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (LauncherLocalMods.CanToggle(entry))
        {
            string basePath = NormalizeTogglePath(entry);
            actions.Children.Add(CreateFileToggle(entry, $"ModsLocalToggle_{safeKey}", enabled =>
            {
                currentPath = enabled ? basePath : basePath + LauncherLocalMods.DisabledSuffix;
                nameText.Text = Path.GetFileName(currentPath);
                pathText.Text = currentPath;
                ToolTipService.SetToolTip(pathText, currentPath);
                nameText.Foreground = enabled ? _textBrush : _mutedBrush;
                disabledTag.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            }, installed: false));
        }

        // 展开后先显示一个红字「垃圾桶 + 卸载」；第一次点它先抖一下，再换成带文案与
        // 「取消」的小信息框，框里的垃圾桶才是真正的执行按钮。
        var expandedActions = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
            Opacity = 1,
        };
        var expandedMotion = new TranslateTransform();
        expandedActions.RenderTransform = expandedMotion;
        Storyboard? expansionStoryboard = null;

        var dangerBrush = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out object? danger)
                          && danger is Brush dangerColor
            ? dangerColor
            : new SolidColorBrush(Color.FromArgb(255, 235, 75, 96));

        var trashButton = CreateTrashButton(dangerBrush, T("workshopUninstall", "卸载"), $"ModsLocalUninstall_{safeKey}");
        var confirmTrash = CreateTrashButton(dangerBrush, T("workshopUninstall", "卸载"), $"ModsLocalConfirmUninstall_{safeKey}");

        var trashTransform = new CompositeTransform();
        trashButton.RenderTransformOrigin = new Point(0.5, 0.5);
        trashButton.RenderTransform = trashTransform;
        trashButton.PointerEntered += (_, _) => ScaleIcon(trashTransform, 1.12);
        trashButton.PointerExited += (_, _) => ScaleIcon(trashTransform, 1.0);

        var confirmTransform = new CompositeTransform();
        confirmTrash.RenderTransformOrigin = new Point(0.5, 0.5);
        confirmTrash.RenderTransform = confirmTransform;
        confirmTrash.PointerEntered += (_, _) => ScaleIcon(confirmTransform, 1.12);
        confirmTrash.PointerExited += (_, _) => ScaleIcon(confirmTransform, 1.0);

        var cancelButton = CreateActionButton(T("cancel", "取消"), $"ModsLocalCancel_{safeKey}", local: true);
        cancelButton.MinHeight = 26;
        cancelButton.Padding = new Thickness(8, 2, 8, 2);

        var confirmBox = new Border
        {
            Background = _cardBrush,
            BorderBrush = dangerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
        };
        var confirmBody = new StackPanel { Spacing = 7 };
        confirmBody.Children.Add(new TextBlock
        {
            Text = T("modsLocalConfirmUninstall", "真的要卸载这个 mod 吗？"),
            FontSize = 11.5,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        var confirmActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        confirmActions.Children.Add(confirmTrash);
        confirmActions.Children.Add(cancelButton);
        confirmBody.Children.Add(confirmActions);
        confirmBox.Child = confirmBody;

        expandedActions.Children.Add(trashButton);
        expandedActions.Children.Add(confirmBox);

        bool armed = false;
        bool busy = false;
        void SetConfirmVisible(bool visible)
        {
            armed = visible;
            trashButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            confirmBox.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        cancelButton.Click += (_, _) =>
        {
            SoundRequested?.Invoke(this, "back");
            SetConfirmVisible(false);
        };
        trashButton.Click += (_, _) =>
        {
            if (busy)
                return;
            busy = true;
            trashButton.IsEnabled = false;
            SoundRequested?.Invoke(this, "selected");
            ShakeTrash(trashTransform, () =>
            {
                busy = false;
                trashButton.IsEnabled = true;
                SetConfirmVisible(true);
            });
        };
        confirmTrash.Click += (_, _) =>
        {
            if (busy)
                return;
            busy = true;
            confirmTrash.IsEnabled = false;
            SoundRequested?.Invoke(this, "selected");
            ShakeTrash(confirmTransform, () =>
            {
                busy = false;
                confirmTrash.IsEnabled = true;
                SetConfirmVisible(false);
                _ = UninstallLocalModAsync(modsRoot, currentPath, Path.GetFileName(currentPath), confirm: false);
            });
        };

        bool expanded = false;
        var expandIcon = new FontIcon
        {
            Glyph = "\uE70D", // ChevronDown
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11,
            Foreground = _textBrush,
        };
        var expandButton = new Button
        {
            Content = expandIcon,
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(expandButton, $"ModsLocalExpand_{safeKey}");
        AutomationProperties.SetName(expandButton, T("modsLocalExpandActions", "展开 Mod 操作"));
        // 悬停：放大一点 + 变成主题色，让这个箭头看起来「可以点」。
        expandButton.PointerEntered += (_, _) =>
        {
            AnimateIconScale(expandIcon, 1.25f);
            expandIcon.Foreground = _accentBrush;
        };
        expandButton.PointerExited += (_, _) =>
        {
            AnimateIconScale(expandIcon, 1.0f);
            expandIcon.Foreground = _textBrush;
        };
        expandButton.Click += (_, _) =>
        {
            expanded = !expanded;
            expansionStoryboard?.Stop();
            expansionStoryboard = AnimateExpandedContent(expandedActions, expandedMotion, expanded);
            // 用旋转代替换字形：展开转 180°，收起转回 0°，箭头本身就有动画。
            AnimateIconRotation(expandIcon, expanded ? 180f : 0f);
            AutomationProperties.SetName(expandButton,
                T(expanded ? "modsLocalCollapseActions" : "modsLocalExpandActions",
                    expanded ? "收起 Mod 操作" : "展开 Mod 操作"));
            if (!expanded)
                SetConfirmVisible(false);
            SoundRequested?.Invoke(this, "select");
        };
        _localModButtons.Add(expandButton);
        FocusButtonCreated?.Invoke(expandButton);
        actions.Children.Add(expandButton);



        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        row.Children.Add(header);
        row.Children.Add(expandedActions);
        return row;
    }

    /// <summary>记录真正所在的那层 mods 文件夹（只用于提示，不切目录）。</summary>
    private static string TryDescribeRecordFolder(WorkshopInstalledRecord mod)
    {
        if (string.IsNullOrWhiteSpace(mod.InstalledPath))
            return string.Empty;
        string modsDir = Path.Combine(mod.InstalledPath, "mods");
        return Directory.Exists(modsDir) ? modsDir : mod.InstalledPath;
    }

    // 两处开关共用单文件操作。只同步同一绝对路径，保留滑动动画和当前文件夹选择。
    private ToggleSwitch CreateFileToggle(string entry, string id, Action<bool> render, bool installed)
    {
        string path = NormalizeTogglePath(entry);
        string root = Path.GetDirectoryName(path)!;
        var toggle = new ToggleSwitch
        {
            IsOn = !LauncherLocalMods.IsDisabledName(entry), MinWidth = 0, OnContent = "", OffContent = "",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, Path.GetFileName(path));
        bool syncing = false;
        void Apply(bool enabled)
        {
            syncing = true;
            try { toggle.IsOn = enabled; render(enabled); }
            finally { syncing = false; }
        }
        if (installed) _dynamicToggles.Add(toggle);
        else _localModToggles.Add(toggle);
        (installed ? _installedFileRows : _localModRows)[path] = Apply;
        toggle.Toggled += async (_, _) =>
        {
            if (syncing || !toggle.IsEnabled) return;
            bool desired = toggle.IsOn;
            string current = desired ? path + LauncherLocalMods.DisabledSuffix : path;
            toggle.IsEnabled = false;
            try
            {
                var result = await Task.Run(() => LauncherLocalMods.SetEnabled(root, current, desired, _language));
                StatusText.Text = result.Message;
                SoundRequested?.Invoke(this, result.Ok ? "toggle" : "back");
                if (!result.Ok) { Apply(!desired); return; }
                if (_localModRows.TryGetValue(path, out var local)) local(desired);
                if (_installedFileRows.TryGetValue(path, out var upper)) upper(desired);
                var owner = FindOwnerRecord(path);
                if (owner is not null && SyncRecordStateFromDisk(owner)) RenderWorkshopMods();
                await RefreshLocalBatchButton();
            }
            finally { toggle.IsEnabled = true; }
        };
        return toggle;
    }

    /// <summary>单项开关之后刷新整组按钮的文案（全部禁用 / 全部启用），不重建整个列表。</summary>
    private async Task RefreshLocalBatchButton()
    {
        var folder = SelectedFolder();
        if (folder is null)
        {
            LocalFilesBatchButton.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var entries = await Task.Run(() => CollectAllLocalModEntries(folder.Path)
                .Select(entry => entry.Path)
                .ToList()).ConfigureAwait(true);
            UpdateLocalBatchButton(entries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LocalFilesBatchButton.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>删除本地条目后同步按仓库分组的清单。</summary>
    private async Task UninstallLocalModAsync(string modsRoot, string entry, string name, bool confirm = true)
    {
        if (confirm && !await ConfirmLocalModUninstallAsync(entry, name).ConfigureAwait(true))
            return;
        var res = await Task.Run(() => LauncherLocalMods.Remove(modsRoot, entry, _language)).ConfigureAwait(true);
        StatusText.Text = res.Message;
        if (!res.Ok)
        {
            SoundRequested?.Invoke(this, "back");
            return;
        }
        SoundRequested?.Invoke(this, "selected");
        RenderWorkshopMods();
        RenderLocalFiles();
    }

    /// <summary>删除是不可撤销的：确认框默认落在「取消」上，避免回车误删。</summary>
    private async Task<bool> ConfirmLocalModUninstallAsync(string entry, string name)
    {
        if (XamlRoot is not { } root)
            return false;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        string body = string.Format(CultureInfo.CurrentCulture,
            T("modsLocalUninstallBody", "将从 mods 文件夹删除「{0}」：\n{1}\n\n删除后无法恢复。"), name, entry);
        var dialog = LauncherDialog.Create(root, theme, T("modsLocalUninstallTitle", "卸载本地 Mod"),
            LauncherDialog.Text(body, theme),
            primaryButtonText: T("modsLocalUninstallConfirm", "删除"),
            closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModsLocalUninstallDialog");
        ContentDialogResult result;
        try
        {
            result = await LauncherDialog.ShowSerializedAsync(dialog, "mods").ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
        bool confirmed = result == ContentDialogResult.Primary;
        SoundRequested?.Invoke(this, confirmed ? "selected" : "back");
        return confirmed;
    }

    private Button CreateActionButton(string label, string automationId, bool local = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
        };
        LauncherCornerStyle.Apply(btn, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, label);
        if (local)
            _localModButtons.Add(btn);
        else
            _dynamicButtons.Add(btn);
        FocusButtonCreated?.Invoke(btn);
        return btn;
    }

    /// <summary>红字「垃圾桶 + 卸载」按钮：展开区与确认框共用。</summary>
    private Button CreateTrashButton(Brush dangerBrush, string label, string automationId)
    {
        var button = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = "\uE74D", // Delete
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 13,
                        Foreground = dangerBrush,
                    },
                    new TextBlock
                    {
                        Text = label,
                        FontSize = 11.5,
                        Foreground = dangerBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            Foreground = dangerBrush,
            BorderBrush = dangerBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, label);
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        _localModButtons.Add(button);
        FocusButtonCreated?.Invoke(button);
        return button;
    }

    /// <summary>垃圾桶悬停/离开时的小幅缩放：提示这一下是「删除」。</summary>
    private static void ScaleIcon(CompositeTransform transform, double scale)
    {
        var storyboard = new Storyboard();
        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            var animation = new DoubleAnimation
            {
                To = scale,
                Duration = TimeSpan.FromMilliseconds(120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        storyboard.Begin();
    }

    /// <summary>
    /// 箭头旋转走合成器（Composition）而不是 UI 线程 Storyboard。
    /// 注意属性名是 <c>RotationAngleInDegrees</c>；写成 <c>RotationInDegrees</c> 会抛
    /// ArgumentException（The specified property was not found or cannot be animated），
    /// 事件处理器里没人接就直接崩进程，所以这里再兜一层。
    /// </summary>
    private static void AnimateIconRotation(FrameworkElement element, float degrees)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2f, (float)element.ActualHeight / 2f, 0f);
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(300);
            animation.InsertKeyFrame(1f, degrees,
                compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f)));
            visual.StartAnimation("RotationAngleInDegrees", animation);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            try
            {
                ElementCompositionPreview.GetElementVisual(element).RotationAngleInDegrees = degrees;
            }
            catch
            {
                // 兜底也失败就保持原状，至少不能让一个装饰动画带崩启动器。
            }
        }
    }

    /// <summary>悬停缩放同样走合成器，跟旋转共用 CenterPoint。</summary>
    private static void AnimateIconScale(FrameworkElement element, float scale)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2f, (float)element.ActualHeight / 2f, 0f);
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(140);
            animation.InsertKeyFrame(1f, new Vector3(scale, scale, 1f),
                compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f)));
            visual.StartAnimation("Scale", animation);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            // 合成器不可用时忽略悬停缩放，功能不受影响。
        }
    }

    /// <summary>
    /// 展开内容淡入 + 轻微下滑；收起时先淡出再隐藏，避免布局突然跳变。
    /// 返回的 Storyboard 交给调用方保存，快速连点时先 Stop 掉上一段。
    /// </summary>
    private static Storyboard AnimateExpandedContent(UIElement element, TranslateTransform motion, bool show)
    {
        var storyboard = new Storyboard();
        if (show)
        {
            element.Visibility = Visibility.Visible;
            element.Opacity = 0;
            motion.Y = -6;
        }

        var opacity = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 200 : 140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, element);
        Storyboard.SetTargetProperty(opacity, "Opacity");

        var slide = new DoubleAnimation
        {
            From = show ? -6 : 0,
            To = show ? 0 : -6,
            Duration = TimeSpan.FromMilliseconds(show ? 220 : 140),
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, motion);
        Storyboard.SetTargetProperty(slide, "Y");

        storyboard.Children.Add(opacity);
        storyboard.Children.Add(slide);
        if (!show)
            storyboard.Completed += (_, _) => element.Visibility = Visibility.Collapsed;
        storyboard.Begin();
        return storyboard;
    }

    /// <summary>点击垃圾桶先进这段摇晃，动画结束再弹确认条 / 执行卸载。</summary>
    private static void ShakeTrash(CompositeTransform transform, Action completed)
    {
        var storyboard = new Storyboard();
        var shake = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(360),
        };
        (double Angle, int Milliseconds)[] frames = [(-9, 0), (9, 70), (-6, 140), (4, 210), (0, 300)];
        foreach (var (angle, milliseconds) in frames)
        {
            shake.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
                Value = angle,
            });
        }
        Storyboard.SetTarget(shake, transform);
        Storyboard.SetTargetProperty(shake, "Rotation");
        storyboard.Children.Add(shake);
        storyboard.Completed += (_, _) => completed();
        storyboard.Begin();
    }

    private async void ImportLocalButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        try
        {
            await ImportLocalModAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async Task ImportLocalModAsync()
    {
        if (XamlRoot is null)
            return;

        IntPtr hwnd = App.MainWindowHandle();
        string? filePath = LauncherPluginFileDialog.Show(
            hwnd,
            PluginPathKind.File,
            T("modsImportDialogTitle", "选择本地 Mod 文件（.zip / .dll）"),
            string.Empty,
            ["*.zip;*.dll", "*.zip", "*.dll"]);
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var deployedBuilds = LauncherWorkshopStore.LoadDeployedBuilds();
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        string fileName = Path.GetFileName(filePath);

        var picker = await WorkshopModDialogs.ShowRepoPickerDialogAsync(
            XamlRoot,
            theme,
            string.Format(CultureInfo.CurrentCulture, T("modsImportTargetTitle", "导入本地 Mod · {0}"), fileName),
            T("modsImportTargetIntro", "选择要导入到的已部署仓库（导入后支持分仓库开关、卸载与仓库升级自动迁移）："),
            deployedBuilds,
            recommendedRepos: [],
            existingRecords: [],
            targetVersion: null,
            installLayout: await Task.Run(() => LauncherWorkshopStore.IsLocalViseZip(filePath)).ConfigureAwait(true)
                ? LauncherWorkshopCatalogParser.LayoutVisePlugins : LauncherWorkshopCatalogParser.LayoutModsDir,
            backupNoticeText: null,
            T,
            _language,
            s => SoundRequested?.Invoke(this, s)).ConfigureAwait(true);

        if (picker.GoToRepoPicker)
        {
            OpenRepositoryPickerRequested?.Invoke(null);
            return;
        }
        if (!picker.Confirmed || picker.InstallTargets.Count == 0)
            return;

        var result = LauncherWorkshopStore.ImportLocalModToRepos(
            filePath,
            picker.InstallTargets,
            language: _language);
        StatusText.Text = result.Summary;
        if (result.InstalledCount > 0)
        {
            ModsChanged?.Invoke(this, EventArgs.Empty);
            Refresh();
        }
    }

    private void FolderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombo)
            return;
        SoundRequested?.Invoke(this, "select");
        RenderLocalFiles();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        var folder = SelectedFolder();
        if (folder is null)
            return;
        try
        {
            LauncherPaths.EnsureDir(folder.Path);
            LauncherPaths.RevealInExplorer(folder.Path);
            RenderLocalFiles();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        Refresh();
    }

    private void OpenWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        OpenWorkshopRequested?.Invoke(this, EventArgs.Empty);
    }

    private sealed record ModFolderOption(string Label, string Path, InstalledBuild? Build = null);
}
