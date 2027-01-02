using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// 仓库启动配置的编辑弹窗：从侧栏「启动参数」手动打开（点击「启动游戏」时不再自动弹窗）。
/// </summary>
internal static class RepositoryOptionDialog
{
    /// <summary>返回 true 表示用户确认并保存（没有可编辑项时直接返回 true）。</summary>
    internal static async Task<bool> ShowAsync(WindowSettings access, XamlRoot root, string repo, RepositoryVersion version,
        LauncherText text, LauncherDialogTheme? theme = null)
    {
        // 没有调用方主题时退到跟随系统的中性深/浅色，仍然接管背景与字色。
        LauncherDialogTheme chrome = theme ?? DefaultTheme(root);
        var editor = new RepositoryOptionEditor(version.Settings,
            access.Current.LaunchProfileFor(repo), text.Language);
        if (editor.IsEmpty)
            return true;

        string saveText = text.Get("save");
        if (string.Equals(saveText, "save", StringComparison.Ordinal))
        {
            saveText = text.Language switch
            {
                "zh-Hant" => "儲存",
                "en" => "Save",
                "ja" => "保存",
                _ => "保存",
            };
        }

        var dialog = LauncherDialog.Create(root, chrome,
            string.Format(CultureInfo.CurrentCulture, text.Get("launchProfileTitle"), repo),
            LauncherDialog.Scroll(editor.Root, maxHeight: 420),
            primaryButtonText: saveText,
            closeButtonText: text.Get("launchProfileCancel"),
            defaultButton: ContentDialogButton.Primary);

        var result = await LauncherDialog.ShowSerializedAsync(dialog, "launch");
        if (result != ContentDialogResult.Primary)
            return false;

        if (access.Profiles.SaveLaunchProfile(repo, editor.Collect())) return true;
        var error = LauncherDialog.Create(root, chrome, saveText,
            LauncherDialog.Text(string.Format(CultureInfo.CurrentCulture,
                text.Get("portProfileSaveFailedFormat"), "settings.json"), chrome),
            closeButtonText: text.Get("close"));
        await LauncherDialog.ShowSerializedAsync(error, "launch");
        return false;
    }

    internal static StackPanel CreateLocalArgumentsEditor(LauncherText text, LauncherDialogTheme theme,
        IEnumerable<string> values, out TextBox arguments,
        bool initialPassLaunchParams, out CheckBox passLaunchParams, string executable, out Action<string> setTarget)
    {
        arguments = new TextBox
        {
            Header = text.Get("customRepositoryArguments"),
            Text = string.Join("\r\n", values),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 135,
        };
        AutomationProperties.SetAutomationId(arguments, "CustomRepositoryArguments");
        AutomationProperties.SetName(arguments, text.Get("customRepositoryArguments"));
        var pass = passLaunchParams = new CheckBox { IsChecked = initialPassLaunchParams };
        AutomationProperties.SetAutomationId(passLaunchParams, "CustomRepositoryPassLaunchParams");
        var argumentHelp = LauncherDialog.Text(string.Empty, theme);
        var passHelp = LauncherDialog.Text(string.Empty, theme);
        setTarget = path =>
        {
            bool wing = LauncherLocalRepository.IsWingVIn(path);
            argumentHelp.Text = text.Get(wing ? "wingVInArgumentsHelp" : "customRepositoryArgumentsHelp");
            string label = text.Get(wing ? "wingVInPassParams" : "customRepositoryPassParams");
            pass.Content = label;
            AutomationProperties.SetName(pass, label);
            passHelp.Text = text.Get(wing ? "wingVInPassParamsHelp" : "customRepositoryPassParamsHelp");
        };
        setTarget(executable);
        var panel = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                arguments,
                argumentHelp,
                passLaunchParams,
                passHelp,
            },
        };
        LauncherCornerStyle.Sweep(panel);
        return panel;
    }

    /// <summary>没有调用方主题时的兜底：跟随应用当前主题的中性色，至少不会比系统默认更跳。</summary>
    private static LauncherDialogTheme DefaultTheme(XamlRoot root)
    {
        bool dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        Windows.UI.Color surface = dark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 249, 249, 249);
        Windows.UI.Color text = dark ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 26, 26, 26);
        Windows.UI.Color line = dark ? Windows.UI.Color.FromArgb(255, 60, 60, 60) : Windows.UI.Color.FromArgb(255, 214, 214, 214);
        return new LauncherDialogTheme(surface, line, text, text,
            dark ? Windows.UI.Color.FromArgb(255, 200, 200, 200) : Windows.UI.Color.FromArgb(255, 96, 96, 96),
            Windows.UI.Color.FromArgb(255, 0, 120, 212), Windows.UI.Color.FromArgb(255, 255, 255, 255),
            dark, LauncherCornerStyle.RoundedFor(root.Content));
    }
}
