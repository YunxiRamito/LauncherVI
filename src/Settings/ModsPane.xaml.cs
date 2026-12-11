using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置「游戏」分组下的「Mod」管理页：集中展示工坊已安装 Mod（精确台账卸载）
/// 与各已部署端口/游戏目录下 <c>mods/</c> 文件夹中的本地文件。
/// </summary>
public sealed partial class ModsPane : UserControl
{
    private readonly List<Button> _dynamicButtons = [];
    private readonly List<ModFolderOption> _folders = [];
    private bool _syncingCombo;
    private LauncherText? _text;

    private Brush _cardBrush = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private Brush _lineBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private Brush _textBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xF3, 0xF5, 0xFB));
    private Brush _mutedBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x96, 0xA1, 0xBE));
    private Brush _accentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x7A, 0xA3));
    private Brush _accentSoftBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x2F, 0x1D, 0x2C));

    public ModsPane()
    {
        InitializeComponent();
    }

    internal event EventHandler? OpenWorkshopRequested;
    internal event EventHandler<string>? SoundRequested;
    internal event Action<Button>? FocusButtonCreated;
    internal event Action<Button>? FocusButtonRemoved;

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        HeadingText.Text = T("modsSection", "Mod");
        SubtitleText.Text = T("modsSubtitle", "管理已安装的创意工坊 Mod 与游戏/端口目录中的 mods 文件夹。");
        OpenWorkshopButtonText.Text = T("modsOpenWorkshop", "前往创意工坊");
        TargetFolderLabel.Text = T("modsTargetFolder", "目标 mods 文件夹");
        OpenFolderButtonText.Text = T("modsOpenFolder", "打开 mods 文件夹");
        WorkshopSectionTitle.Text = T("modsWorkshopTitle", "创意工坊已安装 Mod");
        LocalFilesSectionTitle.Text = T("modsLocalFilesTitle", "当前 mods 文件夹内容");
        AutomationProperties.SetName(OpenWorkshopButton, OpenWorkshopButtonText.Text);
        AutomationProperties.SetName(OpenFolderButton, OpenFolderButtonText.Text);
        AutomationProperties.SetName(RefreshButton, T("workshopRefresh", "刷新"));
        Refresh();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        Resources["ModsCardBrush"] = card;
        Resources["ModsLineBrush"] = line;
        Resources["ModsTextBrush"] = text;
        Resources["ModsMutedBrush"] = muted;
        Resources["ModsAccentBrush"] = accent;
        Resources["ModsAccentSoftBrush"] = accentSoft;
        HeaderCard.Background = card;
        HeaderCard.BorderBrush = line;
        LocalFilesCard.Background = card;
        LocalFilesCard.BorderBrush = line;
        Refresh();
    }

    internal Control[] FocusStops()
    {
        var stops = new List<Control>
        {
            OpenWorkshopButton,
            RefreshButton,
            FolderComboBox,
            OpenFolderButton,
        };
        stops.AddRange(_dynamicButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible));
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
        RenderLocalFiles();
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
                _folders.Add(new ModFolderOption($"{build.Repo} ({build.Version})", modsDir));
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

    private void ClearDynamicButtons()
    {
        foreach (var btn in _dynamicButtons)
            FocusButtonRemoved?.Invoke(btn);
        _dynamicButtons.Clear();
    }

    private void RenderWorkshopMods()
    {
        ClearDynamicButtons();
        WorkshopModsHost.Children.Clear();

        var mods = LauncherWorkshopRegistry.Default()
            .Load()
            .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (mods.Count == 0)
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
                    Text = T("modsWorkshopEmpty", "尚未通过创意工坊安装任何 Mod，可点击上方「前往创意工坊」浏览获取。"),
                    FontSize = 12,
                    Foreground = _mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            LauncherCornerStyle.Sweep(emptyCard);
            WorkshopModsHost.Children.Add(emptyCard);
            return;
        }

        foreach (var mod in mods)
        {
            var card = new Border
            {
                Background = _cardBrush,
                BorderBrush = _lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11, 14, 11),
            };
            var stack = new StackPanel { Spacing = 6 };
            var head = new Grid { ColumnSpacing = 8 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { Spacing = 2 };
            titleStack.Children.Add(new TextBlock
            {
                Text = mod.Id,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = _textBrush,
            });
            var meta = new List<string> { $"v{mod.Version}", $"{mod.Files.Count} files" };
            if (!string.IsNullOrWhiteSpace(mod.TargetRepo))
                meta.Add(mod.TargetRepo);
            titleStack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", meta),
                FontSize = 11.5,
                Foreground = _mutedBrush,
            });
            head.Children.Add(titleStack);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var openBtn = CreateActionButton(T("workshopOpenFolder", "打开目录"), $"ModOpen_{mod.Id}");
            openBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                if (Directory.Exists(mod.InstalledPath))
                    LauncherPaths.RevealInExplorer(mod.InstalledPath);
            };
            var removeBtn = CreateActionButton(T("workshopUninstall", "卸载"), $"ModUninstall_{mod.Id}");
            removeBtn.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                var res = LauncherWorkshopStore.UninstallExtension("mod", mod.Id);
                StatusText.Text = res.Message;
                Refresh();
            };
            actions.Children.Add(openBtn);
            actions.Children.Add(removeBtn);
            Grid.SetColumn(actions, 1);
            head.Children.Add(actions);

            stack.Children.Add(head);
            stack.Children.Add(new TextBlock
            {
                Text = mod.InstalledPath,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            card.Child = stack;
            LauncherCornerStyle.Sweep(card);
            WorkshopModsHost.Children.Add(card);
        }
    }

    private void RenderLocalFiles()
    {
        LocalFilesHost.Children.Clear();
        var folder = SelectedFolder();
        if (folder is null)
            return;

        FolderPathText.Text = folder.Path;
        if (!Directory.Exists(folder.Path))
        {
            LocalFilesHost.Children.Add(new TextBlock
            {
                Text = T("modsFolderMissing", "该 mods 文件夹尚未创建，点击「打开 mods 文件夹」将自动创建并打开。"),
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        try
        {
            var entries = Directory.EnumerateFileSystemEntries(folder.Path)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Take(100)
                .ToList();
            if (entries.Count == 0)
            {
                LocalFilesHost.Children.Add(new TextBlock
                {
                    Text = T("modsFolderEmpty", "当前 mods 文件夹为空，可将本地 Mod 文件放入此处或从创意工坊一键安装。"),
                    FontSize = 12,
                    Foreground = _mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            foreach (string entry in entries)
            {
                bool isDir = Directory.Exists(entry);
                string name = Path.GetFileName(entry);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new FontIcon
                {
                    Glyph = isDir ? "\uE8B7" : "\uE8A5",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 12,
                    Foreground = _mutedBrush,
                });
                row.Children.Add(new TextBlock
                {
                    Text = name,
                    FontSize = 12,
                    Foreground = _textBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                LocalFilesHost.Children.Add(row);
            }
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

    private Button CreateActionButton(string label, string automationId)
    {
        var btn = new Button
        {
            Content = label,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = _lineBrush,
            BorderThickness = new Thickness(1),
            Foreground = _textBrush,
            FontSize = 12,
        };
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, label);
        _dynamicButtons.Add(btn);
        FocusButtonCreated?.Invoke(btn);
        return btn;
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

    private sealed record ModFolderOption(string Label, string Path);
}
