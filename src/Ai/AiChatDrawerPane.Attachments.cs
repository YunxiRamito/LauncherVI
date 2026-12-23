using System.Text;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private bool _importing;
    private bool _attachmentMenuOpen;
    private ContentDialog? _attachmentReview;

    private void CancelAttachmentReview() => _attachmentReview?.Hide();

    private void ShowAttachmentError(string key)
    {
        string message = key switch
        {
            "aiAttachmentCount" => T(key, "一次最多添加 5 个文件，请先移除部分附件。"),
            "aiAttachmentDuplicate" => T(key, "已添加同名文件。请先移除原附件或重命名文件。"),
            "aiAttachmentSize" => T(key, "附件合计不能超过 2 MiB。"),
            _ => T("aiAttachmentInvalid", "无法读取所选文件。请检查类型和大小。")
        };
        ShowErrorInfoBar("attachment_invalid", message, null);
    }

    private void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming || _isPreparingSkills || _importing || _isResettingConversation || _attachmentMenuOpen) return;
        int generation = _conversationGeneration;
        int drawer = _animationGeneration;
        var menu = new MenuFlyout();
        void AddChoice(string text, bool current)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += async (_, _) =>
            {
                if (generation == _conversationGeneration && drawer == _animationGeneration)
                    await ImportAttachmentsAsync(current);
            };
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
        int drawer = _animationGeneration;
        var conversation = _activeLocalConversationId;
        var mode = _settings.Mode;
        bool official = mode == AiServiceMode.Official;
        bool Active() => generation == _conversationGeneration && mode == _settings.Mode
            && drawer == _animationGeneration && conversation == _activeLocalConversationId
            && IsLoaded && _isOpen && !_isClosing && !_isStreaming && !_isResettingConversation
            && !OfficialPaused && !NeedsAcknowledgement && !ConversationScopeChanged(_settings)
            && !ConversationScopeChanged(LauncherAiSettingsStore.Load());
        if (!Active()) return;
        if (_pendingAttachments.Count >= AiComposerAttachments.MaxFiles)
        {
            ShowAttachmentError("aiAttachmentCount");
            return;
        }
        _importing = true;
        try
        {
            UpdateAttachmentButton();
            SendOrStopButton.IsEnabled = false;
            string[] paths;
            if (current)
                paths = [LauncherPaths.LogFile];
            else
            {
                var picker = new FileOpenPicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.MainWindowHandle()));
                foreach (string ext in AiComposerAttachments.PickerExtensions(official)) picker.FileTypeFilter.Add(ext);
                var files = await picker.PickMultipleFilesAsync();
                if (files is null || files.Count == 0) return;
                paths = files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }

            if (!Active()) return;
            if (paths.Length > AiComposerAttachments.MaxFiles - _pendingAttachments.Count)
            {
                ShowAttachmentError("aiAttachmentCount");
                return;
            }
            var names = _pendingAttachments.Select(item => item.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !AiComposerAttachments.CanPick(path, official))
                    throw new InvalidDataException();
                if (!names.Add(AiComposerAttachments.SafeDisplayName(path)))
                {
                    ShowAttachmentError("aiAttachmentDuplicate");
                    return;
                }
            }
            var picked = new List<AiComposerAttachment>();
            foreach (string path in paths)
            {
                if (!Active()) return;
                if (!AiComposerAttachments.IsLog(path))
                {
                    if (official) throw new InvalidDataException();
                    picked.Add(await Task.Run(() => AiComposerAttachments.LoadPickedFileAsync(path)));
                    continue;
                }

                string log = await Task.Run(() => AiComposerAttachments.ReadLogTailAsync(path));
                if (!Active()) return;
                string name = AiComposerAttachments.SafeDisplayName(path);
                var preview = new TextBox
                {
                    Text = AiComposerAttachments.LogPreview(LauncherDiagnostics.SanitizeText(log, LauncherRuntime.Settings.GameDir)),
                    MaxLength = AiComposerAttachments.MaxLogChars,
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 210,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12
                };
                ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
                AutomationProperties.SetName(preview, name);
                AutomationProperties.SetAutomationId(preview, "AiLogPreview");
                var dialog = new ContentDialog
                {
                    XamlRoot = root, RequestedTheme = ActualTheme, Title = paths.Length > 1 ? $"{picked.Count + 1}/{paths.Length} · {name}" : name,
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
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(preview.Text);
                preview.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(preview.Text);
                _attachmentReview = dialog;
                try
                {
                    if (await ShowAiDialogAsync(dialog) != ContentDialogResult.Primary || !Active()) return;
                }
                finally { _attachmentReview = null; }
                if (string.IsNullOrWhiteSpace(preview.Text)) return;
                picked.Add(new AiComposerAttachment(name, "text/plain", Encoding.UTF8.GetBytes(preview.Text), false));
            }
            if (!Active()) return;
            if (AiComposerAttachments.AdditionError(_pendingAttachments, picked, official) is { } error)
            {
                ShowAttachmentError(error);
                return;
            }
            if (_statusActionKind == "attachment") InlineStatusInfoBar.IsOpen = false;
            _pendingAttachments.AddRange(picked);
        }
        catch (OperationCanceledException) { }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x800704C7)) { }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException
            or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
        {
            if (Active()) ShowAttachmentError("aiAttachmentInvalid");
        }
        finally
        {
            _importing = false;
            if (IsLoaded)
            {
                UpdateAttachmentButton();
                if (!_isStreaming && !_isPreparingSkills) SendOrStopButton.IsEnabled = InputBox.IsEnabled;
                if (Active()) DeferFocus(InputBox);
            }
        }
    }

    private void ClearComposerAttachments()
    {
        _pendingAttachments.Clear();
        UpdateAttachmentButton();
    }

    private void UpdateAttachmentButton()
    {
        AttachButton.IsEnabled = !OfficialPaused && !NeedsAcknowledgement && !_isStreaming && !_isPreparingSkills &&
            !_importing && (_settings.Mode != AiServiceMode.Official || LauncherAuth.IsSignedIn);
        // Keep unchanged chips (and keyboard focus) when quota or busy state changes.
        if (_reduceMotion) AttachmentItems.ChildrenTransitions = null;
        else if (AttachmentItems.ChildrenTransitions is not { Count: > 0 })
            AttachmentItems.ChildrenTransitions = new TransitionCollection
            {
                new AddDeleteThemeTransition(), new RepositionThemeTransition()
            };
        for (int i = AttachmentItems.Children.Count - 1; i >= 0; i--)
            if (AttachmentItems.Children[i] is Button { Tag: AiComposerAttachment previous } &&
                !_pendingAttachments.Contains(previous)) AttachmentItems.Children.RemoveAt(i);
        for (int i = 0; i < _pendingAttachments.Count; i++)
        {
            var item = _pendingAttachments[i];
            if (i < AttachmentItems.Children.Count && AttachmentItems.Children[i] is Button existing)
            {
                existing.IsEnabled = !_isStreaming && !_importing;
                SetRemovalHint(existing, i, item.FileName);
                continue;
            }
            var name = new TextBlock { Text = item.FileName, TextTrimming = TextTrimming.CharacterEllipsis };
            var close = new TextBlock { Text = "×" };
            Grid.SetColumn(close, 1);
            var content = new Grid { ColumnSpacing = 8, Children = { name, close } };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var remove = new Button
            {
                Tag = item, Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, Padding = new Thickness(9, 3, 9, 3),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = !_isStreaming && !_importing,
                Background = (Brush)Resources["AiAccentSoftBrush"], Foreground = (Brush)Resources["AiOnAccentSoftBrush"]
            };
            SetRemovalHint(remove, i, item.FileName);
            remove.Click += (_, _) =>
            {
                if (_importing || _isStreaming || !_pendingAttachments.Remove(item)) return;
                UpdateAttachmentButton();
                DeferFocus(InputBox);
            };
            AttachmentItems.Children.Add(remove);
        }
        void SetRemovalHint(Button remove, int index, string fileName)
        {
            string hint = T("aiRemoveFile", "移除附件") + " · " + fileName;
            AutomationProperties.SetName(remove, hint);
            AutomationProperties.SetAutomationId(remove, $"AiRemoveAttachment{index}");
            ToolTipService.SetToolTip(remove, hint);
        }
        AttachmentScroll.Visibility = _pendingAttachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var label = _settings.Mode == AiServiceMode.Official ? T("aiImportLog", "导入日志") : T("aiAttach", "导入日志、图片或其他文件");
        AutomationProperties.SetName(AttachButton, label);
        ToolTipService.SetToolTip(AttachButton, label);
    }
}
