using System.Runtime.InteropServices;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

public sealed partial class AiIntegrationPane
{
    private bool _fileAccessDialogOpen;

    private async void FileAccessButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fileAccessDialogOpen || XamlRoot is not { } root) return;
        _fileAccessDialogOpen = true;
        FileAccessButton.IsEnabled = false;
        try
        {
            var current = LauncherVI.Ai.LauncherAiSettingsStore.Load();
            var modes = new[] { McpFileAccessMode.ReadOnly, McpFileAccessMode.Ask, McpFileAccessMode.FullAccess };
            string label = T("aiFileAccessTitle", "文件访问权限");
            var choices = new LauncherComboBox { ItemsSource = modes.Select(FileAccessModeLabel).ToArray(), SelectedIndex = Array.IndexOf(modes, current.FileAccessMode) };
            AutomationProperties.SetName(choices, label);
            AutomationProperties.SetAutomationId(choices, "AiFileAccessModeSelector");
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var optIn = new CheckBox { Content = T("aiFileFullConfirm", "启用完全放行？") };
            AutomationProperties.SetAutomationId(optIn, "AiFileAccessFullConfirm");
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(choices);
            content.Children.Add(details);
            content.Children.Add(optIn);
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = label, Content = content,
                PrimaryButtonText = T("aiFileSave", "保存"), CloseButtonText = T("cancel", "取消"),
                DefaultButton = ContentDialogButton.Close
            };
            bool RequiresOptIn() => choices.SelectedIndex == 2 && current.FileAccessMode != McpFileAccessMode.FullAccess;
            void SyncSave() => dialog.IsPrimaryButtonEnabled = choices.SelectedIndex >= 0 && (!RequiresOptIn() || optIn.IsChecked == true);
            void RefreshDescription()
            {
                details.Text = choices.SelectedIndex switch
                {
                    0 => T("aiFileReadOnlyHint", "可读取启动器目录。读取其他目录需要授权。文件修改全部禁用。"),
                    2 => T("aiFileFullHint", "助手可以访问和修改适用的本机文件，包含删除。此模式跳过逐次确认。"),
                    _ => T("aiFileAskHint", "启动器目录内允许普通文件操作。外部目录、删除和覆盖需要确认。")
                };
                optIn.IsChecked = false;
                optIn.Visibility = RequiresOptIn() ? Visibility.Visible : Visibility.Collapsed;
                SyncSave();
            }
            optIn.Checked += (_, _) => SyncSave();
            optIn.Unchecked += (_, _) => SyncSave();
            choices.SelectionChanged += (_, _) => RefreshDescription();
            RefreshDescription();

            AiDialogPalette.Apply(dialog, Resources, false, new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast, ActualTheme);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || choices.SelectedIndex < 0 ||
                (RequiresOptIn() && optIn.IsChecked != true)) return;
            var selected = modes[choices.SelectedIndex];
            if (selected == current.FileAccessMode) return;
            CommitSettings(LauncherVI.Ai.LauncherAiSettingsStore.Load() with { FileAccessMode = selected });
            UpdateFileAccessUi();
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80000019))
        {
            // WinUI serializes ContentDialogs. A different dialog can already own this root.
        }
        finally
        {
            _fileAccessDialogOpen = false;
            FileAccessButton.IsEnabled = true;
        }
    }

    private string FileAccessModeLabel(McpFileAccessMode mode) => mode switch
    {
        McpFileAccessMode.ReadOnly => T("aiFileReadOnly", "只读"),
        McpFileAccessMode.FullAccess => T("aiFileFull", "完全放行"),
        _ => T("aiFileAsk", "按操作询问")
    };

    private void UpdateFileAccessUi()
    {
        FileAccessLabel.Text = T("aiFileAccessTitle", "文件访问权限");
        FileAccessHint.Text = T("aiFileAccessHint", "适用于聊天里的本机文件工具。允许范围在新会话中重置。外部 MCP 无法显示此确认窗口。");
        FileAccessModeText.Text = FileAccessModeLabel(_settings.FileAccessMode);
        FileAccessShield.Visibility = _settings.FileAccessMode == McpFileAccessMode.FullAccess ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(FileAccessButton, FileAccessLabel.Text + " · " + FileAccessModeText.Text);
    }
}
