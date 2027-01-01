using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private const string PinSessionGlyph = "\uE718";
    private const string UnpinSessionGlyph = "\uE77A";
    private const string DeleteSessionGlyph = "\uE74D";
    private const string MoreSessionGlyph = "\uE712";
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

    private const double SessionWidth = 248;
    private bool _sessionsBeside;
    private bool _drawerSettled;
    private bool _preferSessions;
    private Storyboard? _sessionsAnimation;
    private readonly List<Control> _sessionStops = [];
    private bool _sessionMenuOpen;

    private void InitializeConversationSessions(Button button)
    {
        button.Click += (_, _) => ShowSessions(userInitiated: true);
        RefreshConversationSessionsLocalization();
    }

    private void RefreshConversationSessionsLocalization()
    {
        string label = T("aiSessionsOpen", "聊天记录");
        SessionsTitle.Text = label;
        ToolTipService.SetToolTip(ConversationSessionsButton, label);
        AutomationProperties.SetName(ConversationSessionsButton, label);
        string collapse = T("aiSessionsCollapse", "收起会话列表");
        ToolTipService.SetToolTip(CollapseSessionsButton, collapse);
        AutomationProperties.SetName(CollapseSessionsButton, collapse);
        NewChatLabel.Text = T("aiDrawerNewChat", "新建会话");
        MemoryLabel.Text = T("aiMemoryTitle", "记忆");
        AutomationProperties.SetName(MemoryButton, MemoryLabel.Text);
        AutomationProperties.SetHelpText(SessionRail, T("aiSessionsRetention", "近期聊天文本加密保存在此设备上。"));
        if (IsConversationSessionsOpen)
            BuildSessionList();
    }

    private void LayoutSessions()
    {
        bool beside = ActualWidth - 28 >= _paneWidth + SessionWidth;
        if (_sessionsBeside != beside)
        {
            _sessionsBeside = beside;
            if (!beside && IsConversationSessionsOpen) HideSessions(restoreFocus: false, immediate: true);
            else if (_sessionsAnimation != null) FinishSessions();
        }
        Grid.SetColumn(SessionRail, beside ? 0 : 1);
        SessionContent.Width = Math.Max(0, Math.Min(SessionWidth, _paneWidth - 2) - 1);
        SessionsDismissLayer.Visibility = IsConversationSessionsOpen && !beside ? Visibility.Visible : Visibility.Collapsed;
        if (_sessionsAnimation == null) SessionRail.Width = SessionContent.Width + 1;
        TryExpandSessions();
    }

    private void TryExpandSessions()
    {
        // 窄屏只允许手动展开覆盖层，不能遮住输入框，也不改动用户在宽屏保存的偏好。
        if (_sessionsBeside && _preferSessions && !IsConversationSessionsOpen) ShowSessions();
    }

    private void RememberSessions(bool expanded)
    {
        _preferSessions = expanded;
        bool collapsed = !expanded;
        if (_windowSettings.Current.Ui.AiSessionsCollapsed != collapsed &&
            !_windowSettings.Edit(settings => settings.Ui.AiSessionsCollapsed = collapsed))
            LauncherLog.Write("ai", "无法保存会话栏展开偏好。");
    }

    private void ShowSessions(bool userInitiated = false)
    {
        if (!_drawerSettled || IntroMask.Visibility == Visibility.Visible || NeedsAcknowledgement ||
            !CanUseConversationSessions(_settings.Mode)) return;
        if (IsConversationSessionsOpen) { BuildSessionList(); return; }
        if (userInitiated) RememberSessions(true);
        IsConversationSessionsOpen = true;
        ConversationSessionsButton.Visibility = Visibility.Collapsed;
        SessionsDismissLayer.Visibility = _sessionsBeside ? Visibility.Collapsed : Visibility.Visible;
        SessionRail.Visibility = Visibility.Visible;
        SessionRail.IsHitTestVisible = true;
        BuildSessionList();
        SessionsScroll.ChangeView(null, 0, null, true);
        AnimateSessions(true);
        if (userInitiated) DeferFocus(NewChatButton);
    }

    private void HideSessions(bool restoreFocus = true, bool immediate = false)
    {
        if (!IsConversationSessionsOpen)
        {
            if (immediate && _sessionsAnimation != null) FinishSessions();
            return;
        }
        IsConversationSessionsOpen = false;
        _sessionMenuOpen = false;
        SessionRail.IsHitTestVisible = false;
        SessionsDismissLayer.Visibility = Visibility.Collapsed;
        if (!NeedsAcknowledgement) ConversationSessionsButton.Visibility = Visibility.Visible;
        if (immediate) FinishSessions();
        else AnimateSessions(false);
        if (restoreFocus) DeferFocus(ConversationSessionsButton);
    }

    private void CollapseSessions()
    {
        if (!IsConversationSessionsOpen) return;
        RememberSessions(false);
        HideSessions();
    }

    private void ReturnToChat()
    {
        if (!_sessionsBeside) HideSessions(false);
    }

    private void FinishSessions()
    {
        var animation = _sessionsAnimation;
        _sessionsAnimation = null;
        animation?.Stop();
        SessionOffset.X = 0;
        SessionRail.Opacity = 1;
        SessionRail.Width = SessionContent.Width + 1;
        if (IsConversationSessionsOpen) return;
        SessionRail.Visibility = Visibility.Collapsed;
        SessionRows.Children.Clear();
        _sessionStops.Clear();
    }

    private void AnimateSessions(bool show)
    {
        double from = _sessionsAnimation is null ? (show ? 0 : 1) : SessionRail.Opacity;
        _sessionsAnimation?.Stop();
        _sessionsAnimation = null;
        if (_reduceMotion || _highContrast || _isClosing || NeedsAcknowledgement || ConversationScopeChanged(_settings))
        {
            FinishSessions();
            return;
        }
        var sb = new Storyboard();
        void Tween(DependencyObject target, string property, double start, double end)
        {
            var anim = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = property == "Width" };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = start });
            anim.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(show ? 210 : 140), Value = end,
                KeySpline = new KeySpline { ControlPoint1 = new Windows.Foundation.Point(.18, .78), ControlPoint2 = new Windows.Foundation.Point(.24, 1) }
            });
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, property);
            sb.Children.Add(anim);
        }
        Tween(SessionRail, "Opacity", from, show ? 1 : 0);
        if (_sessionsBeside) Tween(SessionRail, "Width", from * SessionWidth, show ? SessionWidth : 0);
        else Tween(SessionOffset, "X", -16 * (1 - from), show ? 0 : -16);
        sb.Completed += (_, _) => { if (ReferenceEquals(sb, _sessionsAnimation)) FinishSessions(); };
        _sessionsAnimation = sb;
        sb.Begin();
    }

    private void SessionsDismissLayer_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true;
        HideSessions();
    }

    private void CollapseSessionsButton_Click(object sender, RoutedEventArgs e) => CollapseSessions();

    private void CloseSessionControls()
    {
        HideSessions(restoreFocus: false, immediate: true);
        CloseSessionDialogs();
    }

    private void CloseSessionDialogs()
    {
        _deleteConversationDialog?.Hide();
        _memoryDialog?.Hide();
    }

    // Reset file grants even if a recovered operation needs its original transport ID.
    private IReadOnlyList<AiChatMessage> ActivateConversationSession(AiChatSession? session)
    {
        CloseSessionDialogs();
        AiServiceMode mode = _settings.Mode;
        string scope = ConversationScope(_settings);
        bool enteringScope = _activeConversationScope != scope;
        // A selected record belongs to the store that was active before the asynchronous reset.
        if (session?.Mode != mode || _activeConversationScope != scope)
            session = null;
        _activeLocalConversationMode = mode;
        _activeConversationScope = scope;
        if (enteringScope) CleanSettingReceipts(scope);
        _lastOperation = null;
        _recoverySaveFailed = false;
        if (mode == AiServiceMode.Official && _officialConversationUid is > 0 && (enteringScope || session is not null))
        {
            _lastOperation = RecoveryStore.Read(session?.Id);
            if (session is null && _lastOperation is { } recovered)
            {
                try { session = ConversationStore.Find(mode, recovered.ConversationId); }
                catch (Exception e) when (IsConversationStorageError(e)) { _lastOperation = null; }
            }
        }
        _skillsCheckedForConversation = false;
        _activeLocalConversationId = session?.Id ?? _lastOperation?.ConversationId ?? Guid.NewGuid();
        _localConversationSaved = session is not null;
        _conversationStorageNotice = null;
        AiChatMessage[] messages = session?.Messages.Select(message => message.ToChatMessage()).ToArray() ?? [];
        // Do not replay protocol text from a conversation saved by an older launcher.
        if (_lastOperation?.Answer is { } answer && AiReplyPresentation.HasToolMarkup(answer))
            _lastOperation = null;
        for (int i = 0; i < messages.Length; i++)
        {
            if (messages[i].Role == "assistant" && AiReplyPresentation.HasToolMarkup(messages[i].Content))
                messages[i] = messages[i] with { Content = T("aiOfficialInvalidToolCall", "AI 返回的工具指令不完整，请重试。") };
        }
        _orchestrator.RestoreHistory(messages, _lastOperation?.SessionId);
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

    private bool PersistConversationTurn(AiServiceMode turnMode, int turnStart)
    {
        if (turnMode != _activeLocalConversationMode || turnMode != _settings.Mode || ConversationScopeChanged(_settings))
            return false;
        try
        {
            string? apiKey = turnMode == AiServiceMode.Custom ? _settings.GetDecryptedApiKey() : null;
            AiSavedChatMessage[] turn = AiConversationStore.ProjectTurn(_orchestrator.History, turnStart, apiKey);
            if (turn.Length == 0)
                return false;
            if (ConversationStore.AppendTurn(turnMode, _activeLocalConversationId, turn))
            {
                _localConversationSaved = true;
                _conversationStorageNotice = null;
                if (IsConversationSessionsOpen && !_sessionMenuOpen) BuildSessionList();
                return true;
            }
            SetConversationStorageNotice(T("aiSessionsStorageFull", "此模式的本地记录已满。删除一条记录后，可保存当前对话的新消息。"));
        }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsSaveFailed", "这轮消息未能保存到本机。"));
        }
        return false;
    }

    private void BuildSessionList(Guid? focusId = null)
    {
        if (!IsConversationSessionsOpen) return;
        var content = SessionRows;
        content.Children.Clear();
        _sessionStops.Clear();
        _sessionStops.Add(CollapseSessionsButton);
        _sessionStops.Add(NewChatButton);
        if (!_reduceMotion)
            content.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 3 } };
        else content.ChildrenTransitions = null;
        AiServiceMode mode = _settings.Mode;
        AutomationProperties.SetName(SessionsScroll, mode == AiServiceMode.Official
            ? T("aiSessionsOfficial", "官方 AI 聊天记录") : T("aiSessionsCustom", "自定义 API 聊天记录"));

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
            var warning = new TextBlock { Text = notice, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)Resources["AiTextBrush"], Margin = new Thickness(8) };
            AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
            content.Children.Add(warning);
        }
        else if (sessions.Count == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = T("aiSessionsEmpty", "此模式暂无已保存的聊天。"),
                Foreground = (Brush)Resources["AiMutedBrush"], Margin = new Thickness(8),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12
            });
        }

        Button? requestedFocus = null;
        bool? lastPinned = null;
        foreach (var session in sessions)
        {
            if (session.IsPinned != lastPinned)
            {
                var heading = new TextBlock
                {
                    Text = session.IsPinned ? T("aiSessionsPinned", "已置顶") : T("aiSessionsRecent", "最近"),
                    FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Brush)Resources["AiMutedBrush"],
                    Margin = new Thickness(10, lastPinned is null ? 4 : 14, 0, 4)
                };
                ToolTipService.SetToolTip(heading, T("aiSessionsRetention", "近期聊天文本加密保存在此设备上。"));
                content.Children.Add(heading);
                lastPinned = session.IsPinned;
            }
            var (row, openButton) = BuildConversationSessionRow(session);
            content.Children.Add(row);
            if (session.Id == focusId) requestedFocus = openButton;
        }
        UpdateMemoryButton();
        LauncherCornerStyle.Sweep(content);
        if (requestedFocus is { } focus)
            DeferFocus(focus);
    }

    private (Grid Row, Button Open) BuildConversationSessionRow(AiChatSession session)
    {
        bool current = _localConversationSaved && session.Id == _activeLocalConversationId;
        var followWatch = AiIssueFollowUpStore.List().FirstOrDefault(w => w.ConversationId == session.Id && w.FollowUpEnabled);
        bool followUp = (HasPendingFollowUp && PendingFollowUpConversationId == session.Id) || followWatch is not null;
        string title = string.IsNullOrWhiteSpace(session.Title) ? T("aiSessionsUntitled", "无标题聊天") : session.Title;
        string suffix = current ? T("aiSessionsCurrent", "当前聊天") : string.Empty;
        if (session.IsPinned)
            suffix = suffix.Length == 0 ? T("aiSessionsPinned", "已置顶") : $"{suffix}, {T("aiSessionsPinned", "已置顶")}";
        if (followUp)
            suffix = suffix.Length == 0 ? T("aiFollowUpReady", "最新 Issue 跟进") : $"{suffix}, {T("aiFollowUpReady", "最新 Issue 跟进")}";
        string name = suffix.Length == 0 ? title : $"{title} · {suffix}";
        var row = new Grid { CornerRadius = NewChatButton.CornerRadius, ColumnSpacing = 2 };
        if (current) row.Background = (Brush)Resources["AiAccentSoftBrush"];
        if (followUp)
        {
            row.BorderBrush = (Brush)Resources["AiAccentStrongBrush"];
            row.BorderThickness = new Thickness(1);
        }
        var open = new Button
        {
            Content = new TextBlock
            {
                Text = title, MaxLines = 1, FontSize = 13,
                FontWeight = current ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 5, 0, 5), MinHeight = 34,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = (Brush)Resources[current ? "AiOnAccentSoftBrush" : "AiTextBrush"],
            CornerRadius = row.CornerRadius, BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetAutomationId(open, "AiDrawerSession_" + session.Id.ToString("N"));
        AutomationProperties.SetName(open, name);
        if (followUp)
            AutomationProperties.SetItemStatus(open, T("aiFollowUpReady", "最新 Issue 跟进"));
        ToolTipService.SetToolTip(open, name);
        open.Click += async (_, _) => await SelectConversationSessionAsync(session.Mode, session.Id);

        string menuName = string.Format(CultureInfo.CurrentCulture, T("aiSessionsActions", "聊天操作：{0}"), title);
        var more = new Button { Content = SessionIcon(MoreSessionGlyph), Style = (Style)Resources["AiHeaderIconBtnStyle"] };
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
        if (!current && session.Messages.Length >= 2)
        {
            var quote = new MenuFlyoutItem
            {
                Text = T("aiQuoteRecent", "引用最近一轮"),
                Icon = SessionIcon("\uE8C8"),
                IsEnabled = !_isStreaming && InputBox.IsEnabled
            };
            AutomationProperties.SetAutomationId(quote, "AiDrawerSessionQuote");
            quote.Click += (_, _) =>
            {
                if (!CanUseConversationSessions(session.Mode) || _isStreaming || !InputBox.IsEnabled) return;
                string excerpt = string.Join(Environment.NewLine, session.Messages.TakeLast(2)
                    .Where(message => message.Role != AiSavedChatRole.Assistant || !AiReplyPresentation.HasToolMarkup(message.Text))
                    .Select(message => AiReplyPresentation.Limit(AiReplyPresentation.Draft(message.Text), 600))
                    .Where(text => text.Length != 0)
                    .Select(text => "> " + text.ReplaceLineEndings(Environment.NewLine + "> ")));
                if (excerpt.Length == 0) return;
                InputBox.Text = excerpt + Environment.NewLine + InputBox.Text;
                InputBox.SelectionStart = InputBox.Text.Length;
                ReturnToChat();
                DeferFocus(InputBox);
            };
            menu.Items.Add(quote);
        }
        menu.Items.Add(delete);
        more.Flyout = menu;
        menu.Opened += (_, _) => _sessionMenuOpen = true;
        menu.Closed += (_, _) => _sessionMenuOpen = false;
        _sessionStops.Add(open);
        _sessionStops.Add(more);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (followUp && followWatch is { } watch)
        {
            var followIcon = SessionIcon("\uE7ED");
            var followButton = new Button { Content = followIcon, Style = (Style)Resources["AiHeaderIconBtnStyle"] };
            AutomationProperties.SetAutomationId(followButton, "AiDrawerFollowUpCancel_" + session.Id.ToString("N"));
            AutomationProperties.SetName(followButton, T("aiFollowUpCancel", "取消跟进"));
            ToolTipService.SetToolTip(followButton, T("aiFollowUpCancelHint", "停止这个 Issue 的主动跟进"));
            void SetCancelGlyph(bool show) => followIcon.Glyph = show ? "\uE8BB" : "\uE7ED";
            followButton.PointerEntered += (_, _) => SetCancelGlyph(true);
            followButton.PointerExited += (_, _) => SetCancelGlyph(false);
            followButton.GotFocus += (_, _) => SetCancelGlyph(true);
            followButton.LostFocus += (_, _) => SetCancelGlyph(false);
            followButton.Click += async (_, _) => await ConfirmCancelFollowUpAsync(watch);
            _sessionStops.Add(followButton);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(followButton, row.ColumnDefinitions.Count - 1);
            row.Children.Add(followButton);
        }
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(open);
        Grid.SetColumn(open, 0);
        Grid.SetColumn(more, row.ColumnDefinitions.Count - 1);
        row.Children.Add(more);
        return (row, open);
    }

    private async Task SelectConversationSessionAsync(AiServiceMode mode, Guid id)
    {
        if (!CanUseConversationSessions(mode))
            return;
        if (_localConversationSaved && id == _activeLocalConversationId)
        {
            ReturnToChat();
            DeferFocus(InputBox);
            return;
        }
        AiChatSession? session;
        try { session = ConversationStore.Find(mode, id); }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsReadFailed", "无法打开本地聊天记录。"));
            BuildSessionList();
            return;
        }
        if (session is null)
        {
            BuildSessionList();
            return;
        }
        ReturnToChat();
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
            BuildSessionList(id);
    }

    private async Task DeleteConversationSessionAsync(AiServiceMode mode, Guid id)
    {
        if (!CanUseConversationSessions(mode) || XamlRoot is not { } root || _deleteConversationDialog is not null ||
            _fileApprovalDialog is not null || _memoryDialog is not null)
            return;
        var scope = _activeConversationScope;
        var memory = MemoryStore;
        string body = T("aiSessionsDeleteBody", "此操作会从这台设备的启动器中移除此聊天记录，无法在启动器内恢复。已发送给 AI 服务的消息仍受该服务的保留政策约束。");
        if (memory.List().Any(entry => entry.SessionId == id))
            body += "\n\n" + T("aiMemorySessionDelete", "这次聊天中自动记住的偏好也会一并删除。");
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ActualTheme,
            Title = T("aiSessionsDeleteConfirm", "删除此聊天的本地记录？"),
            Content = new TextBlock
            {
                Text = body,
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
            result = await ShowAiDialogAsync(dialog);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        finally
        {
            _deleteConversationDialog = null;
        }

        if (result != ContentDialogResult.Primary || !CanUseConversationSessions(mode) || scope != _activeConversationScope)
            return;
        bool current = id == _activeLocalConversationId;
        if (!CleanSettingReceipts(scope, id))
        {
            SetConversationStorageNotice(T("aiSessionsDeleteFailed", "无法删除这条本地记录。"));
            ShowSessions();
            return;
        }
        if (mode == AiServiceMode.Official)
        {
            var recovery = current ? _activeTurnRecovery ?? RecoveryStore : RecoveryStore;
            if (!recovery.Delete(id, preventFurtherSaves: current))
            {
                // Leave the transcript in the list so the user can retry after releasing a file lock.
                SetConversationStorageNotice(T("aiSessionsDeleteFailed", "无法删除这条本地记录。"));
                ShowSessions();
                return;
            }
            if (current)
            {
                _lastOperation = null; // Invalidate pending feedback acknowledgements.
                UpdateTurnActions();
            }
        }
        if (!memory.DeleteForSession(id))
        {
            SetConversationStorageNotice(T("aiMemoryStorageError", "无法更新本机记忆，请稍后重试。"));
            ShowSessions();
            return;
        }
        try
        {
            ConversationStore.Delete(mode, id);
        }
        catch (Exception ex) when (IsConversationStorageError(ex))
        {
            SetConversationStorageNotice(T("aiSessionsDeleteFailed", "无法删除这条本地记录。"));
            ShowSessions();
            return;
        }
        _conversationStorageNotice = null;
        SoundRequested?.Invoke(this, "selected");
        if (current)
        {
            ReturnToChat();
            await ResetConversationAsync();
            DeferFocus(InputBox);
        }
        else BuildSessionList();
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
