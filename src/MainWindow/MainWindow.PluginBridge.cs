using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// The window's answers to the plugin contract. Everything here reads state the window
/// already keeps for itself and never creates a second copy of it, so a plugin can not see
/// a palette the player does not.
/// </summary>
public sealed partial class MainWindow : IPluginHostBridge
{
    ThemeSnapshot IPluginHostBridge.SnapshotTheme()
    {
        var palette = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["SurfaceBrush"] = _palette.Surface,
            ["LineBrush"] = _palette.Line,
            ["TextBrush"] = _palette.Text,
            ["MutedBrush"] = _palette.Muted,
            ["AccentBrush"] = _palette.Accent,
            ["AccentLabelBrush"] = _palette.AccentText,
            ["BadgeBrush"] = _palette.AccentSoft,
            ["BadgeLabelBrush"] = _palette.OnAccentSoft,
            ["FocusBrush"] = _palette.AccentStrong,
            ["FocusHaloBrush"] = _palette.Background,
            ["GreetingAccentBrush"] = _palette.AccentStrong,
            ["GreetingOnlineBrush"] = _palette.IsDark
                ? Color.FromArgb(255, 44, 203, 108)
                : Color.FromArgb(255, 22, 116, 71),
            ["BackgroundBrush"] = _palette.Background,
            ["TitleBrush"] = _palette.Title,
            ["AccentStrongBrush"] = _palette.AccentStrong,
            ["AccentSoftBrush"] = _palette.AccentSoft,
        };

        // A plugin override is what the shell actually paints with, so report it too: a theme
        // plugin that restyles itself must see its own colour when it reads the palette back.
        if (_pluginHost is not null)
        {
            foreach (var (key, color) in _pluginHost.AllBrushOverrides())
                palette[key] = color;
        }

        return new ThemeSnapshot
        {
            ThemePackId = _appearance.ActiveThemePackId ?? string.Empty,
            ThemePackName = _activeThemePack?.DisplayName ?? string.Empty,
            IsDark = _palette.IsDark,
            HighContrast = _highContrast,
            Rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11,
            WindowStyle = _appearance.WindowStyle.ToString(),
            Material = _appearance.EffectiveMaterial.ToString(),
            MotionEffects = _appearance.MotionEffects.ToString(),
            UiScale = (_appearance.UiScale ?? 100) / 100.0,
            Palette = palette,
            AccentHex = $"{_palette.Accent.R:X2}{_palette.Accent.G:X2}{_palette.Accent.B:X2}",
        };
    }

    IReadOnlyList<ThemePackInfo> IPluginHostBridge.ThemePacks()
    {
        var result = new List<ThemePackInfo>();
        foreach (var pack in _installedThemePacks)
        {
            result.Add(new ThemePackInfo
            {
                Id = pack.Id,
                Name = pack.DisplayName,
                Author = string.Empty,
                Version = string.Empty,
                AccentHex = pack.DanmakuAccent ?? string.Empty,
                IsActive = string.Equals(pack.Id, _appearance.ActiveThemePackId, StringComparison.OrdinalIgnoreCase),
            });
        }
        return result;
    }

    bool IPluginHostBridge.ActivateThemePack(string themePackId)
    {
        if (!LauncherThemeSupport.IsSupported)
            return false;
        if (!_installedThemePacks.Any(pack =>
                string.Equals(pack.Id, themePackId, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (string.Equals(_appearance.ActiveThemePackId, themePackId, StringComparison.Ordinal))
            return true;

        PreserveKeySoundSource();
        _appearance = _appearance with { ActiveThemePackId = themePackId };
        LauncherAppearanceFile.Save(_appearance);
        RefreshInstalledThemePacks();
        ApplyAppearance();
        LauncherLog.Write("plugins", $"插件切换主题包：{themePackId}");
        return true;
    }

    bool IPluginHostBridge.WindowIsActive => _windowActive;

    bool IPluginHostBridge.WindowIsMinimized =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    void IPluginHostBridge.ShowNotice(string title, string detail) =>
        ShowLauncherNotice("plugins.general", title, detail);

    /// <summary>
    /// 插件要身份标签就给主界面那枚：同一个控件、同一套金属薄膜动效，圆角与高对比度也归窗口管，
    /// 插件不必自己画一份会"不动"的静态副本。
    /// </summary>
    FrameworkElement? IPluginHostBridge.CreateRankBadge(string rankId, string? colorId) =>
        CreateRankBadge(rankId, colorId, 0);

    FrameworkElement? IPluginHostBridge.CreateRankBadge(string rankId, string? colorId, double fontSize) =>
        CreateRankBadge(rankId, colorId, fontSize);

    /// <summary>
    /// <paramref name="fontSize"/> &lt;= 0 就是主界面那枚（12 DIP）。弹幕传 9.7 DIP 左右要小一档。
    /// </summary>
    private FrameworkElement? CreateRankBadge(string rankId, string? colorId, double fontSize)
    {
        string id = (rankId ?? string.Empty).Trim();
        // "ai" 是弹幕里的「AI 纪委」：站点不让玩家自选（IsTitle 保持 false），
        // 但插件该借到主界面那枚带金属动效的标签，所以这里单独放行。
        bool ai = string.Equals(id, "ai", StringComparison.Ordinal);
        if (!ai && !LauncherPreferenceLabels.IsTitle(id))
            return null;

        var badge = new LauncherRankBadge
        {
            DataContext = new LauncherRankBadgeData(
                id,
                ai ? _text.Get("rankAi") : LauncherPreferenceLabels.RankName(id, _text.Language, _text.Get),
                string.Equals(id, "sponsor", StringComparison.Ordinal) ? colorId : null,
                _highContrast,
                _reduceMotion,
                fontSize),
        };
        // 先让紧凑圆角落地（DataContext 一到手 ApplyData 就按字号改 _frame.CornerRadius），
        // 再登记设计值；顺序反了 LauncherCornerStyle 记的是构造函数里的 3，
        // Win10 切回 Win11 时弹幕那枚就会弹回大圆角。
        LauncherCornerStyle.Sweep(badge);
        return badge;
    }

    MachineLoad IPluginHostBridge.ReadMachineLoad() => SampleMachineLoad();
}
