using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private ContentDialog? _memoryDialog;
    private AiMemoryStore MemoryStore => new(Path.Combine(LauncherPaths.DataDir, "ai-conversations", _activeConversationScope));

    private bool CanUseMemory() =>
        CanUseConversationSessions(_settings.Mode) && !NeedsAcknowledgement &&
        (_settings.Mode == AiServiceMode.Custom ||
            (_settings.Mode == AiServiceMode.Official && _officialConversationUid is > 0 && LauncherAuth.IsSignedIn));

    private void UpdateMemoryButton()
    {
        MemoryButton.IsEnabled = !_isStreaming && CanUseMemory();
        _sessionStops.Remove(MemoryButton);
        if (MemoryButton.IsEnabled && IsConversationSessionsOpen) _sessionStops.Add(MemoryButton);
    }

    private async void MemoryButton_Click(object sender, RoutedEventArgs e) => await ShowMemoryDialogAsync();

    private async Task ShowMemoryDialogAsync()
    {
        if (_isStreaming || !CanUseMemory() || XamlRoot is not { } root || _memoryDialog is not null ||
            _deleteConversationDialog is not null || _fileApprovalDialog is not null || _issueDialogOpen || _managedActionBusy)
            return;

        var scope = _activeConversationScope;
        var store = MemoryStore;
        var stack = new StackPanel { Spacing = 10 };
        var scroll = new ScrollViewer
        {
            Content = stack, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(160, root.Size.Height - 200)
        };
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ActualTheme, Title = T("aiMemoryTitle", "记忆"),
            CloseButtonText = T("close", "关闭"), Content = scroll
        };
        AutomationProperties.SetAutomationId(dialog, "AiMemoryDialog");
        bool Current() => ReferenceEquals(_memoryDialog, dialog) && !_isStreaming &&
            _activeConversationScope == scope && CanUseMemory();

        var toggle = new ToggleSwitch
        {
            OnContent = T("aiMemoryEnable", "使用记忆"), OffContent = T("aiMemoryEnable", "使用记忆")
        };
        AutomationProperties.SetName(toggle, T("aiMemoryEnable", "使用记忆"));
        AutomationProperties.SetAutomationId(toggle, "AiMemoryToggle");
        stack.Children.Add(toggle);
        var description = new TextBlock
        {
            Text = T("aiMemoryDescription", "偏好加密保存在本机。开启后，已保存的偏好会随对话发送给当前 AI 服务。关闭后仍保留本地记录。") +
                "\n" + T("aiMemoryAutomatic", "启用启动器工具后，AI 每轮最多自动记住一句你在本轮说过的偏好。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 13
        };
        stack.Children.Add(description);
        var input = new TextBox
        {
            MaxLength = AiMemoryStore.MaxChars, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
            PlaceholderText = T("aiMemoryInput", "添加一条偏好（最多 120 字）")
        };
        AutomationProperties.SetAutomationId(input, "AiMemoryInput");
        AutomationProperties.SetName(input, input.PlaceholderText);
        stack.Children.Add(input);
        var status = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        stack.Children.Add(status);
        var controls = new Grid { ColumnSpacing = 6 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var count = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var cancel = new Button { Content = T("cancel", "取消"), Visibility = Visibility.Collapsed };
        var submit = new Button { Content = T("aiMemoryAdd", "添加") };
        AutomationProperties.SetAutomationId(submit, "AiMemorySubmit");
        Grid.SetColumn(cancel, 1);
        Grid.SetColumn(submit, 2);
        controls.Children.Add(count);
        controls.Children.Add(cancel);
        controls.Children.Add(submit);
        stack.Children.Add(controls);
        var rows = new StackPanel { Spacing = 4 };
        if (!_reduceMotion)
            rows.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 3 } };
        stack.Children.Add(rows);

        var clear = new Button { Content = T("aiMemoryClear", "清空记忆"), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(clear, "AiMemoryClear");
        stack.Children.Add(clear);
        var confirmation = new StackPanel { Spacing = 10, MaxWidth = 260, RequestedTheme = ActualTheme };
        confirmation.Children.Add(new TextBlock
        {
            Text = T("aiMemoryClearConfirm", "清空所有记忆？此操作无法撤销。"), TextWrapping = TextWrapping.Wrap
        });
        var clearActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var keep = new Button { Content = T("cancel", "取消") };
        var confirm = new Button { Content = clear.Content };
        AutomationProperties.SetAutomationId(confirm, "AiMemoryClearConfirm");
        clearActions.Children.Add(keep);
        clearActions.Children.Add(confirm);
        confirmation.Children.Add(clearActions);
        var confirmFlyout = new Flyout { Content = confirmation };
        keep.Click += (_, _) => confirmFlyout.Hide();
        clear.Flyout = confirmFlyout;

        Guid? editing = null;
        bool full = false;
        bool resetting = false;
        string failure = T("aiMemoryStorageError", "无法更新本机记忆，请稍后重试。");
        void Notice(string message)
        {
            status.Text = message;
            status.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void UpdateSubmit()
        {
            submit.IsEnabled = input.IsEnabled && !string.IsNullOrWhiteSpace(input.Text);
        }
        void Edit(AiMemoryEntry? entry)
        {
            editing = entry?.Id;
            input.IsEnabled = entry is not null || (toggle.IsOn && !full);
            input.Text = entry?.Text ?? string.Empty;
            cancel.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
            submit.Content = entry is null ? T("aiMemoryAdd", "添加") : T("aiFileSave", "保存");
            Notice(full && entry is null ? T("aiMemoryFull", "已存满 20 条记忆，请先删除一条。") : "");
            UpdateSubmit();
            if (entry is null) return;
            scroll.ChangeView(null, 0, null, _reduceMotion);
            input.Focus(FocusState.Programmatic);
            input.SelectAll();
        }
        Button RowAction(string glyph, string title, string id, AiMemoryEntry entry)
        {
            var button = new Button
            {
                Content = SessionIcon(glyph), Style = (Style)Resources["AiHeaderIconBtnStyle"],
                VerticalAlignment = VerticalAlignment.Top
            };
            AutomationProperties.SetName(button, title + " · " + entry.Text);
            AutomationProperties.SetAutomationId(button, id + entry.Id.ToString("N"));
            ToolTipService.SetToolTip(button, title);
            return button;
        }
        void Refresh()
        {
            bool readable = store.TryRead(out bool enabled, out var entries);
            resetting = true;
            toggle.IsOn = enabled;
            toggle.IsEnabled = readable;
            resetting = false;
            full = entries.Count >= AiMemoryStore.MaxItems;
            count.Text = $"{entries.Count} / {AiMemoryStore.MaxItems}";
            clear.Visibility = readable && entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Edit(null);
            if (!readable) Notice(failure);
            rows.Children.Clear();
            foreach (var entry in entries)
            {
                var row = new Grid { ColumnSpacing = 3 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = entry.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 4, 5),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var edit = RowAction("\uE70F", T("aiMemoryEdit", "编辑"), "AiMemoryEdit_", entry);
                var delete = RowAction(DeleteSessionGlyph, T("aiMemoryDelete", "删除"), "AiMemoryDelete_", entry);
                edit.Click += (_, _) => { if (Current()) Edit(entry); };
                delete.Click += (_, _) =>
                {
                    if (!Current()) return;
                    if (!store.Delete(entry.Id)) { Notice(failure); return; }
                    Refresh();
                    DeferFocus(input.IsEnabled ? input : toggle);
                };
                Grid.SetColumn(edit, 1);
                Grid.SetColumn(delete, 2);
                row.Children.Add(edit);
                row.Children.Add(delete);
                rows.Children.Add(row);
            }
            LauncherCornerStyle.Sweep(rows);
        }
        void Submit()
        {
            if (!Current() || !submit.IsEnabled) return;
            string? key = _settings.Mode == AiServiceMode.Custom ? _settings.GetDecryptedApiKey() : null;
            string text = input.Text.Trim();
            if (!(editing is Guid id ? store.TryUpdate(id, text, key) : store.TryAdd(text, key)))
            {
                Notice(T("aiMemoryFailed", "未能保存。请检查内容是否重复，或包含隐私、路径、链接或指令。"));
                return;
            }
            Refresh();
            DeferFocus(input.IsEnabled ? input : toggle);
        }
        toggle.Toggled += (_, _) =>
        {
            if (resetting || !Current()) return;
            if (store.SetEnabled(toggle.IsOn)) { Refresh(); return; }
            resetting = true;
            toggle.IsOn = store.Enabled;
            resetting = false;
            Notice(failure);
        };
        bool memoryImeComposing = false;
        long memoryImeLastEndTick = 0;
        input.TextCompositionStarted += (_, _) => memoryImeComposing = true;
        input.TextCompositionEnded += (_, _) =>
        {
            memoryImeComposing = false;
            memoryImeLastEndTick = Environment.TickCount64;
        };
        input.LostFocus += (_, _) => memoryImeComposing = false;
        input.TextChanged += (_, _) => UpdateSubmit();
        input.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            if (IsImeCompositionKey(e, memoryImeComposing, memoryImeLastEndTick)) return;
            e.Handled = true;
            Submit();
        };
        submit.Click += (_, _) => Submit();
        cancel.Click += (_, _) => { Edit(null); DeferFocus(input.IsEnabled ? input : toggle); };
        confirm.Click += (_, _) =>
        {
            confirmFlyout.Hide();
            if (!Current()) return;
            if (!store.Clear()) { Notice(failure); return; }
            Refresh();
            DeferFocus(toggle);
        };
        Refresh();
        LauncherCornerStyle.Sweep(stack);
        _memoryDialog = dialog;
        try { await ShowAiDialogAsync(dialog); }
        catch (InvalidOperationException) { }
        finally
        {
            _memoryDialog = null;
            confirmFlyout.Hide();
            if (IsConversationSessionsOpen && scope == _activeConversationScope && MemoryButton.IsEnabled)
                DeferFocus(MemoryButton);
        }
    }
}
