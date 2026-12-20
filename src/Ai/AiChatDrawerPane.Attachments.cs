using System.Text;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private bool _importing;
    private bool _attachmentMenuOpen;

    private void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming || _isPreparingSkills || _importing) return;
        var menu = new MenuFlyout();
        void AddChoice(string text, bool current)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += async (_, _) => await ImportAttachmentsAsync(current);
            menu.Items.Add(item);
        }
        AddChoice(T("aiCurrentLog", "导入当前启动器日志"), true);
        AddChoice(_settings.Mode == AiServiceMode.Official
            ? T("aiPickLog", "选择日志文件…") : T("aiAttach", "导入日志、图片或其他文件"), false);
        menu.Opened += (_, _) => _attachmentMenuOpen = true;
        menu.Closed += (_, _) => _attachmentMenuOpen = false;
        menu.ShowAt(AttachButton);
    }

    private async Task ImportAttachmentsAsync(bool current)
    {
        if (XamlRoot is not { } root || _importing || _isStreaming || _isPreparingSkills) return;
        int generation = _conversationGeneration;
        var mode = _settings.Mode;
        bool official = mode == AiServiceMode.Official;
        bool Active() => generation == _conversationGeneration && mode == _settings.Mode
            && _isOpen && !_isClosing && !_isStreaming && !_isResettingConversation;
        _importing = true;
        try
        {
            string[] paths;
            if (current)
                paths = [LauncherPaths.LogFile];
            else
            {
                var picker = new FileOpenPicker();
                string[] extensions = official ? [".log", ".txt"] : [".log", ".txt", ".md", ".json", ".png", ".jpg", ".jpeg", ".gif", ".webp"];
                foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindowHandle());
                if (official)
                {
                    var file = await picker.PickSingleFileAsync();
                    if (file is null) return;
                    paths = [file.Path];
                }
                else
                {
                    var files = await picker.PickMultipleFilesAsync();
                    if (files is null || files.Count == 0) return;
                    paths = files.Select(f => f.Path).ToArray();
                }
            }

            if (!Active()) return;
            if (paths.Length > AiComposerAttachments.MaxFiles) throw new InvalidDataException();
            var picked = new List<AiComposerAttachment>();
            foreach (string path in paths)
            {
                if (!AiComposerAttachments.IsLog(path))
                {
                    if (official) throw new InvalidDataException();
                    picked.Add(await AiComposerAttachments.LoadPickedFileAsync(path));
                    continue;
                }

                string log = await AiComposerAttachments.ReadLogTailAsync(path);
                if (!Active()) return;
                string name = AiComposerAttachments.SafeDisplayName(path);
                var preview = new TextBox
                {
                    Text = AiComposerAttachments.LogPreview(LauncherDiagnostics.SanitizeText(log, LauncherSettingsStore.Reload().GameDir)),
                    MaxLength = AiComposerAttachments.MaxLogChars,
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 210,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12
                };
                ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
                AutomationProperties.SetName(preview, name);
                AutomationProperties.SetAutomationId(preview, "AiLogPreview");
                var dialog = new ContentDialog
                {
                    XamlRoot = root, RequestedTheme = ActualTheme, Title = name,
                    PrimaryButtonText = T("aiAddLog", "添加到对话"),
                    CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close,
                    Content = new StackPanel
                    {
                        Spacing = 10, Children =
                        {
                            new TextBlock { Text = T("aiLogReview", "仅取末尾 6000 字。请检查并删除隐私信息，点击发送后才会提交给当前 AI。"), TextWrapping = TextWrapping.Wrap },
                            preview
                        }
                    }
                };
                if (await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !Active()) return;
                if (string.IsNullOrWhiteSpace(preview.Text)) return;
                picked.Add(new AiComposerAttachment(name, "text/plain", Encoding.UTF8.GetBytes(preview.Text), false));
            }
            AiComposerAttachments.ValidateBatch(picked, supportsImages: !official);
            if (!Active()) return;
            _pendingAttachments.Clear();
            _pendingAttachments.AddRange(picked);
            UpdateAttachmentButton();
            DeferFocus(InputBox);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException
            or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
        {
            if (Active()) ShowErrorInfoBar("attachment_invalid", T("aiAttachmentInvalid", "无法读取所选文件。请检查类型和大小。"), null);
        }
        finally { _importing = false; }
    }

    private void ClearComposerAttachments()
    {
        _pendingAttachments.Clear();
        UpdateAttachmentButton();
    }

    private void UpdateAttachmentButton()
    {
        AttachButton.IsEnabled = !OfficialPaused && !_isStreaming && !_isPreparingSkills;
        AttachmentItems.Children.Clear();
        foreach (var item in _pendingAttachments)
        {
            var remove = new Button
            {
                Content = item.FileName + "  ×", FontSize = 12, Padding = new Thickness(9, 3, 9, 3),
                HorizontalContentAlignment = HorizontalAlignment.Left, IsEnabled = AttachButton.IsEnabled,
                Background = (Brush)Resources["AiAccentSoftBrush"], Foreground = (Brush)Resources["AiOnAccentSoftBrush"]
            };
            string hint = T("aiRemoveFile", "移除附件") + " · " + item.FileName;
            AutomationProperties.SetName(remove, hint);
            AutomationProperties.SetAutomationId(remove, $"AiRemoveAttachment{AttachmentItems.Children.Count}");
            ToolTipService.SetToolTip(remove, hint);
            remove.Click += (_, _) =>
            {
                _pendingAttachments.Remove(item);
                UpdateAttachmentButton();
                DeferFocus(InputBox);
            };
            AttachmentItems.Children.Add(remove);
        }
        AttachmentScroll.Visibility = _pendingAttachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var label = _settings.Mode == AiServiceMode.Official ? T("aiImportLog", "导入日志") : T("aiAttach", "导入日志、图片或其他文件");
        AutomationProperties.SetName(AttachButton, label);
        ToolTipService.SetToolTip(AttachButton, label);
    }
}
