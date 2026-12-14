using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private const string SessionsGlyph = "\uE8A4";
    private const string PinSessionGlyph = "\uE718";
    private const string UnpinSessionGlyph = "\uE77A";
    private const string DeleteSessionGlyph = "\uE74D";
    private const string CurrentSessionGlyph = "\uE73E";
    private const string MoreSessionGlyph = "\uE712";
    private Button? _conversationSessionsButton;
    private Flyout? _conversationSessionsFlyout;
    private ContentDialog? _deleteConversationDialog;
    private long? _officialConversationUid;
    private string _activeConversationScope = string.Empty;
    private Guid _activeLocalConversationId = Guid.NewGuid();
    private AiServiceMode _activeLocalConversationMode = LauncherAiSettings.Defaults.Mode;
    private bool _localConversationSaved;
    private bool _skillsCheckedForConversation;
    private string? _conversationStorageNotice;

    private bool IsConversationSessionsOpen { get; set; }

    private AiConversationStore ConversationStore => new(Path.Combine(LauncherPaths.DataDir, "ai-conversations", _activeConversationScope));

    private bool ConversationScopeChanged(LauncherAiSettings updated) =>
        _activeConversationScope != ConversationScope(updated);

    private string ConversationScope(LauncherAiSettings settings)
    {
        if (settings.Mode == AiServiceMode.Official)
            return "official-" + (_officialConversationUid is > 0 ? _officialConversationUid.Value.ToString(CultureInfo.InvariantCulture) : "signed-out");
        string apiKey = settings.GetDecryptedApiKey();
        string keyIdentity = string.IsNullOrEmpty(apiKey) ? settings.CustomApiKeyProtected :
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant();
        string material = string.Join("\n", settings.CustomProtocol, settings.CustomBaseUrl, keyIdentity);
        string fingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)))[..20].ToLowerInvariant();
        return "custom-" + fingerprint;
    }

    private void InitializeConversationSessions(Button button)
    {
        _conversationSessionsButton = button;
        button.Content = SessionIcon(SessionsGlyph);
        AutomationProperties.SetAutomationId(button, "AiDrawerSessionsButton");
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        flyout.Opening += (_, _) => BuildConversationSessionsFlyout();
        flyout.Opened += (_, _) =>
        {
            IsConversationSessionsOpen = true;
            if (flyout.Content is DependencyObject content)
                LauncherCornerStyle.Sweep(content);
        };
        flyout.Closed += (_, _) =>
        {
            IsConversationSessionsOpen = false;
            flyout.Content = null;
        };
        _conversationSessionsFlyout = flyout;
        button.Flyout = flyout;
        RefreshConversationSessionsLocalization();
    }

    private void RefreshConversationSessionsLocalization()
    {
        if (_conversationSessionsButton is not { } button)
            return;
        string label = T("aiSessionsOpen", "聊天记录");
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
        if (IsConversationSessionsOpen)
            BuildConversationSessionsFlyout();
    }

    private void CloseConversationSessionsFlyout()
    {
        _conversationSessionsFlyout?.Hide();
        _deleteConversationDialog?.Hide();
    }

    // The caller has already canceled and awaited the old turn. A fresh transport session also resets file grants.
    private IReadOnlyList<AiChatMessage> ActivateConversationSession(AiChatSession? session)
    {
        CloseConversationSessionsFlyout();
        AiServiceMode mode = _settings.Mode;
        if (session?.Mode != mode)
            session = null;
        _activeLocalConversationMode = mode;
        _activeConversationScope = ConversationScope(_settings);
        _skillsCheckedForConversation = false;
        _activeLocalConversationId = session?.Id ?? Guid.NewGuid();
        _localConversationSaved = session is not null;
        _conversationStorageNotice = null;
        AiChatMessage[] messages = session?.Messages.Select(message => message.ToChatMessage()).ToArray() ?? [];
        _orchestrator.RestoreHistory(messages);
        return messages;
    }


    private async Task EnsureOfficialSkillsFreshAsync(CancellationToken ct)
    {
        if (_skillsCheckedForConversation) return;
        _skillsCheckedForConversation = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await AiOfficialSkillBundleUpdater.CheckForUpdatesAsync(timeout.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A slow update check must never prevent starting a chat; the last bundled/cache snapshot remains active.
        }
        catch (Exception)
        {
            // Network and manifest failures are non-fatal; continue with the last verified Skill snapshot.
        }
        if (AiOfficialSkillBundleUpdater.Status.Error is null)
            AiLocalCapabilities.ReloadFromCachedSkills();
    }

    private void PersistConversationTurn(AiServiceMode turnMode, int turnStart)
    {
        if (turnMode != _activeLocalConversationMode || turnMode != _settings.Mode)
            return;
        try
        {
            string? apiKey = turnMode == AiServiceMode.Custom ? _settings.GetDecryptedApiKey() : null;
            AiSavedChatMessage[] turn = AiConversationStore.ProjectTurn(_orchestrator.History, turnStart, apiKey);
            if (turn.Length == 0)
                return;
            if (ConversationStore.AppendTurn(turnMode, _activeLocalConversationId, turn))
            {
                _localConversationSaved = true;
                _conversationStorageNotice = null;
            }
            else
            {
                SetConversationStorageNotice(T("aiSessionsStorageFull", "此模式的本地记录已满。删除一条记录后，可保存当前对话的新消息。"));
            }
        }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsSaveFailed", "这轮消息未能保存到本机。"));
        }
    }

    private void BuildConversationSessionsFlyout(Guid? focusId = null)
    {
        if (_conversationSessionsFlyout is not { } flyout)
            return;
        AiServiceMode mode = _settings.Mode;
        double paneWidth = PaneSurface.ActualWidth > 0 ? PaneSurface.ActualWidth : _paneWidth;
        var content = new StackPanel { Width = Math.Clamp(paneWidth - 76, 148, 280), Spacing = 8 };
        string modeLabel = mode == AiServiceMode.Official
            ? T("aiSessionsOfficial", "官方 AI 聊天记录") : T("aiSessionsCustom", "自定义 API 聊天记录");
        content.Children.Add(new TextBlock { Text = modeLabel, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(new TextBlock
        {
            Text = T("aiSessionsRetention", "近期聊天文本加密保存在此设备上。每个模式最多保存 24 个聊天，每个聊天仅保留近期消息。聊天文本可能含有私人信息。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });

        IReadOnlyList<AiChatSession> sessions = [];
        if (mode == _conversationMode && !_isResettingConversation)
        {
            try { sessions = ConversationStore.List(mode); }
            catch (Exception ex) when (IsConversationStorageError(ex))
            {
                SetConversationStorageNotice(T("aiSessionsReadFailed", "无法打开本地聊天记录。"));
            }
        }

        if (_conversationStorageNotice is { } notice)
        {
            var warning = new TextBlock { Text = notice, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
            content.Children.Add(warning);
        }
        else if (sessions.Count == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = T("aiSessionsEmpty", "此模式暂无已保存的聊天。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12
            });
        }

        Button? requestedFocus = null;
        if (sessions.Count > 0)
        {
            var rows = new StackPanel { Spacing = 3 };
            if (!_reduceMotion)
                rows.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 3 } };
            foreach (AiChatSession session in sessions)
            {
                var (row, openButton) = BuildConversationSessionRow(session);
                rows.Children.Add(row);
                if (session.Id == focusId)
                    requestedFocus = openButton;
            }
            var list = new ScrollViewer
            {
                Content = rows,
                MaxHeight = Math.Clamp(ActualHeight - 250, 100, 316),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                IsTabStop = false
            };
            AutomationProperties.SetAutomationId(list, "AiDrawerSessionsList");
            content.Children.Add(list);
        }
        flyout.Content = content;
        if (IsConversationSessionsOpen)
            LauncherCornerStyle.Sweep(content);
        if (requestedFocus is { } focus)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => focus.Focus(FocusState.Programmatic));
    }

    private (Grid Row, Button Open) BuildConversationSessionRow(AiChatSession session)
    {
        bool current = _localConversationSaved && session.Id == _activeLocalConversationId;
        string title = string.IsNullOrWhiteSpace(session.Title) ? T("aiSessionsUntitled", "无标题聊天") : session.Title;
        string suffix = current ? T("aiSessionsCurrent", "当前聊天") : string.Empty;
        if (session.IsPinned)
            suffix = suffix.Length == 0 ? T("aiSessionsPinned", "已置顶") : $"{suffix}, {T("aiSessionsPinned", "已置顶")}";
        string name = suffix.Length == 0 ? title : $"{title} · {suffix}";
        var label = new Grid { ColumnSpacing = 7 };
        label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (current || session.IsPinned)
            label.Children.Add(SessionIcon(current ? CurrentSessionGlyph : PinSessionGlyph));
        var titleText = new TextBlock { Text = title, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(titleText, 1);
        label.Children.Add(titleText);
        var open = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 4, 8, 4),
            MinHeight = 32
        };
        if (current && Resources["AiAccentSoftBrush"] is Brush accent && Resources["AiOnAccentSoftBrush"] is Brush onAccent)
        {
            open.Background = accent;
            open.Foreground = onAccent;
        }
        AutomationProperties.SetAutomationId(open, "AiDrawerSession_" + session.Id.ToString("N"));
        AutomationProperties.SetName(open, name);
        ToolTipService.SetToolTip(open, name);
        open.Click += async (_, _) => await SelectConversationSessionAsync(session.Mode, session.Id);

        string menuName = string.Format(CultureInfo.CurrentCulture, T("aiSessionsActions", "聊天操作：{0}"), title);
        var more = new Button { Content = SessionIcon(MoreSessionGlyph), Width = 32, Height = 32, Padding = new Thickness(0) };
        AutomationProperties.SetAutomationId(more, "AiDrawerSessionActions_" + session.Id.ToString("N"));
        AutomationProperties.SetName(more, menuName);
        ToolTipService.SetToolTip(more, menuName);
        var menu = new MenuFlyout();
        var pin = new MenuFlyoutItem
        {
            Text = session.IsPinned ? T("aiSessionsUnpin", "取消置顶") : T("aiSessionsPin", "置顶"),
            Icon = SessionIcon(session.IsPinned ? UnpinSessionGlyph : PinSessionGlyph)
        };
        AutomationProperties.SetAutomationId(pin, "AiDrawerSessionPin");
        pin.Click += (_, _) => SetConversationSessionPinned(session.Mode, session.Id, !session.IsPinned);
        var delete = new MenuFlyoutItem { Text = T("aiSessionsDelete", "删除本地记录"), Icon = SessionIcon(DeleteSessionGlyph) };
        AutomationProperties.SetAutomationId(delete, "AiDrawerSessionDelete");
        delete.Click += async (_, _) => await DeleteConversationSessionAsync(session.Mode, session.Id);
        menu.Items.Add(pin);
        menu.Items.Add(delete);
        more.Flyout = menu;
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(open);
        Grid.SetColumn(more, 1);
        row.Children.Add(more);
        return (row, open);
    }

    private async Task SelectConversationSessionAsync(AiServiceMode mode, Guid id)
    {
        if (!CanUseConversationSessions(mode))
            return;
        if (_localConversationSaved && id == _activeLocalConversationId)
        {
            _conversationSessionsFlyout?.Hide();
            DeferFocus(InputBox);
            return;
        }
        AiChatSession? session;
        try { session = ConversationStore.Find(mode, id); }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsReadFailed", "无法打开本地聊天记录。"));
            BuildConversationSessionsFlyout();
            return;
        }
        if (session is null)
        {
            BuildConversationSessionsFlyout();
            return;
        }
        _conversationSessionsFlyout?.Hide();
        SoundRequested?.Invoke(this, "selected");
        await ResetConversationAsync(session);
        DeferFocus(InputBox);
    }

    private void SetConversationSessionPinned(AiServiceMode mode, Guid id, bool pinned)
    {
        if (!CanUseConversationSessions(mode))
            return;
        try
        {
            if (ConversationStore.SetPinned(mode, id, pinned))
            {
                _conversationStorageNotice = null;
                SoundRequested?.Invoke(this, "selected");
            }
        }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsPinFailed", "无法更新置顶状态。"));
        }
        if (IsConversationSessionsOpen)
            BuildConversationSessionsFlyout(id);
    }

    private async Task DeleteConversationSessionAsync(AiServiceMode mode, Guid id)
    {
        if (!CanUseConversationSessions(mode) || XamlRoot is not { } root || _deleteConversationDialog is not null || _fileApprovalDialog is not null)
            return;
        _conversationSessionsFlyout?.Hide();
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T("aiSessionsDeleteConfirm", "删除此聊天的本地记录？"),
            Content = new TextBlock
            {
                Text = T("aiSessionsDeleteBody", "此操作会从这台设备的启动器中移除此聊天记录，无法在启动器内恢复。已发送给 AI 服务的消息仍受该服务的保留政策约束。"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = T("aiSessionsDelete", "删除本地记录"),
            CloseButtonText = T("cancel", "取消"),
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(dialog, "AiDrawerSessionDeleteDialog");
        ContentDialogResult result;
        try
        {
            _deleteConversationDialog = dialog;
            result = await dialog.ShowAsync();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        finally
        {
            _deleteConversationDialog = null;
        }

        if (result != ContentDialogResult.Primary || !CanUseConversationSessions(mode))
            return;
        try { ConversationStore.Delete(mode, id); }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsDeleteFailed", "无法删除这条本地记录。"));
            if (_conversationSessionsButton is { } button)
                _conversationSessionsFlyout?.ShowAt(button);
            return;
        }
        _conversationStorageNotice = null;
        SoundRequested?.Invoke(this, "selected");
        if (_localConversationSaved && id == _activeLocalConversationId)
        {
            // Invocation bumps the generation synchronously, so an old turn cannot re-create the deleted record.
            await ResetConversationAsync();
            DeferFocus(InputBox);
        }
    }

    private bool CanUseConversationSessions(AiServiceMode mode) =>
        _isOpen && !_isClosing && !_isResettingConversation && _conversationMode == mode && _settings.Mode == mode && _activeConversationScope == ConversationScope(_settings);

    private void SetConversationStorageNotice(string message)
    {
        _conversationStorageNotice = message;
        LiveAnnouncementText.Text = message;
    }

    private static bool IsConversationStorageError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or LauncherAiSecretStore.CryptographicSecretException;

    private static FontIcon SessionIcon(string glyph) => new()
    {
        Glyph = glyph,
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = 13
    };
}
